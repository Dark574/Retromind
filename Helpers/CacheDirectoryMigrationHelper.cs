using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Services.Stores;

namespace Retromind.Helpers;

internal static class CacheDirectoryMigrationHelper
{
    internal static async Task MigrateAsync(
        string sourceDirectory,
        string destinationDirectory,
        IReadOnlySet<string> allowedExtensions,
        string diagnosticCategory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        ArgumentNullException.ThrowIfNull(allowedExtensions);
        ArgumentException.ThrowIfNullOrWhiteSpace(diagnosticCategory);

        sourceDirectory = Path.GetFullPath(sourceDirectory);
        destinationDirectory = Path.GetFullPath(destinationDirectory);
        if (StoreMutationSafety.Contains(sourceDirectory, destinationDirectory) ||
            StoreMutationSafety.Contains(destinationDirectory, sourceDirectory) || !Directory.Exists(sourceDirectory))
            return;

        try
        {
            var source = StoreDirectoryDeletionHelper.CaptureDirectory(sourceDirectory);
            StoreDirectoryDeletionHelper.RequireNoMountedEntries(source.Path, includeRoot: false);
            var sourceFiles = GetCacheFileSnapshots(source, allowedExtensions, cancellationToken, out var sourceDirectories);
            if (sourceFiles.Count == 0)
                return;

            cancellationToken.ThrowIfCancellationRequested();
            var destination = StoreDirectoryDeletionHelper.PrepareDirectory(destinationDirectory);
            if (source.Entry.DeviceMajor == destination.Entry.DeviceMajor && source.Entry.DeviceMinor == destination.Entry.DeviceMinor &&
                source.Entry.Inode == destination.Entry.Inode)
                throw new IOException("The source and destination identify the same cache directory.");
            StoreDirectoryDeletionHelper.RequireNoMountedEntries(destination.Path, includeRoot: false);
            foreach (var file in sourceFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = Path.Combine(destination.Path, Path.GetRelativePath(source.Path, file.Path));
                var parentPath = Path.GetDirectoryName(target)!;
                StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(destination, parentPath);
                var parent = StoreDirectoryDeletionHelper.PrepareDirectory(parentPath);
                var current = StoreDirectoryDeletionHelper.ReadRegularChild(parent, target);
                if (current != null && File.GetLastWriteTimeUtc(target) >= file.LastWriteTimeUtc)
                    continue;
                await CopyCacheFileAtomicallyAsync(source, file, destination, parent, target, current, cancellationToken).ConfigureAwait(false);
            }

            // Retain the source if a refresh replaced any of the files during migration.
            if (sourceFiles.Any(file => !IsUnchanged(source, file)))
                return;
            foreach (var file in sourceFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsUnchanged(source, file))
                    return;
                LinuxFileSystemHelper.Unlink(file.Path);
            }

            var affectedDirectories = new HashSet<string>(StringComparer.Ordinal) { source.Path };
            foreach (var file in sourceFiles)
            {
                for (var directory = file.Parent.Path; affectedDirectories.Add(directory); directory = Path.GetDirectoryName(directory)!) { }
            }
            var parents = affectedDirectories.Select(path => sourceDirectories[path]).OrderByDescending(directory => directory.Path.Length);
            foreach (var parent in parents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    parent.Verify();
                    StoreDirectoryDeletionHelper.RequireNoMountedEntries(parent.Path, includeRoot: true);
                    Directory.Delete(parent.Path, recursive: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[{diagnosticCategory}] Could not migrate cache: {ex.Message}");
        }
    }

    private static List<CacheFileSnapshot> GetCacheFileSnapshots(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        IReadOnlySet<string> allowedExtensions, CancellationToken ct,
        out Dictionary<string, StoreDirectoryDeletionHelper.DirectoryIdentity> directories)
    {
        var files = new List<CacheFileSnapshot>();
        directories = new(StringComparer.Ordinal);
        var pending = new Stack<StoreDirectoryDeletionHelper.DirectoryIdentity>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            directory.Verify();
            directories.Add(directory.Path, directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory.Path))
            {
                ct.ThrowIfCancellationRequested();
                directory.Verify();
                if (LinuxFileSystemHelper.ReadEntryIdentity(path) is not { } entry || entry.MountId != root.Entry.MountId)
                    throw new IOException($"A cache entry changed or crossed a mount boundary: '{path}'.");
                if (entry.IsDirectory)
                    pending.Push(new(path, entry));
                else if (entry.IsRegularFile && allowedExtensions.Contains(Path.GetExtension(path)))
                {
                    var info = new FileInfo(path);
                    files.Add(new(path, directory, entry, info.Length, info.LastWriteTimeUtc));
                }
            }
        }
        return files;
    }

    private static async Task CopyCacheFileAtomicallyAsync(StoreDirectoryDeletionHelper.DirectoryIdentity source,
        CacheFileSnapshot file, StoreDirectoryDeletionHelper.DirectoryIdentity destination,
        StoreDirectoryDeletionHelper.DirectoryIdentity parent, string target, LinuxFileSystemHelper.EntryIdentity? previous,
        CancellationToken ct)
    {
        var temporary = Path.Combine(parent.Path, $".retromind-cache-{Guid.NewGuid():N}.tmp");
        LinuxFileSystemHelper.EntryIdentity? ownedTemporary = null;
        try
        {
            if (!IsUnchanged(source, file))
                throw new IOException($"A cache entry changed: '{file.Path}'.");
            parent.Verify();
            await using (var input = File.OpenRead(file.Path))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownedTemporary = StoreDirectoryDeletionHelper.ReadRegularChild(parent, temporary, singleLink: true);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            destination.Verify();
            if (ownedTemporary == null || StoreDirectoryDeletionHelper.ReadRegularChild(parent, temporary, singleLink: true) != ownedTemporary)
                throw new IOException($"The temporary cache entry changed: '{temporary}'.");
            File.SetLastWriteTimeUtc(temporary, file.LastWriteTimeUtc);
            if (StoreDirectoryDeletionHelper.ReadRegularChild(parent, target) != previous ||
                StoreDirectoryDeletionHelper.ReadRegularChild(parent, temporary, singleLink: true) != ownedTemporary ||
                !LinuxFileSystemHelper.TryRename(temporary, target))
                throw new IOException($"The cache destination changed: '{target}'.");
            ownedTemporary = null;
        }
        finally
        {
            if (ownedTemporary != null)
            {
                try
                {
                    if (StoreDirectoryDeletionHelper.ReadRegularChild(parent, temporary, singleLink: true) == ownedTemporary)
                        File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsUnchanged(StoreDirectoryDeletionHelper.DirectoryIdentity source, CacheFileSnapshot file)
    {
        source.Verify();
        if (StoreDirectoryDeletionHelper.ReadRegularChild(file.Parent, file.Path) != file.Entry)
            return false;
        var info = new FileInfo(file.Path);
        return info.Length == file.Length && info.LastWriteTimeUtc == file.LastWriteTimeUtc;
    }

    private sealed record CacheFileSnapshot(string Path, StoreDirectoryDeletionHelper.DirectoryIdentity Parent,
        LinuxFileSystemHelper.EntryIdentity Entry, long Length, DateTime LastWriteTimeUtc);
}
