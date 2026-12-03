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
        if (!deletePrefix || string.IsNullOrWhiteSpace(item.PrefixPath))
            return null;

        try
        {
            var library = AppPaths.LibraryRoot;
            var root = PrefixPathHelper.ResolveAbsolutePrefixPath(item.PrefixPath, library);
            if (FileSystemPathIdentity.Equals(Path.GetFileName(root), "pfx"))
                root = Path.GetDirectoryName(root)!;
            if (!WinePrefixService.IsManagedPrefixDeletionLocation(root, library) ||
                Contains(root, installPath) || Contains(installPath, root))
                return null;

            var candidate = CaptureInstallDirectory(root, removeRoot: true);
            return WinePrefixService.ConfirmsPrefixDeletionOwner(root, item.Id) ? candidate : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static bool Contains(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", FileSystemPathIdentity.Comparison);
    }
}
