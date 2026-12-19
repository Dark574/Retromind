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
        var originalRemovals = ImportOriginalRemovals(expected, receipts, issues);
        archive.Verify();
        return new(receipts, issues) { OriginalRemovals = originalRemovals };
    }

    internal (GogArchiveLocalStatus Status, IReadOnlyList<GogArchivePackageReceipt> Receipts,
        IReadOnlyList<GogArchivePackageReceipt> Unchanged, IReadOnlyList<GogArchivePackageReceipt> Retired,
        IReadOnlySet<GogOriginalKey> RemovedOriginals, IReadOnlyList<GogArchiveReceiptIssue> Issues) ReadImportVerificationEvidence(DownloadSettings selection,
        GogArchiveManifestSnapshot expected, string? productId, CancellationToken ct)
    {
        using var archive = Open(selection);
        if (!WriterIdle(archive))
            return (GogArchiveLocalStatus.Busy, [], [], [], new HashSet<GogOriginalKey>(), []);
        var overview = ReadOverview(archive, ct, checkMissingReceipts: false);
        if (!IsSameArchive(archive, expected) || !SameSnapshot(overview.Manifest, expected))
            return (GogArchiveLocalStatus.Changed, [], [], [], new HashSet<GogOriginalKey>(), []);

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
                    if (source != null && !unreliable.Contains(receipt.Assignment.RelativePath) &&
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

        var removedOriginals = JournaledOriginalRemovals(overview).Where(removed => (productId == null ||
            removed.Key.ProductId == productId) && RemovedFilesStillAbsent(archive, removed.Key.Installer.Directory, removed.Files))
            .Select(removed => removed.Key).ToHashSet();
        if (!WriterIdle(archive))
            return (GogArchiveLocalStatus.Busy, [], [], [], new HashSet<GogOriginalKey>(), []);
        return MatchesOverview(archive, overview, ct)
            ? (GogArchiveLocalStatus.Complete, receipts, unchanged, retired, removedOriginals, overview.Issues)
            : (GogArchiveLocalStatus.Changed, [], [], [], new HashSet<GogOriginalKey>(), []);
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
                receipt = receipt with { SchemaVersion = GogArchivePackageReceipt.ArchiveLifecycleSchema, ImportCleanupConsent = importConsent };
            if (!ValidateReceipt(receipt, archive.Id, assignment.RelativePath, receipt.FileName))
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
        return ValidateReceipt(receipt, archiveId, relative, name)
            ? (receipt, default) : (null, GogArchiveReceiptProblem.Conflicting);
    }

    private static bool ValidateReceipt(GogArchivePackageReceipt receipt, string archiveId, string relative, string name)
    {
        if (!GogArchivePackageReceipt.SupportsSchema(receipt.SchemaVersion) ||
            receipt.ArchiveId != archiveId ||
            !IsAssignment(receipt.Assignment) || receipt.Assignment.RelativePath != relative ||
            !IsRelativeDirectory(receipt.SourceDirectory) || !ContainsDirectory(relative, receipt.SourceDirectory) ||
            !ValidPublicationLayout(receipt) ||
            receipt.VerifiedUtc == default || !Enum.IsDefined(receipt.Platform) || !IsHex(receipt.PackageRevision, 64) ||
            !IsHex(receipt.PayloadRevision, 64) || !IsHex(receipt.GenerationId, 64) ||
            name != receipt.FileName || receipt.Files.IsDefaultOrEmpty || !Enum.IsDefined(receipt.Origin) ||
            receipt.Replaces.Length > 128 ||
            receipt.Replaces.Any(link => link == null || !IsHex(link.GenerationId, 64) ||
                link.GenerationId == receipt.GenerationId || !IsHex(link.PackageRevision, 64) || !IsHex(link.PayloadRevision, 64)) ||
            receipt.Replaces.Select(link => link.GenerationId).Distinct(StringComparer.Ordinal).Count() != receipt.Replaces.Length ||
            receipt.CleanupConsent == Guid.Empty || receipt.CleanupConsent != null && receipt.Replaces.IsEmpty && receipt.OriginalPublication == null &&
                receipt is not { CleanupAuthorityRetired: true, InstallCleanup.IsOpen: false } ||
            receipt.ImportCleanupConsent is { } importedAt && (importedAt == Guid.Empty || !receipt.UsesPublicationCleanup ||
                receipt.Origin != GogArchiveReceiptOrigin.Adopted || receipt.Evidence != GogArchiveReceiptEvidence.Provider) ||
            receipt.ImportedCleanupConsent is { } imported && (imported == Guid.Empty || receipt.CleanupConsent == null ||
                receipt.Replaces.IsEmpty || receipt.Pending != null && !receipt.UsesPublicationCleanup || receipt.Origin != GogArchiveReceiptOrigin.Downloaded ||
                receipt.Evidence != GogArchiveReceiptEvidence.Provider) ||
            receipt.UsesPublicationCleanup && (receipt.InstallCleanup != null || receipt.OriginalPublication != null ||
                receipt.PreparedByInstallation != null || receipt.CleanupConsent != null && receipt.DownloadCompletion == null ||
                receipt.DownloadCompletion is { } publication &&
                (receipt.Replaces.Length != 1 || !publication.Predecessors.SequenceEqual(receipt.Replaces.Select(link => link.GenerationId)) ||
                    receipt.Pending is { } pendingPublication && pendingPublication.DirectoryName != ".incoming-" + publication.Operation.ToString("N"))) ||
            receipt.InstallCleanup is { } installation && (installation.Operation == Guid.Empty || receipt.CleanupConsent == null ||
                installation.Abandoned && (installation.Completed || !receipt.CleanupAuthorityRetired) ||
                installation.SupersededBy is { } successor && (successor == Guid.Empty || !installation.Abandoned)) ||
            receipt.DownloadCompletion is { } completed && (completed.Operation == Guid.Empty || receipt.CleanupConsent == null ||
                receipt.InstallCleanup != null || receipt.Replaces.IsEmpty || completed.Predecessors.IsDefaultOrEmpty ||
                completed.Predecessors.Length > 128 || completed.Predecessors.Any(id => !IsHex(id, 64) || id == receipt.GenerationId)) ||
            receipt.SourceIdentity is { } source && (!source.IsDirectory || source.Inode == 0) ||
            !ValidOriginalPublication(receipt) || !ValidRemovalHistory(receipt) || receipt.PreparedByInstallation == Guid.Empty ||
            (!receipt.Replaces.IsEmpty || receipt.OriginalPublication != null || receipt.PreparedByInstallation != null ||
                !receipt.PreparedPublications.IsDefaultOrEmpty && receipt.PreparedPublications.Any(publication =>
                    publication.Completion != GogOriginalCompletion.ReviewedRemoval)) && receipt.Origin != GogArchiveReceiptOrigin.Downloaded ||
            (!receipt.Replaces.IsEmpty || receipt.OriginalPublication != null || !receipt.PreparedPublications.IsDefaultOrEmpty ||
                receipt.PreparedByInstallation != null) && (receipt.Origin is not (GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted) ||
                    receipt.Evidence != GogArchiveReceiptEvidence.Provider || string.IsNullOrWhiteSpace(receipt.GroupId) || receipt.SourceIdentity == null))
            return false;

        var names = new HashSet<string>(StringComparer.Ordinal);
        if (receipt.Files.Any(file => file == null || !IsReceiptPart(file.RelativePath) || !names.Add(file.RelativePath) ||
                file.Size <= 0 || file.FileIdentity.Size != file.Size || !file.FileIdentity.Identity.IsRegularFile ||
                file.FileIdentity.Identity.Inode == 0 || !IsHex(file.Sha256, 64)))
            return false;
        if (receipt.ModeObservation is { } observation &&
            (receipt.Evidence != GogArchiveReceiptEvidence.Provider || observation.ObservedUtc == default ||
                !IsHex(observation.ReplacementGeneration, 64) || observation.ReplacementGeneration == receipt.GenerationId ||
                observation.Parts.IsDefaultOrEmpty || observation.Parts.Any(part =>
                    part == null || !names.Contains(part.RelativePath) || ((int)part.Mode & ~0x0fff) != 0) ||
                observation.Parts.Select(part => part.RelativePath).Distinct(StringComparer.Ordinal).Count() != observation.Parts.Length))
            return false;
        var validEvidence = receipt.Evidence switch
        {
            GogArchiveReceiptEvidence.Provider => receipt.Management == GogArchiveManagement.Confirmed &&
                !string.IsNullOrWhiteSpace(receipt.Language) && receipt.Files.All(file => IsHex(file.ProviderMd5, 32)),
            GogArchiveReceiptEvidence.LocalDownload => receipt.Management == GogArchiveManagement.HistoricalRestricted &&
                receipt.Files.All(file => file.ProviderMd5 == null && file.ProviderSize == null),
            GogArchiveReceiptEvidence.Historical => receipt.Management == GogArchiveManagement.HistoricalRestricted &&
                receipt.Language == null && receipt.GroupId == null && receipt.VersionLabel == null &&
                receipt.Files.All(file => file.ProviderMd5 == null),
            _ => false
        };
        if (!validEvidence || receipt.ComputeGenerationId() != receipt.GenerationId)
            return false;
        if (receipt.Cleanup is { } cleanup &&
            (receipt.Evidence != GogArchiveReceiptEvidence.Provider && !(receipt.Evidence == GogArchiveReceiptEvidence.Historical && cleanup.OriginalRevision != null) || receipt.Origin is not
                (GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted) ||
             cleanup.JobId == Guid.Empty || cleanup.Consent == Guid.Empty || !IsHex(cleanup.Replacement, 64) ||
             cleanup.Replacement == receipt.GenerationId || cleanup.OriginalApproved && receipt.Origin != GogArchiveReceiptOrigin.Adopted ||
             cleanup.ReviewedOriginal && (!IsReviewableAdoptedReceipt(receipt) || cleanup.OriginalApproved ||
                 cleanup.OriginalRevision != null || cleanup.JobId != cleanup.Consent || cleanup.Block != GogArchiveCleanupBlock.None ||
                 cleanup.Steps.IsDefaultOrEmpty) ||
             !ValidCleanupWorkspace(cleanup, receipt.Files.Length, i => receipt.Files[i].RelativePath) ||
             !Enum.IsDefined(cleanup.Block) || cleanup.Steps.IsDefault || cleanup.Steps.Length > receipt.Files.Length ||
             cleanup.Steps.Any(step => step == null || step.Index < 0 || step.Index >= receipt.Files.Length ||
                !Enum.IsDefined(step.State) || !Enum.IsDefined(step.Failure) ||
                step.ReviewedStamp is { } reviewed && (step.State != GogArchiveCleanupStepState.Pending ||
                    cleanup.ImportedConsent == null && (cleanup.JobId != cleanup.Consent ||
                        !cleanup.ReviewedOriginal && !IsManagedPublishedGeneration(receipt)) || cleanup.OriginalRevision != null ||
                    ((int)reviewed.Mode & ~0x0fff) != 0 ||
                    !receipt.Files[step.Index].RecordedFileIdentity.MatchesArchiveObservation(reviewed, allowMountChange: true)) ||
                (cleanup.ReviewedOriginal || cleanup.ImportedConsent != null) && (step.OriginalFile != null ||
                    step.State == GogArchiveCleanupStepState.Pending && step.ReviewedStamp == null) ||
                step.Failure != GogArchiveCleanupFailure.None && step.State != GogArchiveCleanupStepState.Failed) ||
             cleanup.Steps.Select(step => step.Index).Distinct().Count() != cleanup.Steps.Length ||
             cleanup.Steps.Count(step => step.State == GogArchiveCleanupStepState.Pending) > 1 ||
             cleanup.OriginalRevision == Guid.Empty || cleanup.OriginalRevision != null && (receipt.Origin != GogArchiveReceiptOrigin.Adopted || cleanup.OriginalApproved) ||
             cleanup.ImportedConsent is { } importedCleanup && (importedCleanup == Guid.Empty || !IsReviewableAdoptedReceipt(receipt) ||
                 cleanup.OriginalApproved || cleanup.ReviewedOriginal || cleanup.OriginalRevision != null) ||
             receipt.Origin == GogArchiveReceiptOrigin.Adopted && !cleanup.OriginalApproved && !cleanup.ReviewedOriginal &&
                 cleanup.OriginalRevision == null && cleanup.ImportedConsent == null && !cleanup.Steps.IsEmpty))
            return false;
        if (receipt.Evidence == GogArchiveReceiptEvidence.Historical)
            return true;
        if (receipt.Evidence == GogArchiveReceiptEvidence.LocalDownload)
            return new GogInstallerPayload(1, receipt.PackageRevision,
                receipt.Files.Select(file => new GogInstallerPayload.FileDigest(file.RelativePath, file.Size, file.Sha256)).ToArray())
                .Revision == receipt.PayloadRevision;

        var variant = new GogArchiveVariant(receipt.Platform, receipt.Language!, receipt.GroupId, receipt.VersionLabel ?? string.Empty,
            receipt.Files.Select(file => new GogArchiveFileMetadata(null, file.RelativePath, file.ProviderSize, file.ProviderMd5)).ToArray());
        var payload = new GogInstallerPayload(1, receipt.PackageRevision,
            receipt.Files.Select(file => new GogInstallerPayload.FileDigest(file.RelativePath, file.Size, file.Sha256)).ToArray());
        return GogArchivePackageReceipt.CurrentRevision(receipt.Assignment.ProductId, variant) == receipt.PackageRevision &&
            payload.Revision == receipt.PayloadRevision;
    }

    private static bool ValidRemovalHistory(GogArchivePackageReceipt receipt)
    {
        if (receipt.RemovalHistory is not { } history)
            return true;
        if (history.RemovedParts.IsDefault || history.Originals.IsDefault)
            return false;
        var uncertain = history.UncertainParts.IsDefault ? [] : history.UncertainParts;
        var recorded = history.RemovedParts.Concat(uncertain).ToArray();
        if (receipt is not { Origin: GogArchiveReceiptOrigin.Restored,
                Cleanup: null, CleanupConsent: null, InstallCleanup: null, DownloadCompletion: null,
                OriginalPublication: null, PreparedPublications.IsDefaultOrEmpty: true, PreparedByInstallation: null, Replaces.IsEmpty: true } ||
            receipt.SchemaVersion < GogArchivePackageReceipt.CurrentSchema ||
            recorded.Length == 0 && history.Originals.IsEmpty ||
            recorded.Length == 0 && history.Replacement != null || recorded.Length != 0 &&
                (receipt.SourceIdentity != null || !IsHex(history.Replacement, 64) || history.Replacement == receipt.GenerationId) ||
            history.ManagedGeneration && (!receipt.IsFullyRemoved || !OwnsGenerationDirectory(receipt)) ||
            recorded.Any(index => index < 0 || index >= receipt.Files.Length) || recorded.Distinct().Count() != recorded.Length)
            return false;
        return history.Originals.All(original => original?.Installer != null &&
            IsRelativeDirectory(original.Installer.Directory) && ContainsDirectory(receipt.Assignment.RelativePath, original.Installer.Directory) &&
            IsReceiptPart(original.Installer.FileName) && !original.Files.IsDefault && ValidNames(original) &&
            (!original.IsComplete || original.Files.Contains(original.Installer.FileName, StringComparer.Ordinal)));

        static bool ValidNames(GogArchiveRemovedOriginal original)
        {
            var names = original.Files.Concat(original.UncertainFiles.IsDefault ? [] : original.UncertainFiles).ToArray();
            return names.Length > 0 && names.Length <= original.FileCount && names.All(IsReceiptPart) &&
                names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length;
        }
    }

    private static bool ValidPublicationLayout(GogArchivePackageReceipt receipt)
    {
        if (receipt.SchemaVersion < GogArchivePackageReceipt.PublicationSchema)
            return receipt.Layout == GogArchivePublicationLayout.Unspecified && receipt.Pending == null;
        if (receipt.UsesPublicationCleanup && receipt.Origin is GogArchiveReceiptOrigin.Adopted or GogArchiveReceiptOrigin.Restored &&
            receipt.Layout == GogArchivePublicationLayout.Unspecified)
            return receipt.Pending == null;
        if (receipt.Origin is not (GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Restored) ||
            receipt.Layout is not (GogArchivePublicationLayout.Flat or GogArchivePublicationLayout.SeparateDirectory) ||
            receipt.Origin == GogArchiveReceiptOrigin.Downloaded && receipt.SourceIdentity == null ||
            !IsPublishedGenerationPath(receipt))
            return false;
        return receipt.Pending is not { } pending ||
            receipt is { Origin: GogArchiveReceiptOrigin.Downloaded, Cleanup: null, InstallCleanup: null,
                OriginalPublication: null, PreparedPublications.IsDefaultOrEmpty: true,
                PreparedByInstallation: null, RemovalHistory: null, ModeObservation: null } &&
            (receipt.UsesPublicationCleanup || receipt is { CleanupConsent: null, Replaces.IsEmpty: true, DownloadCompletion: null }) &&
            receipt.SourceIdentity != null && pending.DirectoryIdentity is { IsDirectory: true, Inode: > 0 } &&
            pending.DirectoryName is { } name && name.StartsWith(".incoming-", StringComparison.Ordinal) &&
            Guid.TryParseExact(name.AsSpan(".incoming-".Length), "N", out _) &&
            (receipt.Evidence == GogArchiveReceiptEvidence.LocalDownload
                ? pending.LocalPayload is { Size: > 0, Identity.IsRegularFile: true, Identity.Inode: > 0 }
                : pending.LocalPayload == null) &&
            (receipt.Layout == GogArchivePublicationLayout.Flat || receipt.SourceIdentity == pending.DirectoryIdentity);
    }

    private static bool ValidOriginalPublication(GogArchivePackageReceipt receipt)
    {
        if (receipt.OriginalPublication is { } regular && (regular.PreparedConsent != null ||
            regular.Completion is GogOriginalCompletion.PreparedInstallation or GogOriginalCompletion.ReviewedRemoval || !Valid(regular))) return false;
        if (receipt.PreparedPublications.IsDefaultOrEmpty) return true;
        var operations = new HashSet<Guid>();
        var revisions = new HashSet<Guid>();
        return receipt.PreparedPublications.All(p => p is { PreparedConsent: { } consent } && consent != Guid.Empty &&
                (p.Completion == GogOriginalCompletion.PreparedInstallation && p.QueueCompleted ||
                 p.Completion == GogOriginalCompletion.ReviewedRemoval && !p.QueueCompleted &&
                 p.Operation == consent && !p.Originals.IsDefaultOrEmpty && p.Originals.Length == 1) && Valid(p)) &&
            receipt.OriginalPublications().All(p => operations.Add(p.Operation) && p.Originals.All(l => revisions.Add(l.Revision)));

        bool Valid(GogOriginalPublication publication) =>
            publication.Operation != Guid.Empty && Enum.IsDefined(publication.Completion) &&
            (publication.Completion switch
            {
                GogOriginalCompletion.PreparedInstallation or GogOriginalCompletion.ReviewedRemoval => true,
                GogOriginalCompletion.ArchiveOrder => receipt.CleanupConsent != null,
                GogOriginalCompletion.ReappliedDlc => receipt.Assignment.BaseProductId != null &&
                    !publication.QueueCompleted && receipt.InstallCleanup?.Operation == publication.Operation,
                GogOriginalCompletion.QueuedDownload => receipt.CleanupConsent != null &&
                    (receipt.InstallCleanup == null || receipt.InstallCleanup.Operation == publication.Operation),
                _ => receipt.InstallCleanup?.Operation == publication.Operation
            }) &&
            (!publication.Originals.IsDefaultOrEmpty || publication is { CleanupAuthorityRetired: true, Originals.IsEmpty: true } &&
                publication.Completion != GogOriginalCompletion.ReviewedRemoval &&
                (publication.QueueCompleted || receipt.InstallCleanup is { IsOpen: false })) &&
            publication.Originals.All(link => link?.Installer != null && link.Revision != Guid.Empty && link.FileCount > 0 &&
                IsRelativeDirectory(link.Installer.Directory) && IsReceiptPart(link.Installer.FileName) &&
                ContainsDirectory(receipt.Assignment.RelativePath, link.Installer.Directory) &&
                (link.Generation == null || IsHex(link.Generation, 64) && link.Generation != receipt.GenerationId) &&
                (link.Reviewed == null || publication.Completion == GogOriginalCompletion.ReviewedRemoval &&
                    link.Generation == null && link.Revision == publication.Operation &&
                    IsHex(link.Reviewed.Fingerprint, 64) && link.Reviewed.ManifestStamp.Identity.IsRegularFile &&
                    link.Reviewed.DecisionRevision != Guid.Empty && !link.Reviewed.Parts.IsDefault &&
                    link.Reviewed.Parts.Length == link.FileCount &&
                    link.Reviewed.Parts.All(part => part != null && IsReceiptPart(part.Name) && part.Stamp.Size > 0 &&
                        part.Stamp.Identity.IsRegularFile && IsHex(part.Sha256, 64)) &&
                    link.Reviewed.Parts.DistinctBy(part => part.Name, StringComparer.OrdinalIgnoreCase).Count() == link.FileCount &&
                    link.Reviewed.Parts.Any(part => part.Name == link.Installer.FileName)) &&
                (link.Progress == null || link.Generation == null && link.Progress.OriginalRevision == link.Revision &&
                    link.Progress.Replacement == receipt.GenerationId && link.Progress.Consent == (publication.PreparedConsent ?? receipt.CleanupConsent) &&
                    link.Progress.JobId == publication.Operation && !link.Progress.OriginalApproved && !link.Progress.Steps.IsDefault &&
                    ValidCleanupWorkspace(link.Progress, link.FileCount, i => link.Reviewed?.Parts[i].Name) &&
                    Enum.IsDefined(link.Progress.Block) && link.Progress.Steps.All(s => s != null &&
                        s.Index >= 0 && s.Index < link.FileCount && IsReceiptPart(s.OriginalFile) && s.ReviewedStamp == null &&
                        (link.Reviewed == null || s.OriginalFile == link.Reviewed.Parts[s.Index].Name) &&
                        Enum.IsDefined(s.State) && Enum.IsDefined(s.Failure) &&
                        (s.Failure == GogArchiveCleanupFailure.None || s.State == GogArchiveCleanupStepState.Failed)) &&
                    link.Progress.Steps.Count(s => s.State == GogArchiveCleanupStepState.Pending) <= 1 &&
                    link.Progress.Steps.DistinctBy(s => s.OriginalFile).Count() == link.Progress.Steps.Length &&
                    link.Progress.Steps.DistinctBy(s => s.Index).Count() == link.Progress.Steps.Length)) &&
            publication.Originals.DistinctBy(l => l.Revision).Count() == publication.Originals.Length &&
            publication.Originals.DistinctBy(l => l.Installer).Count() == publication.Originals.Length;
    }

    private static bool IsReceiptPart(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name != "." && !name.Contains('/') && IsRelativeDirectory(name);
    private static bool IsReceiptName(string name) =>
        name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    private static bool IsHex(string? value, int size) => value?.Length == size && value.All(Uri.IsHexDigit);
    internal static bool ContainsDirectory(string root, string source) =>
        root == "." || root == source || source.StartsWith(root + "/", StringComparison.Ordinal);
    private static string FromDirectory(string directory, string name) => directory == "." ? name : directory + "/" + name;
    private sealed class AdoptionChangedException(GogArchiveAdoptionStatus status) : IOException
    {
        internal GogArchiveAdoptionStatus Status { get; } = status;
    }
}
