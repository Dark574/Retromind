using System;
using System.IO;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Services.Stores;

namespace Retromind.Services;

internal sealed partial class MetadataRestoreTransaction
{
    // Advisory progress for independent archive commits. Unlike the two-file commit journal,
    // this record cannot authorize or automatically replay a write to another filesystem.
    internal const string AreaProgressName = ".retromind-restore-areas.json";
    internal sealed record AreaProgress(int Version, string Backup, MetadataRestoreAreas Selected, MetadataRestoreAreas Completed);

    internal bool HasInterruptedAreas
    {
        get
        {
            var path = Path.Combine(_root, AreaProgressName);
            if (!MetadataFileStorage.Exists(path)) return false;
            try
            {
                using var input = MetadataFileStorage.OpenRead(path);
                if (input.Length > 16384) return true;
                var progress = JsonSerializer.Deserialize<AreaProgress>(input);
                return progress is not { Version: 1 } || progress.Selected != progress.Completed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return true; }
        }
    }

    internal void RecordAreas(AreaProgress progress)
    {
        var root = StoreDirectoryDeletionHelper.CaptureDirectory(_root);
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
        ProviderArchiveBackup.PublishManifest(directory, AreaProgressName, directory.ObserveFile(AreaProgressName),
            JsonSerializer.SerializeToUtf8Bytes(progress), root.Verify);
    }

    internal void ClearAreas()
    {
        var root = StoreDirectoryDeletionHelper.CaptureDirectory(_root);
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
        if (directory.ObserveFile(AreaProgressName) is { } stamp)
        {
            root.Verify();
            if (directory.RemoveVerifiedFile(AreaProgressName, stamp) != LinuxFileSystemHelper.VerifiedFileRemoval.Removed)
                throw new IOException("The restore progress changed.");
            directory.Flush();
        }
    }
}
