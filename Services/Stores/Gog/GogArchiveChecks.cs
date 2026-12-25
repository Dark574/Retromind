using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

// These records are presentation data. In particular, they contain neither download plans nor cleanup proofs.
internal sealed record GogArchiveCheckBinding(string ArchiveId, EntryIdentity Directory, ulong? Mount, string? Boot,
    string? FileSystem = null)
{
    // Historical presentation only. The caller must already have opened the confirmed archive.
    internal bool Continues(GogArchiveCheckBinding? previous) =>
        previous != null && ArchiveId == previous.ArchiveId && Directory.IsDirectory && previous.Directory.IsDirectory &&
        Directory.Inode == previous.Directory.Inode &&
        (previous.FileSystem is { } fs ? fs == FileSystem :
            GogArchiveRecordedFileStamp.SameLocalIdentity(previous.Directory, Directory));

    internal EntryIdentity? InPreviousMount(EntryIdentity? identity, GogArchiveCheckBinding previous) =>
        identity is { } entry && entry.MountId == Directory.MountId &&
            entry.DeviceMajor == Directory.DeviceMajor && entry.DeviceMinor == Directory.DeviceMinor
            ? entry with { MountId = previous.Directory.MountId, DeviceMajor = previous.Directory.DeviceMajor,
                DeviceMinor = previous.Directory.DeviceMinor }
            : identity;

    internal bool Matches(FileStamp? current, FileStamp? stored, GogArchiveCheckBinding previous) =>
        current is { } stamp && stored is { } expected
            ? InPreviousMount(stamp.Identity, previous) == expected.Identity &&
                (stamp with { Identity = expected.Identity }) == expected
            : current == stored;
}
internal sealed record GogArchiveCheckPart(string Name, FileStamp? Stamp, GogArchiveIntegrityFinding Finding);
internal sealed record GogArchiveContentObservation(string ProductId, string Generation, string ReceiptKey,
    EntryIdentity? Directory, DateTimeOffset AttemptedAt, DateTimeOffset? SucceededAt, GogArchiveCheckPart[] Parts,
    GogArchiveIntegrityStatus Status, GogArchiveCheckBinding? Binding = null);
internal sealed record GogArchiveOfferObservation(string ProductId, GogInstallPlatform? Platform, string? Language,
    string? GroupId, string? Version, string? Revision, string Basis, string[] Generations, string? MatchingGeneration,
    GogArchiveUpdateStatus Status, DateTimeOffset AttemptedAt, DateTimeOffset? SucceededAt,
    GogArchiveCheckBinding? Binding = null, GogArchiveUpdateStatus? LastSuccessfulStatus = null, string? LastSuccessfulVersion = null,
    GogArchiveOffer? Offer = null, GogArchiveCheckProblem? Problem = null)
{
    internal GogArchiveCheckProblem? CheckProblem => Problem ?? (SucceededAt == AttemptedAt ? null :
        GogArchiveCheckProblem.Legacy(Status, Generations.Length != 0));

    internal GogArchiveOfferObservation CarryPreviousSuccess(GogArchiveOfferObservation? previous)
    {
        if (SucceededAt != null || previous?.SucceededAt is not { } last)
            return this;
        var wasSuccessful = last == previous.AttemptedAt;
        return this with
        {
            SucceededAt = last,
            LastSuccessfulStatus = wasSuccessful ? previous.Status : previous.LastSuccessfulStatus,
            LastSuccessfulVersion = wasSuccessful ? previous.Version : previous.LastSuccessfulVersion,
            GroupId = previous.GroupId, Revision = previous.Revision, Version = previous.Version,
            Basis = previous.Basis, Generations = previous.Generations, MatchingGeneration = previous.MatchingGeneration,
            Offer = previous.Offer
        };
    }
}
internal sealed record GogArchiveLocalDirectory(FileStamp? Stamp, string Scope, Dictionary<string, FileStamp?> Files,
    GogArchiveCheckBinding? Binding = null, Dictionary<string, FileStamp?>? IgnoredFiles = null);
