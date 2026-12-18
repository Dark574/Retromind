using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal const string RestoreVolumeMarkerKey = "volume-marker";

    private static GogArchiveBackupVolume ReadBackupVolume(LinuxFileSystemHelper.DirectoryHandle directory)
    {
        var binding = new GogArchiveBackupVolume(directory.Identity.Inode, directory.ReadExtFileSystemBinding());
        if (binding.FileSystem != null || directory.ReadUniqueMountId() is not { } mountId)
            return binding;
        try
        {
            if (Guid.TryParse(File.ReadAllText("/proc/sys/kernel/random/boot_id"), out var boot))
                return binding with { BootId = boot.ToString("N"), MountId = mountId };
        }
        catch (Exception ex) when (IsFileError(ex)) { }
        return binding;
    }

    private static StoreDirectoryDeletionHelper.DirectoryIdentity? FindMarkerRestoreTarget(DownloadSettings selection,
        GogArchiveBackupData backup)
    {
        if (backup.Volume == null || !GogArchiveVolume.TryReadConfirmedIdentity(selection, out var archiveId, out var depth) ||
            archiveId != backup.Manifest.ArchiveId)
            return null;
        GameArchiveConfiguration.Validate(selection, AppPaths.DataRoot, DownloadSettings.GogArchiveFolder);
        var root = StoreDirectoryDeletionHelper.CaptureDirectory(GogInstallerArchive.GetArchiveRoot(selection));
        return GogArchiveVolume.MountBoundaryDepth(root) == depth ? root : null;
    }

    private static LinuxFileSystemHelper.FileStamp? ReadMarkerRestoreEvidence(
        StoreDirectoryDeletionHelper.DirectoryIdentity root, LinuxFileSystemHelper.DirectoryHandle directory,
        GogArchiveBackupData backup)
    {
        var recorded = backup.Volume!;
        var current = ReadBackupVolume(directory);
        // The ext filesystem binding survives a remount. Otherwise require the recorded live mount and directory.
        if ((recorded.FileSystem != null ? current.FileSystem != recorded.FileSystem :
                recorded.MountId == null || current != recorded) ||
            directory.ReadEntry(GogArchiveVolume.MarkerName, out _) != null ||
            directory.ObserveFile(GogArchiveManifest.FileName) is not { } stamp)
            return null;
        var bytes = ReadStableMetadata(directory, GogArchiveManifest.FileName, MaxManifestBytes, stamp);
        root.Verify();
        return DecodeManifest(bytes, backup.Manifest.ArchiveId).Document != null ? stamp : null;
    }

    private static GogArchiveRestorePlan? ReviewVolumeMarkerRestore(DownloadSettings selection, GogArchiveBackupData backup)
    {
        try
        {
            if (FindMarkerRestoreTarget(selection, backup) is not { } root)
                return null;
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
            if (ReadMarkerRestoreEvidence(root, directory, backup) is not { } manifest)
                return null;
            var state = MarkerRestoreKeepsInstallers(selection) ? GogArchiveRestoreState.Missing : GogArchiveRestoreState.Protected;
            return new(backup, GogArchiveManifestStatus.Ready, root.Path, root.Entry, manifest,
                [new(RestoreVolumeMarkerKey, GogArchiveVolume.MarkerName, state)],
                new Dictionary<string, LinuxFileSystemHelper.EntryIdentity?>());
        }
        catch (Exception ex) when (IsFileError(ex) || ex is JsonException or InvalidDataException)
        {
            return null;
        }
    }

    internal static bool MarkerRestoreKeepsInstallers(DownloadSettings selection) =>
        selection.GogRetention == GogInstallerRetention.KeepAll && !selection.GogCleanupNewProfileDefault;

    private GogArchiveRestoreResult RestoreVolumeMarker(DownloadSettings selection, GogArchiveRestorePlan plan, CancellationToken ct)
    {
        var published = false;
        try
        {
            if (!MarkerRestoreKeepsInstallers(selection) || FindMarkerRestoreTarget(selection, plan.Backup) is not { } root ||
                root.Entry != plan.DirectoryIdentity || !FileSystemPathIdentity.Equals(root.Path, plan.Root) ||
                plan.ManifestStamp is not { } reviewedManifest)
                return Result(GogArchiveRestoreStatus.Stale, GogArchiveRestoreOutcome.Skipped);
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
            if (ReadMarkerRestoreEvidence(root, directory, plan.Backup) != reviewedManifest)
                return Result(GogArchiveRestoreStatus.Stale, GogArchiveRestoreOutcome.Skipped);

            ct.ThrowIfCancellationRequested();
            using var lease = TryTakeArchiveLease(directory, out var leaseIdentity);
            if (lease == null)
                return Result(GogArchiveRestoreStatus.Busy, GogArchiveRestoreOutcome.Skipped);
            const string target = GogArchiveVolume.MarkerName;
            var bytes = plan.Backup.Files.First(file => file.Path == target).Bytes;
            ProtectOriginalsBeforeMarkerRestore(directory, plan.Backup.Manifest.ArchiveId, VerifyTarget);
            WriteMetadata(directory, target, null, bytes, () => published = true, VerifyTarget,
                ct.ThrowIfCancellationRequested, publishNew: true);
            if (directory.ObserveFile(target) is not { } marker ||
                !ReadStableMetadata(directory, target, GogArchiveVolume.MarkerSize, marker).AsSpan().SequenceEqual(bytes))
                throw new IOException("The restored archive volume marker could not be verified.");
            VerifyTarget();
            return Result(GogArchiveRestoreStatus.Finished, GogArchiveRestoreOutcome.Restored);

            void VerifyTarget()
            {
                root.Verify();
                if (directory.ReadRegularFile(GogArchiveManifest.LeaseName) != leaseIdentity ||
                    directory.ObserveFile(GogArchiveManifest.FileName) != reviewedManifest ||
                    !published && directory.ReadEntry(target, out _) != null)
                    throw new IOException("The archive changed during volume marker restoration.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Result(GogArchiveRestoreStatus.Cancelled, GogArchiveRestoreOutcome.Cancelled);
        }
        catch (Exception ex) when (IsFileError(ex) || ex is JsonException or InvalidDataException)
        {
            return Result(GogArchiveRestoreStatus.Failed, published ? GogArchiveRestoreOutcome.Uncertain : GogArchiveRestoreOutcome.Failed)
                with { StorageFailure = GogArchivePublication.StorageFailure(ex) };
        }

        static GogArchiveRestoreResult Result(GogArchiveRestoreStatus status, GogArchiveRestoreOutcome outcome) =>
            new(status, [new(RestoreVolumeMarkerKey, outcome)]);
    }
}
