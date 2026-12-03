using System;
using System.IO;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores;

/// <summary>
/// Deletes store-managed directory trees without following symbolic links.
/// Callers remain responsible for provider-specific containment and ownership checks.
/// </summary>
internal static class StoreDirectoryDeletionHelper
{
    internal readonly record struct DirectoryIdentity(string Path, LinuxFileSystemHelper.EntryIdentity Entry)
    {
        internal void Verify()
        {
            if (ContainsSymbolicLinkInPath(Path) || LinuxFileSystemHelper.ReadEntryIdentity(Path) != Entry)
                throw new IOException($"The directory or its mount changed: '{Path}'.");
        }
    }

    internal static DirectoryIdentity CaptureDirectory(string path)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (ContainsSymbolicLinkInPath(fullPath))
            throw new IOException($"The directory path contains a symbolic link: '{fullPath}'.");

        var entry = LinuxFileSystemHelper.ReadEntryIdentity(fullPath);
        if (entry == null)
            throw new DirectoryNotFoundException($"The directory is missing or its drive is offline: '{fullPath}'.");
        if (!entry.Value.IsDirectory)
            throw new IOException($"The path does not identify a directory: '{fullPath}'.");

        using var entries = Directory.EnumerateFileSystemEntries(fullPath).GetEnumerator();
        entries.MoveNext(); // Check access even for a directory which appears empty.
        return new DirectoryIdentity(fullPath, entry.Value);
    }

    internal static void RequireNoMountedEntries(string path, bool includeRoot)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var mountedPath = FindMountedEntry(fullPath, includeRoot, File.ReadLines("/proc/self/mountinfo"));
        if (mountedPath != null)
            throw new IOException($"The directory overlaps a mounted filesystem: '{mountedPath}'.");
    }

    internal static string? FindMountedEntry(string root, bool includeRoot, System.Collections.Generic.IEnumerable<string> mountInfo)
    {
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        foreach (var line in mountInfo)
        {
            // mountinfo escapes whitespace and backslashes as octal sequences in path fields.
            var fields = line.Split(' ');
            if (fields.Length < 7)
                throw new IOException("Could not read the filesystem mount table.");
            var mountPath = fields[4].Replace("\\040", " ", StringComparison.Ordinal)
                .Replace("\\011", "\t", StringComparison.Ordinal)
                .Replace("\\012", "\n", StringComparison.Ordinal)
                .Replace("\\134", "\\", StringComparison.Ordinal);
            var matchesRoot = FileSystemPathIdentity.Equals(mountPath, root);
            if (matchesRoot ? includeRoot : mountPath.StartsWith(prefix, FileSystemPathIdentity.Comparison))
                return mountPath;
        }

        return null;
    }

    internal static bool ContainsSymbolicLinkInPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root))
            return false;

        var relativePath = Path.GetRelativePath(root, fullPath);
        if (relativePath == ".")
            return IsSymbolicLink(fullPath);

        var currentPath = root;
        foreach (var component in relativePath.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = Path.Combine(currentPath, component);

            try
            {
                if (IsSymbolicLink(currentPath))
                    return true;
            }
            catch (FileNotFoundException)
            {
                // Once a component is missing, no deeper component can exist.
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
        }

        return false;
    }

    internal static void DeleteDirectoryTreeWithoutFollowingLinks(
        string directoryPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return;

        var fullPath = Path.GetFullPath(directoryPath);
        if (ContainsSymbolicLinkInPath(fullPath))
        {
            throw new IOException(
                $"Refusing to delete directory '{fullPath}' because its path contains a symbolic link.");
        }

        if (LinuxFileSystemHelper.ReadEntryIdentity(fullPath) == null)
            return;

        var root = CaptureDirectory(fullPath);
        DeleteDirectoryTree(root, ct);
    }

    internal static void DeleteDirectoryTree(DirectoryIdentity root, CancellationToken ct)
    {
        RequireNoMountedEntries(root.Path, includeRoot: true);
        root.Verify();
        DeleteDirectoryEntryWithoutFollowingLinks(root.Path, root.Entry, ct, root.Entry);
    }

    internal static void DeleteDirectoryEntryWithoutFollowingLinks(string path,
        LinuxFileSystemHelper.EntryIdentity parent, CancellationToken ct,
        LinuxFileSystemHelper.EntryIdentity? expected = null)
    {
        ct.ThrowIfCancellationRequested();

        var entry = LinuxFileSystemHelper.ReadEntryIdentity(path);
        if (expected.HasValue && entry != expected)
            throw new IOException($"The directory or its mount changed: '{path}'.");
        if (entry is not { } identity)
            return;
        if (identity.MountId != parent.MountId)
            throw new IOException($"The directory overlaps a mounted filesystem: '{path}'.");

        if (!identity.IsDirectory)
        {
            File.Delete(path); // On Linux this also unlinks a symlink without touching its target.
            return;
        }

        foreach (var child in Directory.EnumerateFileSystemEntries(path))
        {
            VerifyIdentity();
            DeleteDirectoryEntryWithoutFollowingLinks(child, identity, ct);
        }

        ct.ThrowIfCancellationRequested();
        VerifyIdentity();
        Directory.Delete(path, recursive: false);

        void VerifyIdentity()
        {
            if (LinuxFileSystemHelper.ReadEntryIdentity(path) != identity)
                throw new IOException($"The directory or its mount changed: '{path}'.");
        }
    }

    private static bool IsSymbolicLink(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
