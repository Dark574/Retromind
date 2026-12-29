using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal const int MaxReceiptBytes = 1024 * 1024;

    internal Task<GogArchiveReceiptIndex> ReadPackagesAsync(DownloadSettings selection, GogArchiveManifestSnapshot expected,
        CancellationToken ct = default) => Task.Run(() =>
    {
        try
        {
            using var archive = Open(selection);
            if (!IsSameArchive(archive, expected) || expected.Status != GogArchiveManifestStatus.Ready ||
                !SameSnapshot(Read(archive), expected))
                return new GogArchiveReceiptIndex([], [new(".", GogArchiveReceiptProblem.Unsafe)]);
            var found = new List<GogArchivePackageReceipt>();
            var issues = new List<GogArchiveReceiptIssue>();
            foreach (var path in expected.Assignments.Select(entry => entry.RelativePath).Distinct(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                ReadPackagesInDirectory(archive, path, found, issues, ct);
            }
            archive.Verify();
            return new GogArchiveReceiptIndex(found, issues);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return new GogArchiveReceiptIndex([], [new(".", GogArchiveReceiptProblem.Unsafe)]);
        }
    }, ct);

    internal GogArchiveReceiptIndex ReadImportReceipts(DownloadSettings selection, GogArchiveManifestSnapshot expected,
        IEnumerable<string> directories, CancellationToken ct)
    {
        using var archive = Open(selection);
        if (!IsSameArchive(archive, expected) || !SameSnapshot(Read(archive), expected))
            throw new IOException("The archive manifest changed during the import preview.");
        var receipts = new List<GogArchivePackageReceipt>();
        var issues = new List<GogArchiveReceiptIssue>();
        foreach (var path in directories)
        {
            ct.ThrowIfCancellationRequested();
            if (IsRelativeDirectory(path))
                ReadPackagesInDirectory(archive, path, receipts, issues, ct);
        }
        archive.Verify();
        return new(receipts, issues);
    }

    internal (GogArchiveLocalStatus Status, IReadOnlyList<GogArchivePackageReceipt> Receipts,
        IReadOnlyList<GogArchivePackageReceipt> Unchanged, IReadOnlyList<GogArchivePackageReceipt> Retired,
        IReadOnlyList<GogArchiveReceiptIssue> Issues) ReadImportVerificationEvidence(DownloadSettings selection,
        GogArchiveManifestSnapshot expected, string? productId, CancellationToken ct)
    {
        using var archive = Open(selection);
        if (!WriterIdle(archive))
            return (GogArchiveLocalStatus.Busy, [], [], [], []);
        var overview = ReadOverview(archive, ct, checkMissingReceipts: false);
        if (!IsSameArchive(archive, expected) || !SameSnapshot(overview.Manifest, expected))
            return (GogArchiveLocalStatus.Changed, [], [], [], []);

        var receipts = new List<GogArchivePackageReceipt>();
        var unchanged = new List<GogArchivePackageReceipt>();
        var retired = new List<GogArchivePackageReceipt>();
        var unreliable = overview.Issues.Where(issue => issue.Problem != GogArchiveReceiptProblem.MissingDirectory)
            .Select(issue => Path.GetDirectoryName(issue.RelativePath) is { Length: > 0 } directory ? directory : ".")
            .ToHashSet(StringComparer.Ordinal);
        foreach (var group in overview.Receipts.Where(receipt => productId == null || receipt.Assignment.ProductId == productId)
            .GroupBy(receipt => receipt.SourceDirectory))
        {
            ct.ThrowIfCancellationRequested();
            LinuxFileSystemHelper.DirectoryHandle? opened;
            try { opened = archive.OpenDirectory(group.Key); }
            catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
            {
                receipts.AddRange(group);
                continue;
            }
            using var source = opened;
            foreach (var receipt in group)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // Generations already removed by cleanup do not need to be verified again.
                    var removed = receipt.RemovedPartIndices.ToArray();
                    if (removed.Length > 0 && (receipt.IsFullyRemoved ||
                            receipt.Cleanup?.Steps.All(step => step.State is GogArchiveCleanupStepState.Removed or GogArchiveCleanupStepState.Shared) == true) &&
                        removed.All(index => source?.ReadEntry(receipt.Files[index].RelativePath, out _) == null))
                    {
                        retired.Add(receipt);
                        continue;
                    }
                    if (receipt.Evidence != GogArchiveReceiptEvidence.LocalDownload && source != null && !unreliable.Contains(receipt.Assignment.RelativePath) &&
                        !receipt.HasRemoval &&
                        (receipt.SourceIdentity is not { } expectedSource ||
                            GogArchiveRecordedFileStamp.SameLocalIdentity(expectedSource, source.Identity)) &&
                        receipt.Files.All(file => source.ObserveFile(file.RelativePath) is { } actual &&
                            file.RecordedFileIdentity.MatchesLocalObservation(actual)))
                        unchanged.Add(receipt);
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException) { }
                receipts.Add(receipt);
            }
        }
        if (productId != null)
            receipts.AddRange(overview.Receipts.Where(receipt => receipt.Assignment.ProductId != productId));

        if (!WriterIdle(archive))
            return (GogArchiveLocalStatus.Busy, [], [], [], []);
        return MatchesOverview(archive, overview, ct)
            ? (GogArchiveLocalStatus.Complete, receipts, unchanged, retired, overview.Issues)
            : (GogArchiveLocalStatus.Changed, [], [], [], []);
    }

    internal bool IsRecordedAtCurrentLocation(DownloadSettings selection, GogArchiveManifestSnapshot expected,
        GogArchivePackageReceipt receipt)
    {
        try
        {
            using var archive = Open(selection);
            if (!IsSameArchive(archive, expected) || !IsCurrentReceiptAssignment(archive, expected, receipt))
                return false;
            using var directory = archive.OpenDirectory(receipt.SourceDirectory);
            return directory != null && MatchesFiles(archive, directory, receipt) &&
                FindReceipt(archive, receipt.Assignment.RelativePath, receipt.FileName) is { } stored &&
                stored.GenerationId == receipt.GenerationId && stored.VerifiedUtc == receipt.VerifiedUtc;
        }
        catch (Exception ex) when (IsFileError(ex)) { return false; }
    }

    internal GogArchiveAdoptionItem ConfirmPreviouslyRecorded(DownloadSettings selection,
        GogArchiveManifestSnapshot expected, GogArchivePackageReceipt receipt, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            using var archive = Open(selection);
            if (!IsSameArchive(archive, expected) || !IsCurrentReceiptAssignment(archive, expected, receipt))
                return Outcome(GogArchiveAdoptionStatus.StaleAssignment);
            using var lease = archive.TryLease();
            if (lease == null)
                return Outcome(GogArchiveAdoptionStatus.Busy);
            if (!IsCurrentReceiptAssignment(archive, expected, receipt))
                return Outcome(GogArchiveAdoptionStatus.StaleAssignment);
            using var directory = archive.OpenDirectory(receipt.Assignment.RelativePath);
            using var source = archive.OpenDirectory(receipt.SourceDirectory);
            if (directory == null || source == null || !MatchesFiles(archive, source, receipt) ||
                FindReceipt(archive, receipt.Assignment.RelativePath, receipt.FileName) is not { } stored ||
                stored.VerifiedUtc != receipt.VerifiedUtc || !stored.Files.SequenceEqual(receipt.Files))
                return Outcome(GogArchiveAdoptionStatus.Changed);
            directory.Flush();
            archive.VerifyLease();
            return new(receipt.Assignment.ProductId, receipt.SourceDirectory, GogArchiveAdoptionStatus.AlreadyRecorded, stored);
        }
        catch (Exception ex) when (IsFileError(ex)) { return Outcome(GogArchiveAdoptionStatus.Uncertain); }

        GogArchiveAdoptionItem Outcome(GogArchiveAdoptionStatus status) =>
            new(receipt.Assignment.ProductId, receipt.SourceDirectory, status);
    }

    internal GogArchiveAdoptionItem PublishPackage(DownloadSettings selection, GogArchiveManifestSnapshot expected,
        GogArchiveAssignment assignment, string source, LinuxFileSystemHelper.EntryIdentity sourceIdentity,
        GogArchivePackageResult package, Func<bool> providerSessionCurrent, CancellationToken ct)
    {
        if (expected.Status != GogArchiveManifestStatus.Ready || assignment.ProductId != package.Product.Id ||
            !IncludesInstaller(expected.Assignments, assignment, source, package.Parts.Select(part => part.Name)) || package.VariantAmbiguous ||
            package.Evidence is not (GogArchiveEvidence.Current or GogArchiveEvidence.Historical) ||
            package.Parts.Count == 0 || package.Parts.Any(part => part.Status != GogArchivePartStatus.Verified ||
                part.Stamp == null || !IsHex(part.Sha256, 64)))
            return Outcome(GogArchiveAdoptionStatus.Rejected);

        var published = false;
        var names = package.Parts.Select(part => part.Name).ToArray();
        try
        {
            ct.ThrowIfCancellationRequested();
            using var archive = Open(selection);
            if (!IsSameArchive(archive, expected))
                return Outcome(GogArchiveAdoptionStatus.StaleAssignment);
            using var lease = archive.TryLease();
            if (lease == null)
                return Outcome(GogArchiveAdoptionStatus.Busy);
            if (CurrentAdoptionAssignment(archive, assignment, source, names) is not { } current)
                return Outcome(GogArchiveAdoptionStatus.StaleAssignment);

            using var directory = archive.OpenDirectory(assignment.RelativePath);
            using var filesDirectory = archive.OpenDirectory(source);
            if (directory == null || filesDirectory?.Identity != sourceIdentity)
                return Outcome(GogArchiveAdoptionStatus.Changed);
            var receipt = GogArchivePackageReceipt.Create(archive.Id, current, source, package) with
            {
                Origin = GogArchiveReceiptOrigin.Adopted, SourceIdentity = sourceIdentity
            };
            if (receipt.Evidence == GogArchiveReceiptEvidence.Provider &&
                selection.ConfirmedGogImportedCleanupConsent is { } importConsent &&
                selection.CleanupConsentFor(archive.Id) != null)
                receipt = receipt with { ImportCleanupConsent = importConsent };
            if (!GogArchiveReceiptValidator.Validate(receipt, archive.Id, assignment.RelativePath, receipt.FileName))
                return Outcome(GogArchiveAdoptionStatus.Rejected);

            var found = new List<GogArchivePackageReceipt>();
            var issues = new List<GogArchiveReceiptIssue>();
            var observations = new Dictionary<string, GogArchiveDirectoryObservation>(StringComparer.Ordinal);
            ReadPackagesInDirectory(archive, assignment.RelativePath, found, issues, ct, observations);
            if (issues.Count > 0)
                return Outcome(GogArchiveAdoptionStatus.InvalidMetadata);

            var previous = found.FirstOrDefault(prior => prior.GenerationId == receipt.GenerationId);
            VerifyFiles();
            if (previous != null)
            {
                // In particular, finish a previous publication whose directory sync was uncertain.
                var previousStamp = observations[assignment.RelativePath].Metadata
                    .FirstOrDefault(observation => observation.Name == receipt.FileName)?.Stamp
                    ?? throw new IOException("The archive package receipt is missing.");
                SynchronizeExistingMetadata(directory, receipt.FileName, previousStamp);
                archive.VerifyLease();
                RecordVerifiedImport(previous);
                return new(assignment.ProductId, source, GogArchiveAdoptionStatus.AlreadyRecorded, previous);
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, JsonOptions);
            if (bytes.Length > MaxReceiptBytes)
                return Outcome(GogArchiveAdoptionStatus.Rejected);

            directory.Flush();
            Write(archive, receipt.FileName, null, bytes, () => published = true, VerifyFiles, directory);
            VerifyFiles();
            RecordVerifiedImport(receipt);
            return new(assignment.ProductId, source, GogArchiveAdoptionStatus.Saved, receipt, bytes.Length);

            void RecordVerifiedImport(GogArchivePackageReceipt saved)
            {
                if (checks == null)
                    return;
                var observation = package.CheckedAt is { } checkedAt
                    ? VerifiedContent(saved, sourceIdentity,
                        package.Parts.ToDictionary(part => part.Name, part => part.Stamp!.Value, StringComparer.Ordinal), checkedAt)
                    : null;
                RecordArchiveCheckChanges(selection, archive, [saved.Assignment.RelativePath, source],
                    observation == null ? [] : [observation]);
            }

            void VerifyFiles()
            {
                // After publication finish the durability check even if cancellation has arrived.
                if (!published)
                    ct.ThrowIfCancellationRequested();
                if (CurrentAdoptionAssignment(archive, assignment, source, names, previous == null ? found : null) != current)
                    throw new AdoptionChangedException(GogArchiveAdoptionStatus.StaleAssignment);
                if (archive.FindDirectory(assignment.RelativePath) != directory.Identity ||
                    archive.FindDirectory(source) != sourceIdentity || !MatchesFiles(archive, filesDirectory, receipt) ||
                    receipt.Evidence == GogArchiveReceiptEvidence.Provider && !providerSessionCurrent() ||
                    receipt.Evidence == GogArchiveReceiptEvidence.Historical && !MatchesLegacy(filesDirectory, receipt))
                    throw new AdoptionChangedException(GogArchiveAdoptionStatus.Changed);
            }
        }
        catch (AdoptionChangedException ex)
        {
            return Outcome(published ? GogArchiveAdoptionStatus.Uncertain : ex.Status);
        }
        catch (GogArchiveVolumeException) when (!published)
        {
            return Outcome(GogArchiveAdoptionStatus.StaleAssignment);
        }
        catch (Exception ex) when (IsFileError(ex) || ex is EntryPointNotFoundException)
        {
            return Outcome(published ? GogArchiveAdoptionStatus.Uncertain : GogArchiveAdoptionStatus.Failed);
        }

        GogArchiveAdoptionItem Outcome(GogArchiveAdoptionStatus status) => new(assignment.ProductId, source, status);
    }

    private static bool IsSameArchive(Archive archive, GogArchiveManifestSnapshot expected) =>
        archive.Directory.Identity == expected.DirectoryIdentity && archive.Id == expected.ArchiveId &&
        FileSystemPathIdentity.Equals(archive.Root, expected.Root);

    internal static bool IncludesInstaller(IEnumerable<GogArchiveAssignment> assignments, GogArchiveAssignment assignment,
        string source, IEnumerable<string> names)
    {
        if (!ContainsDirectory(assignment.RelativePath, source))
            return false;
        var files = names.ToHashSet(StringComparer.Ordinal);
        return (assignment.HasDirectoryScope || assignment.BoundInstallers.Any(Matches)) &&
            !assignments.Any(other => other.ProductId != assignment.ProductId && other.BoundInstallers.Any(Matches));

        bool Matches(GogArchiveInstallerReference reference) => reference.Directory == source && files.Contains(reference.FileName);
    }

    private static bool IsCurrentReceiptAssignment(Archive archive, GogArchiveManifestSnapshot expected, GogArchivePackageReceipt receipt)
    {
        var assignment = expected.Assignments.FirstOrDefault(entry => SameBinding(entry, receipt.Assignment));
        var names = receipt.Files.Select(file => file.RelativePath);
        return assignment != null &&
            IncludesInstaller(expected.Assignments, assignment, receipt.SourceDirectory, names) &&
            CurrentAdoptionAssignment(archive, assignment, receipt.SourceDirectory, names) != null;
    }

    private static GogArchiveAssignment? CurrentAdoptionAssignment(Archive archive, GogArchiveAssignment expected,
        string source, IEnumerable<string> names, IReadOnlyList<GogArchivePackageReceipt>? receipts = null)
    {
        archive.Verify();
        var current = ReadDocument(archive, GogArchiveManifest.FileName, verifyDirectories: false);
        if (current.Status != GogArchiveManifestStatus.Ready)
            return null;
        if (receipts != null && names.Intersect(EffectiveIgnoredImportFiles(current.Document, receipts)[source],
                FileSystemPathIdentity.Comparer).Any())
            throw new AdoptionChangedException(GogArchiveAdoptionStatus.Ignored);
        var assignments = current.Document!.Assignments;
        var assignment = assignments.FirstOrDefault(entry => SameBinding(entry, expected));
        return assignment != null && IncludesInstaller(assignments, assignment, source, names) ? assignment : null;
    }

    private static bool IsCurrentAssignment(Archive archive, GogArchiveManifestSnapshot expected, GogArchiveAssignment assignment)
    {
        archive.Verify();
        var current = ReadDocument(archive, GogArchiveManifest.FileName, verifyDirectories: false);
        return current.Status == GogArchiveManifestStatus.Ready && current.Identity == expected.PrimaryIdentity &&
            current.Document!.Assignments.Contains(assignment) && expected.Assignments.Contains(assignment);
    }

    private static bool MatchesFiles(Archive archive, LinuxFileSystemHelper.DirectoryHandle source,
        GogArchivePackageReceipt receipt, bool historicalReceipt = false)
    {
        archive.Verify();
        var allowMountChange = historicalReceipt && receipt.SourceIdentity != null &&
            archive.Directory.ReadExtFileSystemBinding() != null;
        if (historicalReceipt && receipt.SourceIdentity is { } recorded &&
            !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(recorded, source.Identity, allowMountChange))
            return false;
        foreach (var file in receipt.Files)
            if (source.ObserveFile(file.RelativePath) is not { } current ||
                (historicalReceipt ? !file.RecordedFileIdentity.MatchesArchiveObservation(current, allowMountChange) :
                    current != file.FileIdentity))
                return false;
        return archive.FindDirectory(receipt.SourceDirectory) == source.Identity;
    }

    private static bool MatchesLegacy(LinuxFileSystemHelper.DirectoryHandle directory, GogArchivePackageReceipt receipt)
    {
        var name = ".retromind-gog-payload-v1-" + receipt.PackageRevision + ".json";
        if (directory.ReadRegularFile(name) is not { } entry)
            return false;
        using var stream = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, entry, out _);
        var legacy = GogInstallerPayload.ReadAsync(stream, CancellationToken.None).GetAwaiter().GetResult();
        return legacy is { Version: 1, Files: not null } && legacy.PackageRevision == receipt.PackageRevision &&
            legacy.Revision == receipt.PayloadRevision && legacy.Files.Length == receipt.Files.Length &&
            legacy.Files.Zip(receipt.Files).All(pair => pair.First.Name == pair.Second.RelativePath &&
                pair.First.Size == pair.Second.Size && string.Equals(pair.First.Sha256, pair.Second.Sha256,
                    StringComparison.OrdinalIgnoreCase)) && directory.ReadRegularFile(name) == entry;
    }

    private static GogArchivePackageReceipt? FindReceipt(Archive archive, string gamePath, string name)
    {
        using var directory = archive.OpenDirectory(gamePath);
        var receipt = directory == null ? null : ReadPackage(archive, directory, gamePath, name).Receipt;
        return receipt?.Pending == null ? receipt : null;
    }

    private static void ReadPackagesInDirectory(Archive archive, string relative,
        List<GogArchivePackageReceipt> found, List<GogArchiveReceiptIssue> issues, CancellationToken ct,
        Dictionary<string, GogArchiveDirectoryObservation>? observations = null, List<string>? names = null)
    {
        using var directory = archive.OpenDirectory(relative);
        if (directory == null)
        {
            observations?.Add(relative, new(null, []));
            if (observations != null)
                issues.Add(new(relative, GogArchiveReceiptProblem.MissingDirectory));
            return;
        }
        var stamp = observations == null ? (LinuxFileSystemHelper.FileStamp?)null : directory.ObserveDirectory();
        List<GogArchiveReceiptObservation> metadata = [];
        List<string>? installers = observations == null ? null : [];
        var generations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in directory.EnumerateNames())
        {
            ct.ThrowIfCancellationRequested();
            names?.Add(name);
            if (!IsReceiptName(name))
            {
                if (installers != null && GogArchiveInventory.LooksLikeInstaller(name))
                    installers.Add(name);
                continue;
            }
            try
            {
                var before = observations == null ? null : directory.ObserveFile(name);
                var (receipt, problem) = ReadPackage(archive, directory, relative, name);
                if (before is { } inspected)
                {
                    if (directory.ObserveFile(name) != inspected)
                        throw new IOException("A package receipt changed while it was read.");
                    metadata.Add(new(name, inspected));
                }
                if (receipt == null)
                    issues.Add(new(FromDirectory(relative, name), problem));
                else if (!generations.Add(receipt.GenerationId))
                    issues.Add(new(FromDirectory(relative, name), GogArchiveReceiptProblem.Conflicting));
                else if (receipt.Pending != null)
                    issues.Add(new(FromDirectory(relative, name), GogArchiveReceiptProblem.PublicationPending,
                        receipt.Assignment.ProductId, receipt));
                else
                    found.Add(receipt);
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                issues.Add(new(FromDirectory(relative, name), GogArchiveReceiptProblem.Unsafe));
            }
        }
        if (archive.FindDirectory(relative) != directory.Identity)
            throw new IOException("An assigned directory changed during receipt discovery.");
        if (stamp != null && directory.ObserveDirectory() != stamp)
            throw new IOException("An assigned directory changed during receipt discovery.");
        observations?.Add(relative, new(stamp, metadata, installers));
    }

    private static (GogArchivePackageReceipt? Receipt, GogArchiveReceiptProblem Problem) ReadPackage(
        Archive archive, LinuxFileSystemHelper.DirectoryHandle directory, string relative, string name)
    {
        try
        {
            if (directory.ReadRegularFile(name) is not { } entry)
                return (null, GogArchiveReceiptProblem.Unsafe);
            using var stream = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, entry, out _);
            if (stream.Length is <= 0 or > MaxReceiptBytes)
                return (null, GogArchiveReceiptProblem.Damaged);
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1 || directory.ReadRegularFile(name) != entry)
                return (null, GogArchiveReceiptProblem.Unsafe);
            return DecodePackage(bytes, archive.Id, relative, name);
        }
        catch (Exception ex) when (ex is JsonException or EndOfStreamException)
        {
            return (null, GogArchiveReceiptProblem.Damaged);
        }
    }

    private static (GogArchivePackageReceipt? Receipt, GogArchiveReceiptProblem Problem) DecodePackage(byte[] bytes,
        string archiveId, string relative, string name)
    {
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("schemaVersion", out var schema) ||
            schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version))
            return (null, GogArchiveReceiptProblem.Damaged);
        if (!GogArchivePackageReceipt.SupportsSchema(version))
            return (null, GogArchiveReceiptProblem.UnsupportedVersion);
        var receipt = json.RootElement.Deserialize<GogArchivePackageReceipt>(JsonOptions);
        if (receipt == null)
            return (null, GogArchiveReceiptProblem.Damaged);
        if (receipt.ArchiveId != archiveId)
            return (null, GogArchiveReceiptProblem.ForeignArchive);
        return GogArchiveReceiptValidator.Validate(receipt, archiveId, relative, name)
            ? (receipt, default) : (null, GogArchiveReceiptProblem.Conflicting);
    }

    private static bool IsReceiptPart(string? name) => GogArchiveStructure.IsReceiptPart(name);
    private static bool IsReceiptName(string name) =>
        name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    private static bool IsHex(string? value, int size) => GogArchiveStructure.IsHex(value, size);
    internal static bool ContainsDirectory(string root, string source) => GogArchiveStructure.ContainsDirectory(root, source);
    private static string FromDirectory(string directory, string name) => GogArchiveStructure.FromDirectory(directory, name);
    private sealed class AdoptionChangedException(GogArchiveAdoptionStatus status) : IOException
    {
        internal GogArchiveAdoptionStatus Status { get; } = status;
    }
}
