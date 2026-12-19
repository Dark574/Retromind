using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.ArchiveRemoval;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private static byte[] RestoredMetadata(GogArchiveBackupFile file, GogArchiveBackupBinding binding)
    {
        if (binding.Receipt is not { } receipt)
            return file.Bytes;
        var plain = receipt is { Origin: GogArchiveReceiptOrigin.Unspecified, SourceIdentity: null, CleanupConsent: null, Cleanup: null,
            InstallCleanup: null, OriginalPublication: null, PreparedPublications.IsDefaultOrEmpty: true, PreparedByInstallation: null,
            DownloadCompletion: null, RemovalHistory: null, Replaces.IsEmpty: true, ImportCleanupConsent: null };
        if (plain && receipt.SchemaVersion >= GogArchivePackageReceipt.CurrentSchema)
            return file.Bytes;
        var updated = plain ? receipt with { SchemaVersion = GogArchivePackageReceipt.CurrentSchema } :
            WithoutCleanupAuthority(receipt) with { SourceIdentity = null };
        var restored = JsonSerializer.SerializeToUtf8Bytes(updated, JsonOptions);
        if (restored.Length > MaxReceiptBytes || !ValidateReceipt(updated, receipt.ArchiveId, binding.Directory, binding.Name))
            throw new InvalidDataException("The restored GOG package receipt is invalid or exceeds the archive limit.");
        return restored;
    }

    private static GogArchivePackageReceipt WithoutCleanupAuthority(GogArchivePackageReceipt receipt) => receipt with
    {
        SchemaVersion = Math.Max(receipt.SchemaVersion, GogArchivePackageReceipt.CurrentSchema), Origin = GogArchiveReceiptOrigin.Restored,
        Predecessors = default, CleanupConsent = null, ImportedCleanupConsent = null, ImportCleanupConsent = null, Cleanup = null, InstallCleanup = null,
        OriginalPublication = null, PreparedPublications = default, PreparedByInstallation = null,
        DownloadCompletion = null, RemovalHistory = RestoredRemovalHistory(receipt)
    };

    private static GogArchiveRemovalHistory? RestoredRemovalHistory(GogArchivePackageReceipt receipt)
    {
        if (receipt.RemovalHistory is { } history)
            return history;
        var parts = receipt.RemovedPartIndices.Order().ToImmutableArray();
        var uncertain = (receipt.Cleanup?.Steps.Where(step => MayHaveBeenRemoved(step.State))
            .Select(step => step.Index) ?? []).Concat(receipt.Files.Select((file, index) => (file, index))
                .Where(entry => receipt.Cleanup?.Workspace?.Progress.Parts.Any(part =>
                    part.Name == entry.file.RelativePath && part.State != RemovalStep.Removed) == true)
                .Select(entry => entry.index)).Except(parts).Order().ToImmutableArray();
        var originals = receipt.OriginalPublications().SelectMany(publication => publication.Originals)
            .Where(link => link.Generation == null && link.Progress != null)
            .Select(link => new GogArchiveRemovedOriginal(link.Installer, link.FileCount, link.Progress!.Steps
                .Where(step => step.State == GogArchiveCleanupStepState.Removed)
                .Select(step => step.OriginalFile!).ToImmutableArray(), UncertainNames(link.Progress)))
            .Where(original => !original.Files.IsEmpty || !original.UncertainFiles.IsDefaultOrEmpty).ToImmutableArray();
        return parts.IsEmpty && uncertain.IsEmpty && originals.IsEmpty ? null :
            new(parts, parts.IsEmpty && uncertain.IsEmpty ? null : receipt.Cleanup!.Replacement,
                originals, receipt.IsFullyRemoved && IsManagedPublishedGeneration(receipt) && OwnsGenerationDirectory(receipt),
                uncertain.IsEmpty ? default : uncertain);

        static ImmutableArray<string> UncertainNames(GogArchiveCleanupProgress progress)
        {
            var files = progress.Steps.Where(step => MayHaveBeenRemoved(step.State))
                .Select(step => step.OriginalFile!).Concat(progress.Workspace?.Progress.Parts
                    .Where(part => part.State != RemovalStep.Removed).Select(part => part.Name) ?? [])
                .Distinct(StringComparer.Ordinal).ToImmutableArray();
            return files.IsEmpty ? default : files;
        }

        static bool MayHaveBeenRemoved(GogArchiveCleanupStepState state) =>
            state is GogArchiveCleanupStepState.Pending or GogArchiveCleanupStepState.Uncertain;
    }

    private static bool CanRestoreWithoutSource(GogArchiveBackupBinding binding) =>
        binding.Receipt is { } receipt && CanHaveRemovedGenerationDirectory(receipt);

    internal Task<GogArchiveRestorePlan> PreviewBackupRestoreAsync(DownloadSettings selection, GogArchiveBackupData backup,
        CancellationToken ct) => Task.Run(() =>
        {
            try
            {
                using var archive = Open(selection);
                if (archive.Id != backup.Manifest.ArchiveId)
                    return Unavailable(GogArchiveManifestStatus.ArchiveMismatch);
                return ReviewRestore(archive, backup, ct).Plan;
            }
            catch (GogArchiveVolumeException ex)
            {
                return ReviewVolumeMarkerRestore(selection, backup) ?? Unavailable(StatusFor(ex));
            }
            catch (Exception ex) when (IsFileError(ex)) { return Unavailable(StatusFor(ex)); }

            GogArchiveRestorePlan Unavailable(GogArchiveManifestStatus status) =>
                new(backup, status, null, null, null, [], new Dictionary<string, LinuxFileSystemHelper.EntryIdentity?>());
        }, ct);

    internal Task<GogArchiveRestoreResult> RestoreBackupAsync(DownloadSettings selection, GogArchiveRestorePlan plan,
        IReadOnlyCollection<string> selected, CancellationToken ct) =>
        Task.Run(() => RestoreBackup(selection, plan, selected.ToHashSet(StringComparer.Ordinal), ct), ct);

    private static (GogArchiveRestorePlan Plan, GogArchiveManifest? Current,
        Dictionary<string, LinuxFileSystemHelper.EntryIdentity?> Directories) ReviewRestore(Archive archive,
        GogArchiveBackupData backup, CancellationToken ct)
    {
        archive.Verify();
        var manifestStamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
        var current = ReadDocument(archive, GogArchiveManifest.FileName);
        var targetCanRestore = current.Status is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing;
        var assigned = (current.Document?.Assignments ?? []).ToDictionary(assignment => assignment.ProductId, StringComparer.Ordinal);
        var ignored = current.Document is { IgnoredImports.IsDefault: false } manifest ? manifest.IgnoredImports : [];
        var ignoredPaths = ignored.SelectMany(entry => entry.Files.Select(name =>
            new GogArchiveInstallerReference(entry.Directory, name))).ToHashSet();
        var boundPaths = assigned.Values.SelectMany(assignment => assignment.BoundInstallers).ToHashSet();
        var directories = new Dictionary<string, LinuxFileSystemHelper.EntryIdentity?>(StringComparer.Ordinal);
        var rows = new List<GogArchiveRestoreEntry>();
        var assignmentRows = new Dictionary<string, GogArchiveRestoreEntry>(StringComparer.Ordinal);
        foreach (var assignment in backup.Manifest.Assignments)
        {
            ct.ThrowIfCancellationRequested();
            var row = new GogArchiveRestoreEntry(AssignmentKey(assignment.ProductId), assignment.RelativePath, CheckAssignment(assignment), assignment);
            assignmentRows.Add(assignment.ProductId, row);
            rows.Add(row);
        }
        var savedIgnores = backup.Manifest.IgnoredImports;
        if (!savedIgnores.IsDefaultOrEmpty)
            foreach (var entry in savedIgnores)
            {
                ct.ThrowIfCancellationRequested();
                var state = !targetCanRestore ? GogArchiveRestoreState.Protected
                    : ignored.Contains(entry, IgnoredImportComparer.Instance) ? GogArchiveRestoreState.Identical
                    : entry.Files.Any(name => ignoredPaths.Contains(new(entry.Directory, name)) || boundPaths.Contains(new(entry.Directory, name)))
                        ? GogArchiveRestoreState.Conflict : GogArchiveRestoreState.Missing;
                rows.Add(new("ignored-import:" + entry.RelativePath, entry.RelativePath, state, IgnoredImport: entry));
            }
        foreach (var file in backup.Files.Where(file => backup.Bindings.ContainsKey(file.Path)))
        {
            ct.ThrowIfCancellationRequested();
            var binding = backup.Bindings[file.Path];
            GogArchiveRestoreState state;
            LinuxFileSystemHelper.FileStamp? confirm = null;
            try { state = CheckFile(file, binding, out confirm); }
            catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException) { state = GogArchiveRestoreState.Protected; }
            rows.Add(new(file.Path, file.Path, state, ReceiptToConfirm: confirm));
        }
        var emergency = current.Status == GogArchiveManifestStatus.Damaged && manifestStamp is { } damaged
            ? ReviewEmergencyRestore(archive, backup, damaged, directories, ct) : null;
        if (emergency?.State == GogArchiveEmergencyState.Available)
            rows.Insert(0, new(GogArchiveEmergencyReview.EntryKey, GogArchiveManifest.FileName, GogArchiveRestoreState.Missing));
        archive.Verify();
        if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != manifestStamp)
            throw new IOException("The archive manifest changed during restore review.");
        return (new(backup, current.Status, archive.Root, archive.Directory.Identity, manifestStamp, rows, directories, emergency),
            current.Document, directories);

        GogArchiveRestoreState CheckAssignment(GogArchiveAssignment assignment)
        {
            if (!targetCanRestore)
                return GogArchiveRestoreState.Protected;
            if (assigned.TryGetValue(assignment.ProductId, out var existing) && (!SameBinding(existing, assignment) ||
                existing.HasDirectoryScope != assignment.HasDirectoryScope ||
                !existing.BoundInstallers.SequenceEqual(assignment.BoundInstallers)))
                return GogArchiveRestoreState.Conflict;
            try
            {
                if (FindDirectory(assignment.RelativePath) == null)
                    return GogArchiveRestoreState.MissingDirectory;
                if (existing != null)
                    return GogArchiveRestoreState.Identical;
                if (Validate(archive, new(GogArchiveManifest.CurrentSchema, archive.Id,
                    assigned.Values.Append(assignment).ToImmutableArray())) != GogArchiveManifestStatus.Ready)
                    return GogArchiveRestoreState.Conflict;
                return GogArchiveRestoreState.Missing;
            }
            catch (Exception ex) when (IsFileError(ex)) { return GogArchiveRestoreState.Protected; }
        }

        GogArchiveRestoreState CheckFile(GogArchiveBackupFile file, GogArchiveBackupBinding binding,
            out LinuxFileSystemHelper.FileStamp? confirm)
        {
            confirm = null;
            // Inspect the named metadata only. In particular, never open files listed inside a receipt.
            var sourceMissing = FindDirectory(binding.SourceDirectory) == null;
            if (FindDirectory(binding.Directory) is not { } expected ||
                sourceMissing && !CanRestoreWithoutSource(binding))
                return GogArchiveRestoreState.MissingDirectory;
            using var directory = archive.OpenDirectory(binding.Directory);
            if (directory == null || directory.Identity != expected)
                throw new IOException("The archive restore destination changed.");
            if (directory.ObserveFile(binding.Name) is { } existing)
            {
                // Compare exact bytes. A damaged or unrecognized file is still protected as existing content.
                var restored = RestoredMetadata(file, binding);
                if (existing.Size != file.Bytes.Length && existing.Size != restored.Length)
                    return GogArchiveRestoreState.Conflict;
                var current = ReadStableMetadata(directory, binding.Name, Math.Max(file.Bytes.Length, restored.Length), existing);
                var matchesRestored = current.AsSpan().SequenceEqual(restored);
                // A live receipt that carries authority from before the restore can compare equal to the backup,
                // but only the exact, authority-stripped restore representation can be re-confirmed here.
                if (matchesRestored && binding.Receipt != null &&
                    binding.Assignments.All(assignment => assignmentRows[assignment.ProductId].State == GogArchiveRestoreState.Identical))
                    confirm = existing;
                return matchesRestored || current.AsSpan().SequenceEqual(file.Bytes)
                    ? GogArchiveRestoreState.Identical : GogArchiveRestoreState.Conflict;
            }
            return assignmentRows[binding.Assignments[0].ProductId].State switch
            {
                GogArchiveRestoreState.Identical => GogArchiveRestoreState.Missing,
                GogArchiveRestoreState.Missing => GogArchiveRestoreState.NeedsAssignment,
                GogArchiveRestoreState.Conflict => GogArchiveRestoreState.Conflict,
                GogArchiveRestoreState.MissingDirectory => GogArchiveRestoreState.MissingDirectory,
                _ => GogArchiveRestoreState.Protected
            };
        }

        LinuxFileSystemHelper.EntryIdentity? FindDirectory(string path)
        {
            if (!directories.TryGetValue(path, out var identity))
                directories.Add(path, identity = archive.FindDirectory(path));
            return identity;
        }
    }

    private GogArchiveRestoreResult RestoreBackup(DownloadSettings selection, GogArchiveRestorePlan plan,
        HashSet<string> selected, CancellationToken ct)
    {
        var results = new List<GogArchiveRestoredEntry>();
        DownloadReason? storageFailure = null;
        var reviewed = plan.Entries.Where(row => (row.CanSelect || row.ReceiptToConfirm != null) && selected.Contains(row.Key)).ToArray();
        var emergency = selected.Contains(GogArchiveEmergencyReview.EntryKey);
        var volumeMarker = selected.Contains(RestoreVolumeMarkerKey);
        if (reviewed.Length == 0 || reviewed.Length != selected.Count || (emergency || volumeMarker) && selected.Count != 1)
            return new(GogArchiveRestoreStatus.Stale, results);
        if (volumeMarker)
            return RestoreVolumeMarker(selection, plan, ct);
        try
        {
            using var archive = Open(selection);
            if (archive.Id != plan.Backup.Manifest.ArchiveId || archive.Directory.Identity != plan.DirectoryIdentity ||
                !FileSystemPathIdentity.Equals(archive.Root, plan.Root) ||
                archive.Directory.ObserveFile(GogArchiveManifest.FileName) != plan.ManifestStamp)
                return new(GogArchiveRestoreStatus.Stale, results);
            using var lease = archive.TryLease();
            if (lease == null)
                return new(GogArchiveRestoreStatus.Busy, results);
            if (emergency)
                return RestoreDamagedManifest(archive, plan, ct);
            var latest = ReviewRestore(archive, plan.Backup, ct);
            if (latest.Plan.TargetStatus != plan.TargetStatus || latest.Plan.ManifestStamp != plan.ManifestStamp)
                return new(GogArchiveRestoreStatus.Stale, results);
            var now = latest.Plan.Entries.ToDictionary(row => row.Key, StringComparer.Ordinal);
            var missingAssignments = reviewed.Where(row => row.Assignment != null &&
                now[row.Key].State == GogArchiveRestoreState.Missing && DirectoryStillReviewed(row.Path))
                .ToArray();
            var committed = (latest.Current?.Assignments ?? []).ToDictionary(item => item.ProductId, StringComparer.Ordinal);
            var bound = committed.Values.Concat(missingAssignments.Select(row => row.Assignment!))
                .SelectMany(item => item.BoundInstallers).ToHashSet();
            var missingIgnores = reviewed.Where(row => row.IgnoredImport is { } entry &&
                now[row.Key].State == GogArchiveRestoreState.Missing &&
                !entry.Files.Any(name => bound.Contains(new(entry.Directory, name)))).ToArray();
            var manifestStamp = plan.ManifestStamp;
            if (missingAssignments.Length > 0 || missingIgnores.Length > 0)
            {
                foreach (var row in missingAssignments)
                    committed.Add(row.Assignment!.ProductId, row.Assignment);
                var existingIgnores = latest.Current is { IgnoredImports.IsDefault: false } existing ? existing.IgnoredImports : [];
                var ignored = existingIgnores.Concat(missingIgnores.Select(row => row.IgnoredImport!))
                    .OrderBy(item => item.RelativePath, StringComparer.Ordinal).ToImmutableArray();
                var next = new GogArchiveManifest(GogArchiveManifest.CurrentSchema, archive.Id, committed.Values
                    .OrderBy(item => item.ProductId, StringComparer.Ordinal).ToImmutableArray(), ignored.IsEmpty ? default : ignored);
                var savedIgnores = plan.Backup.Manifest.IgnoredImports;
                var matchingAll = latest.Current == null && next.Assignments.Length == plan.Backup.Manifest.Assignments.Length &&
                    ignored.Length == (savedIgnores.IsDefault ? 0 : savedIgnores.Length);
                var bytes = matchingAll ? plan.Backup.Files.First(file => file.Path == GogArchiveManifest.FileName).Bytes :
                    JsonSerializer.SerializeToUtf8Bytes(next, JsonOptions);
                var visible = false;
                try
                {
                    if (bytes.Length > MaxManifestBytes || Validate(archive, next) != GogArchiveManifestStatus.Ready)
                        throw new IOException("The selected archive assignments conflict.");
                    RevokeOriginals(archive, decision => missingAssignments.Any(row => row.Assignment?.ProductId == decision.Key.ProductId) ||
                        missingIgnores.Any(row => row.IgnoredImport?.Directory == decision.Key.Installer.Directory));
                    Write(archive, GogArchiveManifest.FileName, manifestStamp?.Identity, bytes, () => visible = true, () =>
                    {
                        VerifyManifest();
                        foreach (var row in missingAssignments)
                            VerifyDirectory(row.Path);
                        if (Validate(archive, next) != GogArchiveManifestStatus.Ready)
                            throw new IOException("The archive assignments changed before publication.");
                    }, destination: manifestStamp == null ? archive.Directory : null);
                    manifestStamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName) ??
                        throw new IOException("The restored archive manifest is not visible.");
                    var written = ReadDocument(archive, GogArchiveManifest.FileName);
                    if (written.Document == null || !written.Document.Assignments.OrderBy(item => item.ProductId, StringComparer.Ordinal)
                        .SequenceEqual(next.Assignments) ||
                        !SameIgnoredImports(written.Document.IgnoredImports.IsDefault ? [] : written.Document.IgnoredImports
                            .OrderBy(item => item.RelativePath, StringComparer.Ordinal), ignored) ||
                        archive.Directory.ObserveFile(GogArchiveManifest.FileName) != manifestStamp)
                        throw new IOException("The restored archive assignments changed after publication.");
                    results.AddRange(missingAssignments.Concat(missingIgnores)
                        .Select(row => new GogArchiveRestoredEntry(row.Key, GogArchiveRestoreOutcome.Restored)));
                }
                catch (Exception ex) when (IsFileError(ex) || ex is EntryPointNotFoundException)
                {
                    storageFailure = GogArchivePublication.StorageFailure(ex);
                    results.AddRange(missingAssignments.Concat(missingIgnores).Select(row => new GogArchiveRestoredEntry(row.Key,
                        visible ? GogArchiveRestoreOutcome.Uncertain : GogArchiveRestoreOutcome.Failed)));
                    return Finish(GogArchiveRestoreStatus.Failed);
                }
            }

            var files = plan.Backup.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
            foreach (var row in reviewed.Where(row => row.Assignment == null && row.IgnoredImport == null))
            {
                ct.ThrowIfCancellationRequested();
                var binding = plan.Backup.Bindings[row.Key];
                var mayBeMissing = CanRestoreWithoutSource(binding);
                var confirming = row.ReceiptToConfirm is { };
                var current = now[row.Key];
                if ((confirming ? current.ReceiptToConfirm != row.ReceiptToConfirm : !current.CanSelect) ||
                    !DirectoryStillReviewed(binding.Directory) ||
                    !DirectoryStillReviewed(binding.SourceDirectory, mayBeMissing) ||
                    binding.Assignments.Any(assignment =>
                    !committed.TryGetValue(assignment.ProductId, out var entry) || !SameBinding(assignment, entry)))
                {
                    results.Add(new(row.Key, GogArchiveRestoreOutcome.Skipped));
                    continue;
                }
                var visible = false;
                try
                {
                    VerifyManifest();
                    using var directory = archive.OpenDirectory(binding.Directory);
                    if (directory == null || directory.Identity != latest.Directories.GetValueOrDefault(binding.Directory))
                        throw new IOException("The archive restore directory changed.");
                    if (row.ReceiptToConfirm is { } receipt)
                    {
                        // Failure leaves a visible receipt with unconfirmed durability.
                        visible = true;
                        GogArchivePublication.RequirePersistentFileSystem(directory);
                        SynchronizeExistingMetadata(directory, binding.Name, receipt, RestoredMetadata(files[row.Key], binding),
                            VerifyReceiptLocation);
                        results.Add(new(row.Key, GogArchiveRestoreOutcome.Confirmed));
                        continue;
                    }
                    RevokeOriginals(archive, decision => decision.Key.ProductId == binding.Receipt?.Assignment.ProductId);
                    Write(archive, binding.Name, null, RestoredMetadata(files[row.Key], binding), () => visible = true, () =>
                    {
                        VerifyManifest();
                        VerifyDirectory(binding.Directory);
                        if (binding.SourceDirectory != binding.Directory)
                            VerifyDirectory(binding.SourceDirectory, mayBeMissing);
                    }, directory);
                    VerifyManifest(observeCancellation: false);
                    VerifyDirectory(binding.Directory);
                    if (binding.SourceDirectory != binding.Directory)
                        VerifyDirectory(binding.SourceDirectory, mayBeMissing);
                    results.Add(new(row.Key, GogArchiveRestoreOutcome.Restored));
                }
                catch (GogArchiveVolumeException)
                {
                    results.Add(new(row.Key, visible ? GogArchiveRestoreOutcome.Uncertain : GogArchiveRestoreOutcome.Failed));
                    return Finish(GogArchiveRestoreStatus.Failed);
                }
                catch (Exception ex) when (IsFileError(ex) || ex is EntryPointNotFoundException or InvalidDataException)
                {
                    results.Add(new(row.Key, visible ? GogArchiveRestoreOutcome.Uncertain : GogArchiveRestoreOutcome.Failed));
                    storageFailure = GogArchivePublication.StorageFailure(ex);
                    if (storageFailure != null)
                        return Finish(GogArchiveRestoreStatus.Failed);
                }

                void VerifyReceiptLocation()
                {
                    VerifyManifest(observeCancellation: false);
                    VerifyDirectory(binding.Directory);
                    VerifyDirectory(binding.SourceDirectory, mayBeMissing);
                }
            }
            return Finish(results.Any(result => result.Outcome is GogArchiveRestoreOutcome.Failed or GogArchiveRestoreOutcome.Uncertain)
                ? GogArchiveRestoreStatus.Failed : GogArchiveRestoreStatus.Finished);

            bool DirectoryStillReviewed(string path, bool mayBeMissing = false) =>
                plan.Directories.TryGetValue(path, out var reviewedDirectory) &&
                latest.Directories.TryGetValue(path, out var currentDirectory) &&
                (mayBeMissing || reviewedDirectory != null) && currentDirectory == reviewedDirectory;

            void VerifyManifest(bool observeCancellation = true)
            {
                if (observeCancellation)
                    ct.ThrowIfCancellationRequested();
                archive.VerifyLease();
                if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != manifestStamp)
                    throw new IOException("The archive manifest changed during restore.");
            }

            void VerifyDirectory(string path, bool mayBeMissing = false)
            {
                if (!latest.Directories.TryGetValue(path, out var expected) || !mayBeMissing && expected == null ||
                    archive.FindDirectory(path) != expected)
                    throw new IOException("The archive restore directory changed.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Finish(GogArchiveRestoreStatus.Cancelled); }
        catch (Exception ex) when (IsFileError(ex))
        {
            storageFailure = GogArchivePublication.StorageFailure(ex);
            return Finish(GogArchiveRestoreStatus.Failed);
        }

        GogArchiveRestoreResult Finish(GogArchiveRestoreStatus status)
        {
            var processed = results.Select(result => result.Key).ToHashSet(StringComparer.Ordinal);
            results.AddRange(reviewed.Where(row => !processed.Contains(row.Key)).Select(row => new GogArchiveRestoredEntry(row.Key,
                status == GogArchiveRestoreStatus.Cancelled ? GogArchiveRestoreOutcome.Cancelled : GogArchiveRestoreOutcome.Skipped)));
            return new(status, results, StorageFailure: storageFailure);
        }
    }

    private static string AssignmentKey(string productId) => "assignment:" + productId;
}