internal sealed record GogArchiveLocalObservation(GogArchiveCheckBinding Binding, DateTimeOffset CheckedAt,
    GogArchiveLocalStatus Status, Dictionary<string, GogArchiveLocalDirectory> Directories,
    GogArchiveLocalFinding[] Findings, DateTimeOffset? RefreshedAt = null);
internal sealed record GogArchiveLocalHistory(DateTimeOffset AttemptedAt, GogArchiveLocalStatus Status,
    DateTimeOffset? CompletedAt, GogArchiveLocalObservation? Observation);
internal sealed record GogArchiveCheckShard(string? Account, GogArchiveCheckBinding? OfferBinding,
    GogArchiveOfferObservation[] Offers, GogArchiveCheckBinding? ContentBinding, GogArchiveContentObservation[] Content);
internal sealed record GogArchiveCheckSnapshot(GogArchiveLocalHistory? Local, GogArchiveCheckShard[] Shards)
{
    internal static readonly GogArchiveCheckSnapshot Empty = new(null, []);
}

// Separate from both the archive and the queue. A scan writes one local snapshot. On-demand results
// touch only the product buckets involved in that run. Each document is independently replaceable.
internal sealed partial class GogArchiveCheckStore(string dataRoot, Action? beforePublish = null, IErrorService? errors = null)
{
    private const int BucketCount = 16;
    private const int MaximumBytes = 16 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly string _root = Path.Combine(dataRoot, "State", "GogArchiveChecks");
    private readonly string _cleanupRoot = Path.Combine(dataRoot, "State", "GogArchiveProtection");

    private sealed record Document<T>(int Version, T Data);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal Task<GogArchiveCheckSnapshot> ReadAsync(GogArchiveTarget target, CancellationToken ct) =>
        Task.Run(() =>
        {
            if (!target.IsConfirmed)
                return GogArchiveCheckSnapshot.Empty;
            lock (_gate)
            {
                var directory = DirectoryFor(target);
                var local = ReadLocal(directory);
                var shards = new List<GogArchiveCheckShard>();
                for (var index = 0; index < BucketCount; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (ReadShard(directory, $"products-{index:X}") is { } shard)
                        shards.Add(shard);
                }
                return new(local, shards.ToArray());
            }
        }, ct);

    internal GogArchiveOfferObservation[] ReadOffers(GogArchiveTarget target, IReadOnlySet<string> products, string? account = null)
    {
        if (!target.IsConfirmed || products.Count == 0)
            return [];
        lock (_gate)
        {
            var directory = DirectoryFor(target);
            return products.Select(Bucket).Distinct().Select(index => ReadShard(directory, $"products-{index:X}"))
                .OfType<GogArchiveCheckShard>().Where(shard => account == null || shard.Account == account)
                .SelectMany(shard => shard.Offers.Where(row => products.Contains(row.ProductId))
                    .Select(row => row with { Binding = row.Binding ?? shard.OfferBinding })).ToArray();
        }
    }

    internal GogArchiveContentObservation? ReadContent(GogArchiveTarget target, string product, string generation)
    {
        if (!target.IsConfirmed)
            return null;
        lock (_gate)
        {
            var shard = ReadShard(DirectoryFor(target), $"products-{Bucket(product):X}");
            var row = shard?.Content.FirstOrDefault(row => row.ProductId == product && row.Generation == generation);
            return row == null ? null : row with { Binding = row.Binding ?? shard!.ContentBinding };
        }
    }

