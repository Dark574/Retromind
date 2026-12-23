using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

// A cleanup ticket is invalidated as soon as another workflow selects the same staging path.
internal sealed class GogInstallerStagingUse
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, WeakReference<GogInstallerStagingUse>> Latest =
        new(FileSystemPathIdentity.Comparer);

    private readonly string _path;
    private GogInstallerPackage? _package;
    private Guid _evidenceId;
    private LinuxFileSystemHelper.FileStamp? _evidenceStamp;
    private GogStagingArchiveProof? _archive;
    private DownloadReason _archiveFailure;

    private GogInstallerStagingUse(string path) => _path = path;

    internal static GogInstallerStagingUse Begin(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var use = new GogInstallerStagingUse(path);
        lock (Gate)
        {
            foreach (var old in Latest.Where(entry => !entry.Value.TryGetTarget(out _)).Select(entry => entry.Key).ToArray())
                Latest.Remove(old);
            Latest[path] = new WeakReference<GogInstallerStagingUse>(use);
        }
        return use;
    }

    internal void Capture(GogDownloadedInstallerPackage downloaded, GogInstallerPackage package, GogStagingArchiveProof? archive,
        LinuxFileSystemHelper.FileStamp? evidenceStamp = null, DownloadReason archiveFailure = DownloadReason.None)
    {
        if (!FileSystemPathIdentity.Equals(_path, Path.TrimEndingDirectorySeparator(Path.GetFullPath(downloaded.StagingDirectory))))
            return;
        _package = package;
        _evidenceId = downloaded.StagingEvidenceId ?? Guid.Empty;
        _evidenceStamp = evidenceStamp;
        _archive = archive;
        _archiveFailure = archiveFailure;
    }

    internal GogStagingCleanup Release()
    {
        lock (Gate)
        {
            if (!Latest.TryGetValue(_path, out var current) ||
                !current.TryGetTarget(out var use) || !ReferenceEquals(use, this))
                return new(_path, GogStagingCleanupStatus.Retained);

            Latest.Remove(_path);
            return GogInstallerWorkflowService.DeleteStagingDirectoryBestEffort(_path, _package, _evidenceId, _archive, _evidenceStamp);
        }
    }

    internal GogQueuedStagingRelease? CaptureRelease(MediaItem item, string baseProduct, string installRoot,
        StoreInstallationReceipt installation, DownloadSettings settings, bool isDlc, bool awaitingArchive = false)
    {
        if (_package == null || _evidenceId == Guid.Empty || !Guid.TryParseExact(installation.Token, "N", out var operation))
            return null;
        try
        {
            var root = StoreDirectoryDeletionHelper.CaptureDirectory(installRoot);
            using var install = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
            var direct = new GogDirectStagingSource(item.Id, baseProduct,
                StoreInstallPathHelper.ToStoredPath(root.Path, preferPortablePath: true), root.Entry,
                Path.GetFileName(_path), installation, isDlc, FileSystem: install.ReadExtFileSystemBinding());
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(_path,
                StoreDirectoryDeletionHelper.CaptureDirectory(_path).Entry);
            if (GogStagingEvidence.ReadComplete(directory, _package, null, null) is not { } current ||
                current.Evidence.Id != _evidenceId || _evidenceStamp != null && current.Stamp != _evidenceStamp ||
                _archive != null && (_archive.PackageRevision != current.Evidence.PackageRevision ||
                    _archive.PayloadRevision != current.Evidence.PayloadRevision))
                return null;
            var archive = _archive == null || awaitingArchive ? null : GogQueuedStagingArchive.Capture(_archive, settings);
            if (_archive != null && archive == null && !awaitingArchive)
                return null;
            var release = new GogQueuedStagingRelease(operation, _package.GameId,
                GogInstallerArchive.GetPlatformName(_package.Platform), current.Evidence.PackageRevision,
                current.Evidence.PayloadRevision!, 0, current.Evidence.Id, current.Stamp, archive, Direct: direct,
                StagingFileSystem: directory.ReadExtFileSystemBinding(),
                AwaitingArchive: awaitingArchive ? GogArchiveTarget.Capture(settings) : null,
                ArchiveFailure: awaitingArchive ? _archiveFailure : DownloadReason.None);
            if (awaitingArchive)
            {
                var prepared = GogPreparedInstaller.Capture(_package);
                var title = _package.ProductTitle ?? _package.InstallerName;
                var withInstaller = release with { Installer = prepared, ProductTitle = title };
                if (withInstaller.IsValid)
                    release = withInstaller;
            }
            return release.IsValid && FileSystemPathIdentity.Equals(release.Path, _path) &&
                GogInstallDirectorySafety.HasOwnershipMarker(root.Path, item) ? release : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    // Called after the queue has durably accepted the exact release. A newer workflow
    // taking the same directory invalidates the old in-memory handoff.
    internal void TransferToQueue()
    {
        lock (Gate)
            if (Latest.TryGetValue(_path, out var current) && current.TryGetTarget(out var use) && ReferenceEquals(use, this))
                Latest.Remove(_path);
    }

    internal static GogStagingCleanup ReleasePending(string path, Func<GogStagingCleanup> release)
    {
        lock (Gate)
        {
            if (Latest.TryGetValue(path, out var current) && current.TryGetTarget(out _))
                return new(path, GogStagingCleanupStatus.Deferred);
            Latest.Remove(path);
            return release();
        }
    }
}
