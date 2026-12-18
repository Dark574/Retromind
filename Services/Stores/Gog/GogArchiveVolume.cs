using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed class GogArchiveVolumeException(DownloadReason reason)
    : IOException(GogArchiveVolume.Message(reason))
{
    internal DownloadReason Reason { get; } = reason;
}

internal sealed class GogArchiveMarkerMissingException() : IOException(GogArchiveStrings.Get("VolumeMarkerMissing",
    "This folder contains a GOG archive manifest, but its volume marker is missing. Copy the original marker with the archive or restore it on the original medium from a metadata backup."));

internal enum GogArchiveRetentionStatus { KeepAll, CleanupEffective, ConsentInactive, VolumeUnavailable }

// The persisted token identifies a confirmed archive root. The current kernel mount and inode
// pin one operation, including space checks and publication, to the directory that was verified.
internal sealed class GogArchiveVolume
{
    internal const string MarkerName = ".retromind-gog-archive-volume-v1";
    internal const int MarkerSize = 32;
    private readonly StoreDirectoryDeletionHelper.DirectoryIdentity _anchor;
    private readonly string? _token;
    private readonly string? _mountBoundary;
    private readonly ulong? _uniqueMount;

    private GogArchiveVolume(string root, StoreDirectoryDeletionHelper.DirectoryIdentity anchor, string? token,
        string? mountBoundary = null, ulong? uniqueMount = null)
    {
        Root = root;
        _anchor = anchor;
        _token = token;
        _mountBoundary = mountBoundary;
        _uniqueMount = uniqueMount;
    }

    internal string Root { get; }
    internal string? ArchiveId => _token;
    internal ulong MountId => _anchor.Entry.MountId;

    internal bool HasCleanupConsent(DownloadSettings selection) =>
        CheckCleanupConsent(selection) == GogArchiveRetentionStatus.CleanupEffective;

    internal static GogArchiveRetentionStatus ReadRetentionStatus(DownloadSettings selection)
    {
        try { return Validate(selection).CheckCleanupConsent(selection); }
        catch (GogArchiveVolumeException ex) when (ex.Reason == DownloadReason.ArchiveVolumeDifferent &&
            selection.ConfirmedGogCleanupConsent != null)
        {
            return GogArchiveRetentionStatus.ConsentInactive;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return GogArchiveRetentionStatus.VolumeUnavailable;
        }
    }

    private GogArchiveRetentionStatus CheckCleanupConsent(DownloadSettings selection)
    {
        if (selection.ConfirmedGogCleanupConsent == null)
            return GogArchiveRetentionStatus.KeepAll;
        if (ArchiveId == null || selection.CleanupConsentFor(ArchiveId) == null)
            return GogArchiveRetentionStatus.ConsentInactive;
        VerifyPath(Root);
        using var root = new LinuxFileSystemHelper.DirectoryHandle(Root, _anchor.Entry);
        var fileSystem = root.ReadExtFileSystemBinding();
        var medium = CleanupMedium(root, fileSystem);
        if (medium == null)
            return GogArchiveRetentionStatus.VolumeUnavailable;
        return MatchesCleanupMedium(selection, fileSystem, medium)
            ? GogArchiveRetentionStatus.CleanupEffective : GogArchiveRetentionStatus.ConsentInactive;
    }

    internal DownloadSettings AllowFutureCleanup(DownloadSettings selection)
    {
        if (ArchiveId == null)
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
        VerifyPath(Root);
        using var root = new LinuxFileSystemHelper.DirectoryHandle(Root, _anchor.Entry);
        var fileSystem = root.ReadExtFileSystemBinding();
        var medium = CleanupMedium(root, fileSystem) ??
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
        return selection.AllowFutureCleanup(ArchiveId, fileSystem, medium);
    }

    internal static bool MatchesCleanupMedium(DownloadSettings selection,
        LinuxFileSystemHelper.DirectoryHandle root, string? fileSystem) =>
        MatchesCleanupMedium(selection, fileSystem, CleanupMedium(root, fileSystem));

    private static bool MatchesCleanupMedium(DownloadSettings selection, string? fileSystem, string? medium) =>
        selection.GogCleanupFileSystem == fileSystem &&
        medium != null && selection.GogCleanupExplicitConfirmation?.Medium == medium;

