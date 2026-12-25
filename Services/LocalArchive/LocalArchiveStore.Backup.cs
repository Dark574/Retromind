using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.LocalArchive.LocalArchiveManifest;

namespace Retromind.Services.LocalArchive;

internal sealed partial class LocalArchiveStore
{
    internal const long BackupSectionLimit = MaxBytes + 1024 * 1024;

    internal Task<ProviderArchiveCapture> CaptureBackupAsync(DateTimeOffset time, CancellationToken ct) => Task.Run(() =>
    {
        try
        {
            using var volume = OpenVolume(allowMissing: true);
            using var metadata = volume == null ? null : OpenMetadata(volume, write: false, allowRemoval: true);
            if (metadata == null)
                return new ProviderArchiveCapture(MetadataArchiveBackupStatus.NotConfigured);
            if (volume!.Expected == null)
                return new ProviderArchiveCapture(MetadataArchiveBackupStatus.Unconfirmed);
            if (metadata.Manifest.Removal != null || metadata.Directory.ReadEntry(TransferJournalName, out _) != null)
                return new ProviderArchiveCapture(MetadataArchiveBackupStatus.Partial);
            var manifest = metadata.Manifest with { Removal = null, CompletedRemoval = null };
            ct.ThrowIfCancellationRequested();
            metadata.Verify();
            var snapshot = new ProviderArchiveSnapshot<LocalArchiveManifest>(1, manifest.Archive, time,
                ArchiveBackupMedium.Capture(volume.Root), manifest);
            var bytes = ProviderArchiveBackup.Serialize(snapshot, Json, BackupSectionLimit, MaxBytes);
            return new ProviderArchiveCapture(BackupInfo(snapshot), bytes);
        }
        catch (LocalArchiveException ex) { return new ProviderArchiveCapture(BackupFailure(ex)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        { return new ProviderArchiveCapture(MetadataArchiveBackupStatus.Failed); }
    }, ct);

    internal static ProviderArchiveSnapshot<LocalArchiveManifest> ValidateBackup(byte[] payload)
    {
        var snapshot = ProviderArchiveBackup.Deserialize<LocalArchiveManifest>(payload, Json, MaxBytes);
        var manifest = snapshot.Manifest;
        if (manifest.Archive != snapshot.Archive || manifest.Removal != null || manifest.CompletedRemoval != null ||
            snapshot.MissingReceipts != null)
            throw new InvalidDataException("Invalid local metadata backup manifest.");
        _ = manifest.Index();
        return snapshot;
    }

    internal static MetadataArchiveBackupInfo BackupInfo(ProviderArchiveSnapshot<LocalArchiveManifest> snapshot) =>
        new(MetadataArchiveBackupStatus.Complete, snapshot.Archive.ToString("N"), snapshot.CapturedUtc,
            snapshot.Manifest.Products.Length, snapshot.Manifest.Products.Sum(product => product.Packages.Length));

    private static MetadataArchiveBackupStatus BackupFailure(LocalArchiveException ex) => ex.Failure switch
    {
        LocalArchiveFailure.Unavailable => MetadataArchiveBackupStatus.VolumeMissing,
        LocalArchiveFailure.DifferentArchive or LocalArchiveFailure.ProviderOverlap => MetadataArchiveBackupStatus.VolumeDifferent,
        LocalArchiveFailure.Busy => MetadataArchiveBackupStatus.Partial,
        _ => MetadataArchiveBackupStatus.Failed
    };

    internal Task<ProviderArchiveReview> PreviewBackupAsync(ProviderArchiveSnapshot<LocalArchiveManifest> snapshot, CancellationToken ct) => Task.Run(() =>
    {
        try
        {
            using var volume = OpenVolume(allowMissing: true);
            if (volume == null) return new ProviderArchiveReview(MetadataArchiveBackupStatus.VolumeMissing, null, []);
            try
            {
                using var metadata = OpenMetadata(volume, write: false, allowRemoval: true);
                return metadata == null ? new ProviderArchiveReview(MetadataArchiveBackupStatus.VolumeMissing, null, []) :
                    ReviewBackup(volume, metadata, snapshot, ct);
            }
            catch (LocalArchiveException ex) when (ex.Failure == LocalArchiveFailure.Damaged)
            {
                using var directory = OpenEmergencyDirectory(volume);
                using var lease = TakeEmergencyLease(directory, exclusive: false, out var marker);
                return ReviewEmergency(volume, directory, lease, marker, snapshot, ct);
            }
        }
        catch (LocalArchiveException ex) { return new ProviderArchiveReview(BackupFailure(ex), null, []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        { return new ProviderArchiveReview(MetadataArchiveBackupStatus.Failed, null, []); }
    }, ct);

    private static DirectoryHandle OpenEmergencyDirectory(Volume volume) => volume.Root.OpenChildDirectory(MetadataDirectory,
        volume.Root.ReadEntry(MetadataDirectory, out _) ?? throw new LocalArchiveException(LocalArchiveFailure.Unavailable));

    private static FileStream TakeEmergencyLease(DirectoryHandle directory, bool exclusive, out FileStamp marker)
    {
        marker = directory.ObserveFile(MarkerName) ?? throw new LocalArchiveException(LocalArchiveFailure.Damaged);
        var lease = directory.OpenRegularFile(MarkerName, FileMode.Open, FileAccess.Read, marker.Identity, out _);
        if ((exclusive ? DirectoryHandle.TryTakeExclusiveLease(lease) : DirectoryHandle.TryTakeSharedLease(lease)) &&
            directory.ObserveOpenedFile(lease) == marker && directory.ObserveFile(MarkerName) == marker) return lease;
        lease.Dispose();
        throw new LocalArchiveException(LocalArchiveFailure.Busy);
    }

    private static ProviderArchiveReview ReviewEmergency(Volume volume, DirectoryHandle directory, FileStream lease, FileStamp marker,
        ProviderArchiveSnapshot<LocalArchiveManifest> snapshot, CancellationToken ct)
    {
        if (volume.Expected != snapshot.Archive || ReadIdentity(lease, marker) != snapshot.Archive || !snapshot.Medium.Matches(volume.Root))
            return new(MetadataArchiveBackupStatus.VolumeDifferent, null, []);
        var stamp = directory.ObserveFile(ManifestName);
        if (directory.ReadEntry(ArchiveManifestJournal.Name, out _) != null || directory.ReadEntry(TransferJournalName, out _) != null)
            return new(MetadataArchiveBackupStatus.Partial, stamp, []);
        if (!ProviderArchiveBackup.IsRepairableManifest(directory, ManifestName, stamp, MaxBytes, "version", SupportsVersion))
            return new(MetadataArchiveBackupStatus.Failed, stamp, []);
        if (stamp is { } existing)
        {
            try
            {
                var valid = ReadManifest(directory, existing);
                _ = valid.Index();
                // A valid but differently bound or concurrently repaired manifest is protected.
                return new(MetadataArchiveBackupStatus.Failed, stamp, []);
            }
            catch (LocalArchiveException ex) when (ex.Failure == LocalArchiveFailure.Damaged) { }
        }
        var known = snapshot.Manifest.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        known.UnionWith([MetadataDirectory + "/" + ManifestName, MetadataDirectory + "/" + MarkerName]);
        if (!ProviderArchiveBackup.ContainsOnlyKnownFiles(volume.Root, known, MaxFiles * 2 + MaxPackages + 100, ct))
            return new(MetadataArchiveBackupStatus.Failed, stamp, []);
        var files = snapshot.Manifest.Index();
        var entries = snapshot.Manifest.Products.SelectMany(product => product.Packages)
            .Select(package => new ProviderRestoreEntry(package.Id, package.Entry, EmergencyState(package, files))).ToArray();
        MarkAssignmentConflicts(snapshot.Manifest, null, entries);
        volume.Verify();
        if (directory.ObserveFile(ManifestName) != stamp || directory.ObserveFile(MarkerName) != marker)
            throw new LocalArchiveException(LocalArchiveFailure.ChangedFile);
        return new(MetadataArchiveBackupStatus.Complete, stamp, entries, marker,
            RebuildManifest: !entries.Any(entry => entry.State == ProviderRestoreState.AssignmentConflict) ||
                entries.Any(entry => entry.State == ProviderRestoreState.Recoverable));

        ProviderRestoreState EmergencyState(LocalArchivePackage package, LocalArchiveIndex files)
        {
            foreach (var path in package.Companions.Prepend(package.Entry))
            {
                ct.ThrowIfCancellationRequested();
                var state = ReviewFile(volume, files.Files[path], null);
                if (state != ProviderRestoreState.Identical) return state;
            }
            return ProviderRestoreState.Recoverable;
        }
    }

    private static ProviderArchiveReview ReviewBackup(Volume volume, Metadata metadata,
        ProviderArchiveSnapshot<LocalArchiveManifest> snapshot, CancellationToken ct)
    {
        if (volume.Expected != snapshot.Archive || metadata.Manifest.Archive != snapshot.Archive || !snapshot.Medium.Matches(volume.Root))
            return new(MetadataArchiveBackupStatus.VolumeDifferent, null, []);
        if (metadata.Manifest.Removal != null || metadata.JournalStamp != null || metadata.Directory.ReadEntry(TransferJournalName, out _) != null)
            return new(MetadataArchiveBackupStatus.Partial, metadata.Stamp, []);
        var catalog = metadata.Index;
        var backedUp = snapshot.Manifest.Index();
        var current = metadata.Manifest.Products.SelectMany(product => product.Packages.Select(package => (product, package)))
            .ToDictionary(pair => pair.package.Id);
        var states = new Dictionary<string, ProviderRestoreState>(StringComparer.Ordinal);
        var entries = new List<ProviderRestoreEntry>();
        foreach (var product in snapshot.Manifest.Products)
        foreach (var package in product.Packages)
        {
            ct.ThrowIfCancellationRequested();
            var state = ProviderRestoreState.Recoverable;
            if (current.TryGetValue(package.Id, out var existing))
            {
                state = existing.product.Id == product.Id && existing.product.Title == product.Title &&
                    existing.package == package with { Companions = existing.package.Companions } &&
                    existing.package.Companions.SequenceEqual(package.Companions) ? ProviderRestoreState.Identical : ProviderRestoreState.Protected;
            }
            else if (catalog.Entries.ContainsKey(package.Entry)) state = ProviderRestoreState.Conflict;
            if (state is ProviderRestoreState.Recoverable or ProviderRestoreState.Identical)
            {
                foreach (var path in package.Companions.Prepend(package.Entry))
                {
                    if (!states.TryGetValue(path, out var fileState))
                    {
                        fileState = ReviewFile(volume, backedUp.Files[path], catalog.Files.GetValueOrDefault(path));
                        states.Add(path, fileState);
                    }
                    if (fileState != ProviderRestoreState.Identical) { state = fileState; break; }
                }
            }
            entries.Add(new(package.Id, package.Entry, state));
        }
        var reviewed = entries.ToArray();
        MarkAssignmentConflicts(snapshot.Manifest, catalog, reviewed);
        metadata.Verify();
        return new(MetadataArchiveBackupStatus.Complete, metadata.Stamp, reviewed, metadata.Directory.ObserveFile(MarkerName));
    }

    private static void MarkAssignmentConflicts(LocalArchiveManifest backup, LocalArchiveIndex? current, ProviderRestoreEntry[] entries)
    {
        var recoverable = entries.Select((entry, index) => (entry, index)).Where(pair => pair.entry.State == ProviderRestoreState.Recoverable)
            .ToDictionary(pair => pair.entry.Id, pair => pair.index);
        foreach (var group in backup.Products)
        {
            var live = current?.Products.GetValueOrDefault(group.Id);
            var candidates = group.Packages.Where(package => package.Type == LocalArchivePackageType.MainGame &&
                package.GameLink is { Key.Kind: LocalArchiveGameKind.Library } && recoverable.ContainsKey(package.Id)).ToArray();
            if (live != null)
                foreach (var candidate in candidates.Where(package => !LocalArchiveMainChoice.CanLinkMain(live, package.GameLink!.Key)))
                    Mark(candidate);
            var compatible = candidates.Where(candidate => entries[recoverable[candidate.Id]].State == ProviderRestoreState.Recoverable).ToArray();
            if (compatible.Select(package => package.GameLink!.Key).Distinct().Take(2).Count() > 1)
                foreach (var candidate in compatible) Mark(candidate);
        }

        void Mark(LocalArchivePackage package)
        {
            var index = recoverable[package.Id];
            entries[index] = entries[index] with { State = ProviderRestoreState.AssignmentConflict };
        }
    }

    private static ProviderRestoreState ReviewFile(Volume volume, LocalArchiveFile saved, LocalArchiveFile? current)
    {
        if (current != null && (current.Sha256 != saved.Sha256 || current.Bytes != saved.Bytes))
            return ProviderRestoreState.Conflict;
        try
        {
            var observed = Observe(volume, saved.Path);
            var proof = current ?? saved;
            if (observed.Stamp.Size != saved.Bytes || observed.Stamp.Identity.MountId != volume.Root.Identity.MountId ||
                proof.RecordedStamp is { } stamp && (!new ArchiveFileEvidence(stamp, true).Matches(observed.Stamp, Retromind.Services.ArchiveRemoval.ArchiveBinding.Remounted) ||
                proof.ParentIdentity is { } parent && !ArchiveFileEvidence.SameEntry(parent, observed.Parent!.Value, Retromind.Services.ArchiveRemoval.ArchiveBinding.Remounted)))
                return ProviderRestoreState.Conflict;
            return ProviderRestoreState.Identical;
        }
        catch (LocalArchiveException ex) when (ex.Failure == LocalArchiveFailure.MissingFile) { return ProviderRestoreState.MissingFile; }
        catch (LocalArchiveException) { return ProviderRestoreState.Conflict; }
    }

    internal async Task<int> RestoreBackupAsync(ProviderArchiveSnapshot<LocalArchiveManifest> snapshot,
        ProviderArchiveReview reviewed, CancellationToken ct, Action<MetadataBackupCheckpoint, string>? checkpoint = null)
    {
        using var volume = OpenVolume(allowMissing: false)!;
        if (reviewed.RebuildManifest)
        {
            using var directory = OpenEmergencyDirectory(volume);
            using var lease = TakeEmergencyLease(directory, exclusive: true, out var marker);
            var now = ReviewEmergency(volume, directory, lease, marker, snapshot, ct);
            RequireSameReview(reviewed, now);
            var empty = new LocalArchiveManifest(CurrentVersion, snapshot.Archive, [], []);
            var (updated, verified, count) = await MergeBackupAsync(volume, empty, empty.Index(), snapshot, now, ct).ConfigureAwait(false);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(updated, Json);
            if (bytes.Length > MaxBytes) throw new LocalArchiveException(LocalArchiveFailure.ArchiveTooLarge);
            ProviderArchiveBackup.PublishManifest(directory, ManifestName, now.ManifestStamp, bytes, () =>
            {
                VerifyFiles(volume, verified, ct);
                if (volume.Root.ReadEntry(MetadataDirectory, out _) != directory.Identity || directory.ObserveFile(MarkerName) != marker ||
                    directory.ReadEntry(ArchiveManifestJournal.Name, out _) != null || directory.ReadEntry(TransferJournalName, out _) != null)
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile);
                checkpoint?.Invoke(MetadataBackupCheckpoint.BeforeArchiveManifestPublish, ManifestName);
            }, quarantine: true);
            checkpoint?.Invoke(MetadataBackupCheckpoint.AfterArchiveManifestPublish, ManifestName);
            return count;
        }
        // Exclusive read of the existing manifest, without initialization or changing its binding.
        using var metadata = OpenMetadata(volume, write: false, exclusive: true, allowRemoval: true)
            ?? throw new LocalArchiveException(LocalArchiveFailure.Unavailable);
        var current = ReviewBackup(volume, metadata, snapshot, ct);
        RequireSameReview(reviewed, current);
        if (!current.CanApply) return 0;
        var merged = await MergeBackupAsync(volume, metadata.Manifest, metadata.Index, snapshot, current, ct).ConfigureAwait(false);
        metadata.Save(merged.Manifest, () => { VerifyFiles(volume, merged.Verified, ct); _beforeManifestPublish?.Invoke();
            checkpoint?.Invoke(MetadataBackupCheckpoint.BeforeArchiveManifestPublish, ManifestName); }, merged.Manifest.Index());
        checkpoint?.Invoke(MetadataBackupCheckpoint.AfterArchiveManifestPublish, ManifestName);
        return merged.Count;
    }

    private static void RequireSameReview(ProviderArchiveReview reviewed, ProviderArchiveReview now)
    {
        if (!ProviderArchiveBackup.IsSameReview(reviewed, now)) throw new InvalidOperationException("The archive restore preview is stale.");
    }

    private static async Task<(LocalArchiveManifest Manifest, LocalArchiveSelectionFile[] Verified, int Count)> MergeBackupAsync(
        Volume volume, LocalArchiveManifest current, LocalArchiveIndex catalog, ProviderArchiveSnapshot<LocalArchiveManifest> snapshot,
        ProviderArchiveReview now, CancellationToken ct)
    {
        var products = current.Products.ToDictionary(product => product.Id);
        var files = new Dictionary<string, LocalArchiveFile>(catalog.Files, StringComparer.Ordinal);
        var backedUp = snapshot.Manifest.Index();
        var chosen = now.Entries.Where(entry => entry.State == ProviderRestoreState.Recoverable).Select(entry => entry.Id).ToHashSet();
        var verified = new Dictionary<string, LocalArchiveSelectionFile>(StringComparer.Ordinal);
        var buffer = new byte[128 * 1024];
        foreach (var product in snapshot.Manifest.Products)
        {
            var additions = product.Packages.Where(package => chosen.Contains(package.Id)).ToArray();
            if (additions.Length == 0) continue;
            foreach (var package in additions)
            foreach (var path in package.Companions.Prepend(package.Entry))
            {
                ct.ThrowIfCancellationRequested();
                if (verified.ContainsKey(path)) continue;
                var saved = backedUp.Files[path];
                var proof = files.GetValueOrDefault(path) ?? saved;
                var actual = Observe(volume, path);
                if (actual.Stamp.Identity.MountId != volume.Root.Identity.MountId || actual.Stamp.Size != saved.Bytes)
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, path);
                if (proof.RecordedStamp is { } expected && !new ArchiveFileEvidence(expected, true).Matches(actual.Stamp, Retromind.Services.ArchiveRemoval.ArchiveBinding.Remounted) ||
                    proof.ParentIdentity is { } parent && !ArchiveFileEvidence.SameEntry(parent, actual.Parent!.Value, Retromind.Services.ArchiveRemoval.ArchiveBinding.Remounted))
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, path);
                if (!files.ContainsKey(path) || proof.RecordedStamp == null || proof.ParentIdentity == null)
                {
                    if (await HashAsync(volume, actual, buffer, 0, actual.Stamp.Size, null, ct).ConfigureAwait(false) != saved.Sha256)
                        throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, path);
                }
                verified.Add(path, actual);
                if (!files.ContainsKey(path))
                    files.Add(path, saved with { RecordedStamp = actual.Stamp, ParentIdentity = actual.Parent,
                        Observation = null, CheckedAt = null, Damaged = false });
            }
            products[product.Id] = products.TryGetValue(product.Id, out var existing)
                ? existing with { Packages = existing.Packages.Concat(additions).ToArray() }
                : product with { Packages = additions };
        }
        var updated = current with { Version = CurrentVersion, Products = products.Values.ToArray(), Files = files.Values.ToArray() };
        _ = updated.Index();
        return (updated, [.. verified.Values], chosen.Count);
    }
}
