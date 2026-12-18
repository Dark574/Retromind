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

    internal static DirectoryIdentity PrepareDirectory(string path)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (ContainsSymbolicLinkInPath(fullPath))
            throw new IOException($"The directory path contains a symbolic link: '{fullPath}'.");
        var parent = fullPath;
        while (LinuxFileSystemHelper.ReadEntryIdentity(parent) == null)
            parent = Path.GetDirectoryName(parent) ?? throw new IOException($"No existing parent for '{fullPath}'.");
        var anchor = CaptureDirectory(parent);
        if (anchor.Path == fullPath)
            return anchor;
        anchor.Verify();
        if (ContainsSymbolicLinkInPath(fullPath))
            throw new IOException($"The directory path changed: '{fullPath}'.");
        Directory.CreateDirectory(fullPath);
        anchor.Verify();
        var created = CaptureDirectory(fullPath);
        if (created.Entry.MountId != anchor.Entry.MountId)
            throw new IOException($"The created directory crossed a mount boundary: '{fullPath}'.");
        return created;
    }

    internal static void VerifyContainedDirectoryPath(DirectoryIdentity root, string path)
    {
        root.Verify();
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!StoreMutationSafety.Contains(root.Path, fullPath) || ContainsSymbolicLinkInPath(fullPath))
            throw new IOException($"The directory path is outside the verified tree or linked: '{fullPath}'.");
        for (var current = fullPath; !FileSystemPathIdentity.Equals(current, root.Path); current = Path.GetDirectoryName(current)!)
        {
            if (LinuxFileSystemHelper.ReadEntryIdentity(current) is { } entry &&
                (!entry.IsDirectory || entry.MountId != root.Entry.MountId))
                throw new IOException($"The directory path changed type or crossed a mount boundary: '{current}'.");
        }
    }

    internal static LinuxFileSystemHelper.EntryIdentity? ReadRegularChild(DirectoryIdentity directory, string path,
        bool singleLink = false)
    {
        directory.Verify();
        var fullPath = Path.GetFullPath(path);
        if (!FileSystemPathIdentity.Equals(fullPath, path) ||
            !FileSystemPathIdentity.Equals(Path.GetDirectoryName(fullPath), directory.Path))
            throw new IOException($"The file path is outside the verified directory: '{path}'.");
        var entry = LinuxFileSystemHelper.ReadEntryIdentity(path, out var links);
        if (entry is { } file && (!file.IsRegularFile || file.MountId != directory.Entry.MountId || (singleLink && links != 1)))
            throw new IOException($"The file is linked, mounted or not a regular file: '{path}'.");
        return entry;
    }

    internal static void WriteRegularChildAtomically(DirectoryIdentity directory, string path, Action<Stream> write,
        bool singleLink = false)
    {
        var original = ReadRegularChild(directory, path, singleLink);
        var temporary = Path.Combine(directory.Path, $".retromind-{Guid.NewGuid():N}.tmp");
        LinuxFileSystemHelper.EntryIdentity? created = null;
        try
        {
            directory.Verify();
            using (var stream = LinuxFileSystemHelper.OpenRegularFile(temporary, FileMode.CreateNew,
                       FileAccess.Write, null, out var opened))
            {
                created = opened;
                if (ReadRegularChild(directory, temporary, singleLink: true) != opened)
                    throw new IOException($"The temporary file changed: '{temporary}'.");
                write(stream);
            }
            if (created == null || ReadRegularChild(directory, temporary, singleLink: true) != created ||
                ReadRegularChild(directory, path, singleLink) != original || !LinuxFileSystemHelper.TryRename(temporary, path))
                throw new IOException($"Could not safely publish '{path}'.");
            created = null;
        }
        finally
        {
            if (created != null)
            {
                try
                {
                    if (ReadRegularChild(directory, temporary, singleLink: true) == created)
                        File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal static void RequireNoMountedEntries(string path, bool includeRoot)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var mountedPath = FindMountedEntry(fullPath, includeRoot, File.ReadLines("/proc/self/mountinfo"));
        if (mountedPath != null)
            throw new IOException($"The directory overlaps a mounted filesystem: '{mountedPath}'.");
    }

    // Compare filesystem-relative paths as well as configured mount paths. This
    // recognizes a bind-mounted alias of an already protected archive subtree.
    internal static bool IsWithinMountedLocation(string root, string path)
    {
        if (StoreMutationSafety.Contains(root, path))
            return true;
        var rootEntry = LinuxFileSystemHelper.ReadEntryIdentity(root);
        var pathEntry = LinuxFileSystemHelper.ReadEntryIdentity(path);
        if (rootEntry == null || pathEntry == null ||
            rootEntry.Value.DeviceMajor != pathEntry.Value.DeviceMajor ||
            rootEntry.Value.DeviceMinor != pathEntry.Value.DeviceMinor)
            return false;
        var mounts = File.ReadAllLines("/proc/self/mountinfo");
        var rootLocation = Location(root, rootEntry.Value.MountId);
        var pathLocation = Location(path, pathEntry.Value.MountId);
        return StoreMutationSafety.Contains(rootLocation, pathLocation);

        string Location(string absolute, ulong id)
        {
            foreach (var line in mounts)
            {
                var fields = line.Split(' ');
                if (fields.Length < 7)
                    throw new IOException("Could not read the filesystem mount table.");
                if (!ulong.TryParse(fields[0], out var mountId) || mountId != id)
                    continue;
                var point = DecodeMountPath(fields[4]);
                if (!StoreMutationSafety.Contains(point, absolute))
                    throw new IOException("The filesystem mount changed.");
                return Path.GetFullPath(Path.Combine(DecodeMountPath(fields[3]), Path.GetRelativePath(point, absolute)));
            }
            throw new IOException("The filesystem mount changed.");
        }
    }

    private static string DecodeMountPath(string path) => path.Replace("\\040", " ", StringComparison.Ordinal)
        .Replace("\\011", "\t", StringComparison.Ordinal)
        .Replace("\\012", "\n", StringComparison.Ordinal)
        .Replace("\\134", "\\", StringComparison.Ordinal);

    internal static string? FindMountedEntry(string root, bool includeRoot, System.Collections.Generic.IEnumerable<string> mountInfo)
    {
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        foreach (var line in mountInfo)
        {
            // mountinfo escapes whitespace and backslashes as octal sequences in path fields.
            var fields = line.Split(' ');
            if (fields.Length < 7)
                throw new IOException("Could not read the filesystem mount table.");
            var mountPath = DecodeMountPath(fields[4]);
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