    internal void RecordLocal(GogArchiveLocalCheck result)
    {
        if (!result.Target.IsConfirmed || result.Status == GogArchiveLocalStatus.Running)
            return;
        lock (_gate)
        {
            var directory = DirectoryFor(result.Target);
            try
            {
                using var lease = Lease(directory);
                var prior = ReadLocal(directory);
                if (prior is { Observation: { RefreshedAt: { } refreshed } latest } && refreshed > result.CheckedAt)
                {
                    if (result.Status == GogArchiveLocalStatus.Complete && result.Observation is { } full &&
                        latest.Binding.Continues(full.Binding) && (prior.CompletedAt == null || prior.CompletedAt < result.CheckedAt))
                        Write(directory, "local", prior with { CompletedAt = result.CheckedAt });
                    return;
                }
                if (prior?.AttemptedAt > result.CheckedAt)
                    return;
                Write(directory, "local", new GogArchiveLocalHistory(result.CheckedAt, result.Status,
                    result.Status == GogArchiveLocalStatus.Complete ? result.CheckedAt : prior?.CompletedAt,
                    result.Observation ?? prior?.Observation));
            }
            catch (Exception ex) when (IsCacheError(ex)) { Report("Write", "local", ex); }
        }
    }

    internal GogArchiveLocalObservation? ReadLocalObservation(GogArchiveTarget target)
    {
        if (!target.IsConfirmed)
            return null;
        lock (_gate)
            return ReadLocal(DirectoryFor(target))?.Observation;
    }

    internal void RefreshLocal(GogArchiveLocalCheck result, IReadOnlySet<string> roots)
    {
        if (!result.Target.IsConfirmed || result.Observation is not { } latest)
            return;
        lock (_gate)
        {
            var path = DirectoryFor(result.Target);
            try
            {
                using var lease = Lease(path);
                var previous = ReadLocal(path);
                var saved = previous?.Observation;
                if (saved != null && (!latest.Binding.Continues(saved.Binding) ||
                    (saved.RefreshedAt ?? saved.CheckedAt) > latest.CheckedAt))
                    return;

                var directories = saved?.Directories.ToDictionary(entry => entry.Key,
                    entry => saved.Binding == latest.Binding || entry.Value.Binding != null
                        ? entry.Value : entry.Value with { Binding = saved.Binding }, StringComparer.Ordinal) ??
                    new Dictionary<string, GogArchiveLocalDirectory>(StringComparer.Ordinal);
                bool Replaces(string directory) => latest.Directories.ContainsKey(directory) ||
                    latest.Status == GogArchiveLocalStatus.Complete && roots.Any(root =>
                        root != "." && GogArchiveManifestStore.ContainsDirectory(root, directory));

                foreach (var directory in directories.Keys.Where(Replaces).ToArray())
                    directories.Remove(directory);
                foreach (var (directory, observation) in latest.Directories)
                    directories[directory] = observation;
                var findings = (saved?.Findings ?? []).Where(finding => !Replaces(GogArchiveManifestStore.FindingDirectory(finding)));
                var observationTime = saved?.CheckedAt ?? latest.CheckedAt;
                var merged = latest with
                {
                    CheckedAt = observationTime,
                    RefreshedAt = latest.CheckedAt,
                    Status = saved?.Status ?? GogArchiveLocalStatus.Partial,
                    Directories = directories,
                    Findings = [.. findings, .. latest.Findings]
                };
                Write(path, "local", new GogArchiveLocalHistory(previous?.AttemptedAt ?? latest.CheckedAt,
                    previous?.Status ?? GogArchiveLocalStatus.Partial, previous?.CompletedAt, merged));
            }
            catch (Exception ex) when (IsCacheError(ex)) { Report("Write", "local", ex); }
        }
    }

    internal void RecordOffers(GogArchiveTarget target, GogArchiveCheckBinding binding, string account,
        IEnumerable<GogArchiveOfferObservation> observations)
    {
        UpdateBuckets(target, observations, row => row.ProductId, (prior, rows) =>
        {
            var previous = prior.Account != account ? [] : prior.OfferBinding == binding ? prior.Offers :
                prior.Offers.Select(row => row with { Binding = row.Binding ?? prior.OfferBinding }).ToArray();
            var byVariant = previous.ToDictionary(OfferKey);
            foreach (var row in rows)
            {
                var key = OfferKey(row);
                var old = byVariant.GetValueOrDefault(key);
                if (old?.AttemptedAt > row.AttemptedAt)
                    continue;
                byVariant[key] = row.CarryPreviousSuccess(old != null &&
                    binding.Continues(old.Binding ?? prior.OfferBinding) ? old : null);
            }
            return prior with { Account = account, OfferBinding = binding, Offers = byVariant.Values.ToArray() };
        });

        static (string, GogInstallPlatform?, string?) OfferKey(GogArchiveOfferObservation row) =>
            (row.ProductId, row.Platform, row.Language);
    }