    private static string? CleanupMedium(LinuxFileSystemHelper.DirectoryHandle root, string? fileSystem)
    {
        if (fileSystem != null)
            return "ext:" + fileSystem;
        // A regular mount ID can be reused after unmounting. Only persist a unique kernel mount ID.
        if (root.ReadUniqueMountId() is not { } mount)
            return null;
        string bootId;
        try
        {
            bootId = File.ReadAllText("/proc/sys/kernel/random/boot_id");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        var entry = root.Identity;
        return Guid.TryParse(bootId, out var boot)
            ? $"{boot:N}:{mount}:{entry.DeviceMajor}:{entry.DeviceMinor}:{entry.Inode}" : null;
    }

    internal static GogArchiveVolume Validate(DownloadSettings settings)
    {
        try
        {
            try { GameArchiveConfiguration.Validate(settings, AppPaths.DataRoot, DownloadSettings.GogArchiveFolder); }
            catch (GameArchiveConfigurationException ex)
            {
                throw new GogArchiveVolumeException(ex.Connection == GameArchiveConnection.Missing ? DownloadReason.ArchiveVolumeMissing :
                    ex.Connection == GameArchiveConnection.Different ? DownloadReason.ArchiveVolumeDifferent : DownloadReason.ArchiveVolumeUnverified);
            }
            var root = GogInstallerArchive.GetArchiveRoot(settings);
            if (settings.GogArchiveIdentity == null)
            {
                if (!string.IsNullOrWhiteSpace(settings.EffectiveGogArchiveDirectory))
                    throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);

                var local = StoreDirectoryDeletionHelper.CaptureDirectory(AppPaths.DataRoot);
                var volume = new GogArchiveVolume(root, local, null);
                volume.VerifyPath(root);
                return volume;
            }

            if (!TryReadConfirmedIdentity(settings, out var token, out var depth))
                throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
            if (LinuxFileSystemHelper.ReadEntryIdentity(root) == null)
                throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeMissing);

            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(root);
            using var handle = new LinuxFileSystemHelper.DirectoryHandle(root, directory.Entry);
            var uniqueMount = handle.ReadUniqueMountId();
            if (ReadToken(directory) != token)
            {
                throw new GogArchiveVolumeException(IsUnavailable(BoundaryPath(root, depth))
                    ? DownloadReason.ArchiveVolumeMissing : DownloadReason.ArchiveVolumeDifferent);
            }

            var confirmed = new GogArchiveVolume(root, directory, token, BoundaryPath(root, MountBoundaryDepth(directory)), uniqueMount);
            confirmed.VerifyMount(root);
            return confirmed;
        }
        catch (Exception ex) when (ex is not GogArchiveVolumeException &&
                                   ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
        }
    }

    internal static DownloadSettings ConfirmWithRetention(DownloadSettings settings)
    {
        var confirmed = Confirm(settings);
        var archiveVolume = Validate(confirmed);
        if (archiveVolume.HasCleanupConsent(confirmed))
            return confirmed;
        return confirmed.ProtectExistingInstallers();
    }

    internal static DownloadSettings Confirm(DownloadSettings settings)
    {
        GameArchiveConfiguration.Validate(settings, AppPaths.DataRoot, DownloadSettings.GogArchiveFolder);
        if (settings.GameArchiveRoot != null && settings.GogArchiveIdentity != null)
        {
            _ = Validate(settings);
            return settings;
        }
        var root = GogInstallerArchive.GetArchiveRoot(settings);
        var directory = settings.GameArchiveRoot == null ? StoreDirectoryDeletionHelper.PrepareDirectory(root) : StoreDirectoryDeletionHelper.CaptureDirectory(root);
        var token = ReadToken(directory);
        using var handle = new LinuxFileSystemHelper.DirectoryHandle(root, directory.Entry);
        if (token == null)
        {
            token = Guid.NewGuid().ToString("N");
            new GogArchiveManifestStore().PublishNewVolumeMarker(handle, Encoding.ASCII.GetBytes(token), VerifyNewMarker);
        }
        else
        {
            var marker = handle.ObserveFile(MarkerName)
                ?? throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
            using var stream = handle.OpenRegularFile(MarkerName, FileMode.Open, FileAccess.Read, marker.Identity, out _);
            GogArchivePublication.FlushFile(stream, MarkerName, null);
            if (handle.ObserveFile(MarkerName) != marker)
                throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
        }

        GogArchivePublication.FlushDirectories(root, directory.Entry, CancellationToken.None, requirePersistent: false);
        directory.Verify();
        var depth = MountBoundaryDepth(directory);
        var confirmed = settings with { GogArchiveIdentity = $"v1:{token}:{depth}" };
        _ = Validate(confirmed);
        return confirmed;

        void VerifyNewMarker()
        {
            directory.Verify();
            if (handle.ReadEntry(GogArchiveManifest.FileName, out _) != null ||
                handle.ReadEntry(GogArchiveManifest.BackupName, out _) != null)
                throw new GogArchiveMarkerMissingException();
        }
    }

    internal void VerifyPath(string path)
    {
        try
        {
            if (!StoreMutationSafety.Contains(Root, path))
                throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
            if (_token != null)
            {
                var current = LinuxFileSystemHelper.ReadEntryIdentity(Root);
                if (current != _anchor.Entry)
                {
                    throw new GogArchiveVolumeException(current == null || IsUnavailable(_mountBoundary)
                        ? DownloadReason.ArchiveVolumeMissing : DownloadReason.ArchiveVolumeDifferent);
                }
                if (ReadToken(_anchor) != _token)
                    throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeDifferent);
                VerifyMount(Root);
            }

            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(_anchor, path);
        }
        catch (Exception ex) when (ex is not GogArchiveVolumeException &&
                                   ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
        }
    }

    private void VerifyMount(string path)
    {
        if (_uniqueMount is { } expected && LinuxFileSystemHelper.ReadUniqueMountId(path) != expected)
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeDifferent);
    }

    internal static string Message(DownloadReason reason) =>
        Strings.ResourceManager.GetString("Downloads.Reason." + reason, Strings.Culture) ?? reason switch
        {
            DownloadReason.ArchiveVolumeMissing => "The GOG archive drive is unavailable.",
            DownloadReason.ArchiveVolumeDifferent => "The GOG archive is on a different drive than the confirmed target.",
            DownloadReason.ArchiveVolumeUnverified => "The GOG archive target could not be verified. Confirm it in Download settings.",
            _ => "The verified GOG installer could not be copied to the archive."
        };

    private static string? ReadToken(StoreDirectoryDeletionHelper.DirectoryIdentity directory)
    {
        var path = Path.Combine(directory.Path, MarkerName);
        if (StoreDirectoryDeletionHelper.ReadRegularChild(directory, path, singleLink: true) is not { } entry)
            return null;
        using var stream = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
        if (stream.Length != MarkerSize)
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
        Span<byte> token = stackalloc byte[MarkerSize];
        stream.ReadExactly(token);
        var value = Encoding.ASCII.GetString(token);
        return IsToken(value) ? value : throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
    }

    private static bool IsToken(string value) => Guid.TryParseExact(value, "N", out _);

    internal static bool TryReadConfirmedIdentity(DownloadSettings settings, out string token, out int depth)
    {
        var identity = settings.GogArchiveIdentity?.Split(':');
        token = string.Empty;
        depth = -1;
        if (identity is not ["v1", var value, var boundary] || !IsToken(value) ||
            !int.TryParse(boundary, out depth) || depth is < -1 or > 1024)
            return false;
        token = value;
        return true;
    }

    private static string? BoundaryPath(string root, int depth)
    {
        if (depth < 0)
            return null;
        for (var index = 0; index < depth && Path.GetDirectoryName(root) is { } parent; index++)
            root = parent;
        return root;
    }

    private static bool IsUnavailable(string? boundary)
    {
        if (boundary == null || Path.GetDirectoryName(boundary) is not { } parent)
            return false;
        var current = LinuxFileSystemHelper.ReadEntryIdentity(boundary);
        return current == null || current.Value.MountId == LinuxFileSystemHelper.ReadEntryIdentity(parent)?.MountId;
    }

    internal static int MountBoundaryDepth(StoreDirectoryDeletionHelper.DirectoryIdentity directory)
    {
        var current = directory.Path;
        for (var depth = 0; Path.GetDirectoryName(current) is { } parent; depth++, current = parent)
        {
            var entry = LinuxFileSystemHelper.ReadEntryIdentity(parent) ??
                throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
            if (entry.MountId != directory.Entry.MountId)
                return depth;
        }

        return -1;
    }
}
