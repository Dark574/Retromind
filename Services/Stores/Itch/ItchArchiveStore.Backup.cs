using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchArchiveStore
{
    // The independent section has a small envelope in addition to the provider's 64 MiB manifest.
    internal const long BackupSectionLimit = MaxManifestBytes + 2 * 1024 * 1024;

    internal Task<ProviderArchiveCapture> CaptureBackupAsync(DownloadSettings settings, DateTimeOffset time, CancellationToken ct) => Task.Run(() =>
    {
        if (settings.ItchArchiveIdentity == null)
            return new ProviderArchiveCapture(settings.EffectiveItchArchiveDirectory == null
                ? MetadataArchiveBackupStatus.NotConfigured : MetadataArchiveBackupStatus.Unconfirmed);
        var targetResolved = false;
        try
        {
            var (root, target) = ReadTarget(settings);
            targetResolved = true;
            using var reader = ReaderLease(root, false);
            using var handle = new DirectoryHandle(root.Path, root.Entry);
            var marker = handle.ObserveFile(MarkerName);
            var manifest = ReadManifest(root, target.Id, out var stamp, out var journal, initialize: false, allowRemoval: true);
            if (manifest.Removal != null || !ArchiveTransferGuard.Allows(handle))
                return new ProviderArchiveCapture(MetadataArchiveBackupStatus.Partial);
            var missing = new List<Guid>();
            foreach (var receipt in manifest.Packages)
            {
                ct.ThrowIfCancellationRequested();
                if (!receipt.InPlace && !HasBackupReceipt(root, receipt)) missing.Add(receipt.Generation);
            }
            VerifyRoot(root, target, settings);
            if (handle.ObserveFile(ManifestName) != stamp || handle.ObserveFile(MarkerName) != marker ||
                handle.ObserveFile(ArchiveManifestJournal.Name) != journal || !ArchiveTransferGuard.Allows(handle))
                return new ProviderArchiveCapture(MetadataArchiveBackupStatus.Partial);
            // All canonical receipt data is already in the manifest. Record which separate receipts
            // could not be verified, and exclude all executable removal state.
            var snapshot = new ProviderArchiveSnapshot<ItchArchiveManifest>(1, target.Id, time,
                ArchiveBackupMedium.Capture(handle), manifest with { Cleanup = null, Removal = null, CompletedRemoval = null }, missing.ToArray());
            var payload = ProviderArchiveBackup.Serialize(snapshot, null, BackupSectionLimit, MaxManifestBytes);
            return new ProviderArchiveCapture(BackupInfo(snapshot), payload);
        }
        catch (ItchException ex) { return new ProviderArchiveCapture(BackupFailure(ex, targetResolved)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        { return new ProviderArchiveCapture(MetadataArchiveBackupStatus.Failed); }
    }, ct);

    internal static ProviderArchiveSnapshot<ItchArchiveManifest> ValidateBackup(byte[] payload, bool listObsoleteLayout = false)
    {
        var snapshot = ProviderArchiveBackup.Deserialize<ItchArchiveManifest>(payload, null, MaxManifestBytes);
        var manifest = snapshot.Manifest;
        if (listObsoleteLayout && manifest.Archive == snapshot.Archive && manifest.Packages is { Length: <= MaxPackages } &&
            manifest.Packages.All(receipt => receipt != null && ItchArchiveMetadata.IsAdoptablePath(receipt.PackagePath)) &&
            manifest.Packages.Any(receipt => !receipt.InPlace &&
                (!receipt.ReadablePath || receipt.PackagePath.Count(character => character == '/') == 4)))
            throw new ObsoleteBackupLayout();
        ValidateManifest(manifest, snapshot.Archive);
        if (manifest.Cleanup != null || manifest.CompletedRemoval != null || manifest.Removal != null)
            throw new InvalidDataException("Invalid itch.io metadata backup manifest.");
        var receipts = manifest.Packages.Where(receipt => !receipt.InPlace).Select(receipt => receipt.Generation).ToHashSet();
        if (snapshot.MissingReceipts == null || snapshot.MissingReceipts.Any(id => !receipts.Remove(id)))
            throw new InvalidDataException("Invalid itch.io metadata backup receipt index.");
        return snapshot;
    }

    internal sealed class ObsoleteBackupLayout : Exception;

    internal static MetadataArchiveBackupInfo BackupInfo(ProviderArchiveSnapshot<ItchArchiveManifest> snapshot) =>
        new(snapshot.MissingReceipts!.Length == 0 ? MetadataArchiveBackupStatus.Complete : MetadataArchiveBackupStatus.Partial,
            snapshot.Archive.ToString("N"), snapshot.CapturedUtc, snapshot.Manifest.Packages.Select(receipt => receipt.ProductKey).Distinct().Count(),
            snapshot.Manifest.Packages.Length, Skipped: snapshot.MissingReceipts.Length);

    private static MetadataArchiveBackupStatus BackupFailure(ItchException ex, bool targetResolved) => ex.Failure switch
    {
        ItchFailure.ArchiveMissing => MetadataArchiveBackupStatus.VolumeMissing,
        ItchFailure.ArchiveBusy => MetadataArchiveBackupStatus.Partial,
        ItchFailure.ArchiveChanged when !targetResolved => MetadataArchiveBackupStatus.VolumeDifferent,
        _ => MetadataArchiveBackupStatus.Failed
    };

    private static bool HasBackupReceipt(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveReceipt receipt)
    {
        try
        {
            var path = Path.GetDirectoryName(Path.Combine(root.Path, receipt.PackagePath))!;
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, path);
            var parent = StoreDirectoryDeletionHelper.CaptureDirectory(path);
            using var handle = new DirectoryHandle(parent.Path, parent.Entry);
            var stamp = handle.ObserveFile(ReceiptName);
            return stamp != null && Read<ItchArchiveReceipt>(parent, ReceiptName, 1024 * 1024) == receipt &&
                handle.ObserveFile(ReceiptName) == stamp;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException or ItchException)
        { return false; }
    }

    internal Task<ProviderArchiveReview> PreviewBackupAsync(DownloadSettings settings,
        ProviderArchiveSnapshot<ItchArchiveManifest> snapshot, CancellationToken ct) => Task.Run(() =>
    {
        var targetResolved = false;
        try
        {
            var (root, target) = ReadTarget(settings);
            targetResolved = true;
            using var reader = ReaderLease(root, false);
            using var handle = new DirectoryHandle(root.Path, root.Entry);
            return ReviewBackup(root, target, handle, snapshot, ct);
        }
        catch (ItchException ex) { return new ProviderArchiveReview(BackupFailure(ex, targetResolved), null, []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        { return new ProviderArchiveReview(MetadataArchiveBackupStatus.Failed, null, []); }
    }, ct);

    private ProviderArchiveReview ReviewBackup(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveTarget target,
        DirectoryHandle handle, ProviderArchiveSnapshot<ItchArchiveManifest> snapshot, CancellationToken ct)
    {
        if (target.Id != snapshot.Archive || !snapshot.Medium.Matches(handle))
            return new(MetadataArchiveBackupStatus.VolumeDifferent, null, []);
        var stamp = handle.ObserveFile(ManifestName);
        if (handle.ReadEntry(ArchiveManifestJournal.Name, out _) != null || !ArchiveTransferGuard.Allows(handle))
            return new(MetadataArchiveBackupStatus.Partial, stamp, []);
        ItchArchiveManifest manifest;
        var rebuild = false;
        try { manifest = ReadManifest(root, target.Id, initialize: false); }
        catch (Exception ex) when (ex is ItchException or JsonException or IOException)
        {
            if (!ProviderArchiveBackup.IsRepairableManifest(handle, ManifestName, stamp, MaxManifestBytes, "Version",
                    version => version is 1 or 2 or PreviousManifestVersion or AssociationManifestVersion or ManifestVersion)) throw;
            var known = snapshot.Manifest.Packages.Select(receipt => receipt.PackagePath).ToHashSet(StringComparer.Ordinal);
            foreach (var receipt in snapshot.Manifest.Packages.Where(receipt => !receipt.InPlace))
            {
                known.Add(Path.GetDirectoryName(receipt.PackagePath) + "/" + ReceiptName);
                known.Add(Path.GetDirectoryName(receipt.PackagePath) + "/.receipt-restore.tmp");
            }
            known.UnionWith([MarkerName, ManifestName, LockName]);
            if (!ProviderArchiveBackup.ContainsOnlyKnownFiles(handle, known, MaxPackages * 6 + 100, ct))
                return new(MetadataArchiveBackupStatus.Failed, stamp, []);
            manifest = new(ManifestVersion, target.Id, []);
            rebuild = true;
        }
        var entries = ReviewPackages(root, manifest, snapshot.Manifest, ct);
        if (handle.ObserveFile(ManifestName) != stamp || !ArchiveTransferGuard.Allows(handle))
            throw new ItchException(ItchFailure.ArchiveChanged);
        return new(MetadataArchiveBackupStatus.Complete, stamp, entries, handle.ObserveFile(MarkerName), rebuild);
    }

    private static ProviderRestoreEntry[] ReviewPackages(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        ItchArchiveManifest current, ItchArchiveManifest backup, CancellationToken ct)
    {
        var packages = current.Packages.ToDictionary(receipt => receipt.Generation);
        var paths = current.Packages.Select(receipt => receipt.PackagePath).ToHashSet(FileSystemPathIdentity.Comparer);
        var reviewed = new List<ProviderRestoreEntry>(backup.Packages.Length);
        foreach (var receipt in backup.Packages)
        {
            ct.ThrowIfCancellationRequested();
            var existing = packages.GetValueOrDefault(receipt.Generation);
            var state = ProviderRestoreState.Conflict;
            if (existing == receipt || existing == null && !paths.Contains(receipt.PackagePath))
            {
                try
                {
                    var found = Locate(root, receipt, out var stamp);
                    var binding = (existing != null ? current.FileBindings : backup.FileBindings)?.GetValueOrDefault(receipt.Generation);
                    if (binding != null && (!ArchiveFileEvidence.SameEntry(binding.Parent, found.Directory.Entry, ArchiveBinding.Remounted) ||
                        !new ArchiveFileEvidence(binding.Stamp, true).Matches(stamp, ArchiveBinding.Remounted)))
                        throw new ItchException(ItchFailure.LocalSourceChanged);
                    using var parent = new DirectoryHandle(found.Directory.Path, found.Directory.Entry);
                    var missingReceipt = !receipt.InPlace && parent.ReadEntry(ReceiptName, out _) == null;
                    if (!receipt.InPlace && !missingReceipt && !HasBackupReceipt(root, receipt))
                        throw new ItchException(ItchFailure.LocalSourceChanged);
                    var editsMatch = existing == null ||
                        current.Associations?.GetValueOrDefault(receipt.Generation) == backup.Associations?.GetValueOrDefault(receipt.Generation) &&
                        VersionFor(current, receipt) == VersionFor(backup, receipt) &&
                        current.Observations?.GetValueOrDefault(receipt.Generation) == backup.Observations?.GetValueOrDefault(receipt.Generation);
                    state = existing == null || missingReceipt ? ProviderRestoreState.Recoverable :
                        editsMatch ? ProviderRestoreState.Identical : ProviderRestoreState.Protected;
                }
                catch (ItchException ex) when (ex.Failure == ItchFailure.LocalSourceUnavailable) { state = ProviderRestoreState.MissingFile; }
                catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException or JsonException) { }
            }
            reviewed.Add(new(receipt.Generation, receipt.PackagePath, state));
        }
        return reviewed.ToArray();
    }

    internal async Task<int> RestoreBackupAsync(DownloadSettings settings, ProviderArchiveSnapshot<ItchArchiveManifest> snapshot,
        ProviderArchiveReview reviewed, CancellationToken ct, Action<MetadataBackupCheckpoint, string>? checkpoint = null)
    {
        if (settings.ItchCleanupApproval != null)
            throw new InvalidOperationException("Revoke the current itch.io cleanup approval before restoring archive metadata.");
        var (root, target) = ReadTarget(settings);
        using var writer = Lock(root);
        using var readers = ReaderLease(root, true);
        using var handle = new DirectoryHandle(root.Path, root.Entry);
        var now = ReviewBackup(root, target, handle, snapshot, ct);
        if (!ProviderArchiveBackup.IsSameReview(reviewed, now)) throw new InvalidOperationException("The archive restore preview is stale.");
        if (!now.CanApply) return 0;
        var current = now.RebuildManifest ? new ItchArchiveManifest(ManifestVersion, target.Id, []) : ReadManifest(root, target.Id, initialize: false);
        var original = snapshot.Manifest;
        var packages = current.Packages.ToDictionary(receipt => receipt.Generation);
        var bindings = new Dictionary<Guid, ItchArchiveFileBinding>(current.FileBindings ?? []);
        var associations = new Dictionary<Guid, ItchArchiveAssociation>(current.Associations ?? []);
        var versions = new Dictionary<Guid, string?>(current.VersionOverrides ?? []);
        var observations = new Dictionary<Guid, ItchArchiveObservation>(current.Observations ?? []);
        var restored = new List<(ItchArchiveReceipt Receipt, StoreDirectoryDeletionHelper.DirectoryIdentity Parent, FileStamp Stamp)>();
        var backupPackages = original.Packages.ToDictionary(receipt => receipt.Generation);
        foreach (var entry in now.Entries.Where(entry => entry.State == ProviderRestoreState.Recoverable))
        {
            ct.ThrowIfCancellationRequested();
            var receipt = backupPackages[entry.Id];
            var found = Locate(root, receipt, out var stamp);
            var existing = packages.ContainsKey(entry.Id);
            var binding = (existing ? current.FileBindings : original.FileBindings)?.GetValueOrDefault(entry.Id);
            if (binding != null && (!ArchiveFileEvidence.SameEntry(binding.Parent, found.Directory.Entry, ArchiveBinding.Remounted) ||
                !new ArchiveFileEvidence(binding.Stamp, true).Matches(stamp, ArchiveBinding.Remounted)))
                throw new ItchException(ItchFailure.LocalSourceChanged);
            if (binding == null || !existing && (receipt.InPlace || !HasBackupReceipt(root, receipt)))
                stamp = await VerifyPackageAsync(found.Directory, receipt, ct).ConfigureAwait(false);
            if (!existing)
            {
                packages.Add(entry.Id, receipt);
                bindings[entry.Id] = new(stamp, found.Directory.Entry);
                if (original.Associations?.TryGetValue(entry.Id, out var association) == true) associations.Add(entry.Id, association);
                if (original.VersionOverrides?.TryGetValue(entry.Id, out var version) == true) versions.Add(entry.Id, version);
                if (original.Observations?.TryGetValue(entry.Id, out var observation) == true) observations.Add(entry.Id, observation);
            }
            restored.Add((receipt, found.Directory, stamp));
        }
        var updated = current with { Version = ManifestVersion, Packages = packages.Values.ToArray(), FileBindings = bindings,
            Associations = associations, VersionOverrides = versions, Observations = observations, Cleanup = null };
        ValidateManifest(updated, target.Id);
        var bytes = SerializeManifest(updated);
        foreach (var (receipt, parent, stamp) in restored)
        {
            ct.ThrowIfCancellationRequested();
            VerifyRoot(root, target, settings);
            using var directory = new DirectoryHandle(parent.Path, parent.Entry);
            if (directory.ObserveFile(Path.GetFileName(receipt.PackagePath)) != stamp)
                throw new ItchException(ItchFailure.LocalSourceChanged);
            if (!receipt.InPlace && !HasBackupReceipt(root, receipt))
                PublishMissingReceipt(directory, receipt);
        }
        foreach (var (receipt, parent, stamp) in restored)
        {
            using var directory = new DirectoryHandle(parent.Path, parent.Entry);
            if (directory.ObserveFile(Path.GetFileName(receipt.PackagePath)) != stamp || !receipt.InPlace && !HasBackupReceipt(root, receipt))
                throw new ItchException(ItchFailure.LocalSourceChanged);
        }
        VerifyRoot(root, target, settings);
        if (handle.ObserveFile(ManifestName) != now.ManifestStamp || !ArchiveTransferGuard.Allows(handle))
            throw new ItchException(ItchFailure.ArchiveChanged);
        // Receipts are published before registration, as in ordinary publication. A retry can reuse
        // the exact receipt after interruption. Never replace an unrelated existing receipt.
        if (now.RebuildManifest || !current.Packages.SequenceEqual(updated.Packages) || current.Cleanup != null)
        {
            ProviderArchiveBackup.PublishManifest(handle, ManifestName, now.ManifestStamp, bytes,
                () =>
                {
                    VerifyRoot(root, target, settings);
                    if (handle.ObserveFile(MarkerName) != now.MarkerStamp || handle.ReadEntry(ArchiveManifestJournal.Name, out _) != null ||
                        !ArchiveTransferGuard.Allows(handle)) throw new ItchException(ItchFailure.ArchiveChanged);
                    foreach (var (receipt, parent, stamp) in restored)
                    {
                        using var directory = new DirectoryHandle(parent.Path, parent.Entry);
                        if (directory.ObserveFile(Path.GetFileName(receipt.PackagePath)) != stamp)
                            throw new ItchException(ItchFailure.LocalSourceChanged);
                    }
                    checkpoint?.Invoke(MetadataBackupCheckpoint.BeforeArchiveManifestPublish, ManifestName);
                }, quarantine: now.RebuildManifest);
            checkpoint?.Invoke(MetadataBackupCheckpoint.AfterArchiveManifestPublish, ManifestName);
        }
        return restored.Count;
    }

    private static void PublishMissingReceipt(DirectoryHandle directory, ItchArchiveReceipt receipt)
    {
        const string temporary = ".receipt-restore.tmp";
        ProviderArchiveBackup.ClearStagedMetadata(directory, temporary);
        EntryIdentity? identity = null;
        try
        {
            using (var stream = directory.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var created))
            {
                identity = created;
                JsonSerializer.Serialize(stream, receipt);
                stream.Flush(flushToDisk: true);
            }
            directory.PublishNew(temporary, identity.Value, ReceiptName);
            identity = null;
            directory.Flush();
        }
        finally
        {
            if (identity is { } created) directory.RemoveTemporary(temporary, created);
        }
    }
}
