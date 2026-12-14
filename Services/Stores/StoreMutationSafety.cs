using System;
using System.IO;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores;

internal static class StoreMutationSafety
{
    internal static StoreDirectoryDeletionHelper.DirectoryIdentity CaptureInstallDirectory(string path,
        bool removeRoot)
    {
        var target = StoreDirectoryDeletionHelper.CaptureDirectory(path);
        StoreDirectoryDeletionHelper.RequireNoMountedEntries(target.Path, includeRoot: removeRoot);
        return target;
    }

    internal static StoreDirectoryDeletionHelper.DirectoryIdentity? FindOwnedPrefix(MediaItem item, string installPath,
        bool deletePrefix)
    {
        if (!deletePrefix)
            return null;

        try
        {
            var root = ResolveManagedPrefix(item, installPath);
            if (root == null)
                return null;
            var candidate = CaptureInstallDirectory(root, removeRoot: true);
            return WinePrefixService.ConfirmsPrefixDeletionOwner(root, item.Id) ? candidate : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static string? ResolveManagedPrefix(MediaItem item, string installPath)
    {
        if (string.IsNullOrWhiteSpace(item.PrefixPath))
            return null;
        var library = AppPaths.LibraryRoot;
        var root = PrefixPathHelper.ResolveAbsolutePrefixPath(item.PrefixPath, library);
        if (FileSystemPathIdentity.Equals(Path.GetFileName(root), "pfx"))
            root = Path.GetDirectoryName(root)!;
        return WinePrefixService.IsManagedPrefixDeletionLocation(root, library) &&
               !Contains(root, installPath) && !Contains(installPath, root) ? root : null;
    }

    internal static bool Contains(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", FileSystemPathIdentity.Comparison);
    }
}