    internal void RemoveGeneration(GogArchiveTarget target, string product, string generation) =>
        UpdateBuckets(target, new[] { product }, id => id, (prior, _) => prior with
        {
            Content = [.. prior.Content.Where(c => c.ProductId != product || c.Generation != generation)],
            // An offer can describe the surviving download even when the comparison
            // was made against its predecessor. Keep the provider revision and time.
            Offers = [.. prior.Offers.Select(o => o.ProductId == product ? o with
            {
                MatchingGeneration = o.MatchingGeneration == generation ? null : o.MatchingGeneration,
                Generations = [.. o.Generations.Where(id => id != generation)]
            } : o)]
        });

    internal Task RecordContentAsync(GogArchiveTarget target, GogArchiveCheckBinding binding,
        IReadOnlyList<GogArchiveContentObservation> observations) => Task.Run(() =>
            RecordContent(target, binding, observations));

    internal void RecordContent(GogArchiveTarget target, GogArchiveCheckBinding binding,
        IReadOnlyList<GogArchiveContentObservation> observations) =>
        UpdateBuckets(target, observations, row => row.ProductId, (prior, rows) =>
        {
            var previous = prior.ContentBinding == binding ? prior.Content :
                prior.Content.Select(row => row with { Binding = row.Binding ?? prior.ContentBinding }).ToArray();
            var byGeneration = previous.ToDictionary(row => (row.ProductId, row.Generation));
            foreach (var row in rows)
            {
                var key = (row.ProductId, row.Generation);
                var old = byGeneration.GetValueOrDefault(key);
                if (old?.AttemptedAt > row.AttemptedAt)
                    continue;
                byGeneration[key] = row with { SucceededAt = row.SucceededAt ?? old?.SucceededAt };
            }
            return prior with { ContentBinding = binding, Content = byGeneration.Values.ToArray() };
        });

    private void UpdateBuckets<T>(GogArchiveTarget target, IEnumerable<T> observations, Func<T, string> product,
        Func<GogArchiveCheckShard, IEnumerable<T>, GogArchiveCheckShard> update)
    {
        if (!target.IsConfirmed)
            return;
        lock (_gate)
        {
            var directory = DirectoryFor(target);
            var groups = observations.GroupBy(row => Bucket(product(row))).ToArray();
            if (groups.Length == 0)
                return;
            try
            {
                using var lease = Lease(directory);
                foreach (var bucket in groups)
                {
                    var name = $"products-{bucket.Key:X}";
                    var prior = ReadShard(directory, name) ?? new(null, null, [], null, []);
                    try { Write(directory, name, update(prior, bucket)); }
                    catch (Exception ex) when (IsCacheError(ex)) { Report("Write", name, ex); }
                }
            }
            catch (Exception ex) when (IsCacheError(ex)) { Report("Write", "products", ex); }
        }
    }

    private static FileStream Lease(string path)
    {
        var directory = StoreDirectoryDeletionHelper.PrepareDirectory(path);
        var file = Path.Combine(path, "write.lock");
        var entry = StoreDirectoryDeletionHelper.ReadRegularChild(directory, file, singleLink: true);
        return OpenRegularFile(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, entry, out _, exclusiveLease: true);
    }

    private string DirectoryFor(GogArchiveTarget target) => Path.Combine(_root, GogArchiveImportCheckpoint.Hash(target.Identity!));

    private static int Bucket(string product)
    {
        uint hash = 0;
        foreach (var digit in product)
            hash = unchecked(hash * 31 + digit);
        return (int)(hash % BucketCount);
    }

