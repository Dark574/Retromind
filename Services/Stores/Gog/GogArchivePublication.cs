using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Retromind.Helpers;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchivePublicationStep
{
    CopyFile, SyncFile, PartPublished, MetadataPublished, SyncDirectory, Durable, ReleasingStaging,
    SyncStagingEvidenceFile, SyncStagingEvidenceDirectory
}

internal sealed class GogArchiveDurabilityException(Exception inner)
    : IOException("The installer archive publication could not be durably synchronized.", inner);

internal static class GogArchivePublication
{
    internal static DownloadReason FailureReason(Exception error) => error switch
    {
        GogArchiveVolumeException volume => volume.Reason,
        GogArchivePublicationDeferred deferred => deferred.Reason,
        GogArchiveOfferChanged => DownloadReason.GogOfferChanged,
        GogInstallerChecksumException checksum => checksum.IsInvalid ? DownloadReason.GogChecksumInvalid : DownloadReason.GogChecksumUnavailable,
        System.Net.Http.HttpRequestException => DownloadReason.NetworkFailure,
        _ => StorageFailure(error) ?? DownloadReason.ArchiveTransferFailed
    };

    internal static DownloadReason? StorageFailure(Exception error)
    {
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
        {
            if (cause is not IOException) continue;
            switch (cause.HResult)
            {
                case 28: return DownloadReason.ArchiveSpace; // ENOSPC
                case 30: return DownloadReason.GogArchiveReadOnly; // EROFS
                case 5: return DownloadReason.GogArchiveIoError; // EIO
            }
        }
        return error is GogInsufficientDiskSpaceException ? DownloadReason.ArchiveSpace :
            error is GogArchiveDurabilityException ? DownloadReason.GogArchiveDurabilityUnconfirmed : null;
    }

    internal static void FlushFile(FileStream file, string path, Action<GogArchivePublicationStep, string>? checkpoint)
    {
        try
        {
            checkpoint?.Invoke(GogArchivePublicationStep.SyncFile, path);
            file.Flush();
            // FileStream's disk flush skips read-only streams and can suppress Unix fsync errors.
            LinuxFileSystemHelper.Synchronize(file.SafeFileHandle, $"file '{path}'");
        }
        catch (IOException ex) { throw new GogArchiveDurabilityException(ex); }
    }

    internal static void RequirePersistentFileSystem(LinuxFileSystemHelper.DirectoryHandle directory)
    {
        try
        {
            if (directory.IsVolatileFileSystem())
                throw new IOException("The archive filesystem does not survive a restart.");
        }
        catch (IOException ex) { throw new GogArchiveDurabilityException(ex); }
    }

    internal static void FlushDirectories(string path, LinuxFileSystemHelper.EntryIdentity expected, CancellationToken ct,
        Action<GogArchivePublicationStep, string>? checkpoint = null, GogArchiveVolume? volume = null,
        bool requirePersistent = true)
    {
        volume?.VerifyPath(path);
        var directories = new List<(string Path, LinuxFileSystemHelper.EntryIdentity Entry)>();
        var current = path;
        var entry = expected;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            directories.Add((current, entry));
            using (var directory = new LinuxFileSystemHelper.DirectoryHandle(current, entry))
            {
                if (requirePersistent)
                    RequirePersistentFileSystem(directory);
                try
                {
                    checkpoint?.Invoke(GogArchivePublicationStep.SyncDirectory, current);
                    directory.Flush();
                }
                catch (IOException ex) { throw new GogArchiveDurabilityException(ex); }
            }
            if (Path.GetDirectoryName(current) is not { } parent)
                break;
            if (LinuxFileSystemHelper.ReadEntryIdentity(parent) is not { IsDirectory: true } parentEntry)
                throw new IOException("An archive parent directory disappeared.");
            // A mount's directory entry belongs to the mounted filesystem. The parent
            // on the other side of the mount does not publish any of its descendants.
            if (parentEntry.MountId != expected.MountId)
                break;
            current = parent;
            entry = parentEntry;
        }

        volume?.VerifyPath(path);
        foreach (var directory in directories)
            if (LinuxFileSystemHelper.ReadEntryIdentity(directory.Path) != directory.Entry)
                throw new IOException("An archive directory changed during publication.");
    }
}
