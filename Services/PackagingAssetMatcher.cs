using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services;

internal sealed record PackagingAssetFile(string Path, string Prefix, AssetType FolderType, AssetType NamedType, uint Number)
{
    internal bool HasTypeConflict => FolderType != NamedType;
}

internal static class PackagingAssetMatcher
{
    internal static readonly AssetType[] Types = [AssetType.Box3D, AssetType.CoverSpine, AssetType.CoverBack];
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".ico", ".avif", ".heif", ".heic", ".wbmp"
    };

    internal static PackagingAssetFile? ReadFile(string path, AssetType folderType)
    {
        var name = Path.GetFileName(path);
        if (IsTemporary(name) || !ImageExtensions.Contains(Path.GetExtension(name)))
            return null;

        var match = FileManagementService.AssetRegex.Match(name);
        if (!match.Success || !Enum.TryParse<AssetType>(match.Groups[2].Value, true, out var namedType) ||
            !uint.TryParse(match.Groups[3].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return null;
        return new(path, match.Groups[1].Value, folderType, namedType, number);
    }

    internal static bool IsTemporary(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith('.') || name.EndsWith('~') || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".part", StringComparison.OrdinalIgnoreCase);
    }

    internal static ILookup<string, T> Index<T>(IEnumerable<T> items, Func<T, string> prefix) =>
        items.ToLookup(prefix, StringComparer.OrdinalIgnoreCase);

    internal static bool IsSafeFile(string file)
    {
        var attributes = File.GetAttributes(file);
        return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
               (!OperatingSystem.IsLinux() || LinuxFileSystemHelper.IsRegularFile(file));
    }

    internal static HashSet<string> ResolveReferences(string dataRoot, IEnumerable<string> paths, CancellationToken token)
    {
        var references = new HashSet<string>(FileSystemPathIdentity.Comparer);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (AppPaths.TryResolveDataPathInsideRoot(path, dataRoot, out var resolved))
                references.Add(resolved);
        }
        return references;
    }
}

// One index for the full input tree and all import candidates, grouped by the folder actually in use.
internal sealed class PackagingAssetScanScope(
    ILookup<string, (string Folder, string Prefix)> folders, HashSet<string> references)
{
    private readonly Dictionary<string, ILookup<string, (string Folder, string Prefix)>> _prefixes =
        new(FileSystemPathIdentity.Comparer);

    internal bool CanAssign(string folder, PackagingAssetFile file)
    {
        if (file.HasTypeConflict || references.Contains(file.Path))
            return false;

        if (!_prefixes.TryGetValue(folder, out var prefixes))
            _prefixes[folder] = prefixes = PackagingAssetMatcher.Index(folders[folder], entry => entry.Prefix);

        return prefixes[file.Prefix].Take(2).Count() == 1;
    }
}