    private GogArchiveLocalHistory? ReadLocal(string path)
    {
        var local = Read<GogArchiveLocalHistory>(path, "local");
        if (local == null || !Enum.IsDefined(local.Status))
            return null;
        if (local.Observation is { } existing && (existing.Binding == null || existing.Directories == null ||
            existing.Directories.Values.Any(row => row is not { Files: not null }) ||
            existing.Findings == null || existing.Findings.Any(row => row?.Path == null)))
            return null;
        return local;
    }

    private GogArchiveCheckShard? ReadShard(string path, string name)
    {
        var shard = Read<GogArchiveCheckShard>(path, name);
        if (shard is not { Offers: not null, Content: not null })
            return null;
        return shard with
        {
            Offers = shard.Offers.Where(row => row is { ProductId: not null, Generations: not null } && Enum.IsDefined(row.Status))
                .Select(RejectRestrictedObservation)
                .DistinctBy(row => (row.ProductId, row.Platform, row.Language)).ToArray(),
            Content = shard.Content.Where(row => row is { ProductId: not null, Generation: not null, Parts: not null } &&
                    Enum.IsDefined(row.Status) && row.Parts.All(part => part?.Name != null && Enum.IsDefined(part.Finding)))
                .DistinctBy(row => (row.ProductId, row.Generation)).ToArray()
        };
    }

    private static GogArchiveOfferObservation RejectRestrictedObservation(GogArchiveOfferObservation row)
    {
        if (row.Offer is not { } offer || IsCompleteProviderOffer(offer))
            return row;
        // Earlier builds persisted the restricted download as a successful comparison.
        // Once it replaced an earlier observation, that earlier result cannot be inferred.
        return row with { SucceededAt = null, LastSuccessfulStatus = null, LastSuccessfulVersion = null,
            MatchingGeneration = null, Revision = null, Offer = null,
            Problem = row.Problem is { IsFailure: true, Endpoint: GogArchiveApiEndpoint.Checksum } problem
                ? problem : new(GogArchiveCheckIssue.IncompleteChecksum, GogArchiveApiEndpoint.Checksum) };
    }

    private T? Read<T>(string path, string name, bool strict = false) where T : class
    {
        try
        {
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(path);
            var file = Path.Combine(path, name + ".json");
            if (StoreDirectoryDeletionHelper.ReadRegularChild(directory, file, singleLink: true) is not { } entry)
                return null;
            using var stream = OpenRegularFile(file, FileMode.Open, FileAccess.Read, entry);
            var length = stream.Length;
            if (length <= 0 || length > MaximumBytes)
                throw new InvalidDataException("Invalid stored result size.");
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            return stream.ReadByte() == -1 && JsonSerializer.Deserialize<Document<T>>(bytes, Json) is { Version: 1, Data: not null } doc
                ? doc.Data : throw new InvalidDataException("Unsupported or incomplete result document.");
        }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (!strict && IsCacheError(ex))
        {
            Report("Read", name, ex);
            return null;
        }
    }

    private void Write<T>(string path, string name, T data, bool presentation = true)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Document<T>(1, data), Json);
        if (bytes.Length > MaximumBytes)
            throw new InvalidDataException("Stored result exceeds its size limit.");
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(path);
        StoreDirectoryDeletionHelper.WriteRegularChildAtomically(directory, Path.Combine(path, name + ".json"), stream =>
        {
            stream.Write(bytes);
            var file = (FileStream)stream;
            file.Flush();
            Synchronize(file.SafeFileHandle, "stored GOG archive check");
            if (presentation) beforePublish?.Invoke();
        }, singleLink: true);
        using var handle = new DirectoryHandle(directory.Path, directory.Entry);
        handle.Flush();
    }

    private void Report(string operation, string document, Exception error) => errors?.Report(new(
        $"GogArchiveChecks.{operation}", ErrorSeverity.Warning, nameof(GogArchiveCheckStore),
        $"Could not {operation.ToLowerInvariant()} stored GOG archive results ({document}, {error.GetType().Name}, 0x{error.HResult:X8})."));

    internal void ReportObservationFailure(Exception error) => Report("Observe", "archive change", error);

    private static bool IsCacheError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException;
}
