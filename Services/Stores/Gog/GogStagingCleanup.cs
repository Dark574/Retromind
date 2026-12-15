using System;
using System.IO;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal enum GogStagingCleanupStatus { Removed, Missing, Retained, Deferred, Incomplete }

internal sealed record GogStagingCleanup(string Path, GogStagingCleanupStatus Status, string? Error = null)
{
    internal static GogStagingCleanup RemoveDirectory(string path,
        StoreDirectoryDeletionHelper.DirectoryIdentity? expected = null)
    {
        try
        {
            if (StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path))
                throw new IOException("The staging directory path contains a symbolic link.");
            if (LinuxFileSystemHelper.ReadEntryIdentity(path) == null)
                return new(path, GogStagingCleanupStatus.Missing);
            if (GogInstallerPayload.HasArchiveRetry(path))
                return new(path, GogStagingCleanupStatus.Retained);
            if (expected is { } directory)
            {
                if (!FileSystemPathIdentity.Equals(path, directory.Path))
                    throw new IOException("The staging directory path changed.");
                StoreDirectoryDeletionHelper.DeleteDirectoryTree(directory, default);
            }
            else
                StoreDirectoryDeletionHelper.DeleteDirectoryTreeWithoutFollowingLinks(path);
            if (LinuxFileSystemHelper.ReadEntryIdentity(path) != null)
                throw new IOException("The staging directory still exists after cleanup.");
            return new(path, GogStagingCleanupStatus.Removed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(path, GogStagingCleanupStatus.Incomplete, ex.Message);
        }
    }
}
