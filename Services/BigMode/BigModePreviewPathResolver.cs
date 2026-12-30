using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.BigMode;

/// <summary>Resolves the main preview for one session. All calls belong to the selection owner.</summary>
internal sealed class BigModePreviewPathResolver
{
    private static readonly string[] VideoExtensionOrder =
    [
        ".mp4",
        ".mkv",
        ".avi",
        ".mov",
        ".wmv",
        ".webm",
        ".m4v",
        ".mpg",
        ".mpeg"
    ];

    // Cache limits (soft caps) to avoid unbounded growth in very large libraries.
    private const int MaxItemVideoCacheEntries = 10_000;
    private const int MaxNodeVideoCacheEntries = 2_000;

    private readonly Dictionary<string, string> _items = new();
    private readonly Dictionary<string, string> _nodes = new();
    private bool _selectionResolved;
    private MediaItem? _selectionItem;
    private MediaNode? _selectionNode;
    private bool _selectionIsMedia;
    private string? _selectionPath;

    // Counts/provides file probes in deterministic pipeline tests; production uses the filesystem.
    internal Func<string, bool>? FileExistsOverride { get; set; }
    private bool Exists(string path) => (FileExistsOverride ?? File.Exists)(path);

    internal void InvalidateSelection() => _selectionResolved = false;
    internal void Invalidate(MediaItem item)
    {
        _items.Remove(item.Id);
        if (_selectionItem?.Id == item.Id) InvalidateSelection();
    }

    internal void Invalidate(MediaNode node)
    {
        _nodes.Remove(node.Id);
        if (_selectionNode?.Id == node.Id) InvalidateSelection();
    }

    internal void ClearItems()
    {
        _items.Clear();
        if (_selectionIsMedia) InvalidateSelection();
    }

    internal void ClearPaths()
    {
        InvalidateSelection();
        _items.Clear();
        _nodes.Clear();
    }

    // Navigation and presentation can share even a miss. At playback boundaries,
    // recheck the selected sources in priority order, leaving other entries warm.
    internal string? Resolve(MediaItem? item, MediaNode? node, bool isMedia, bool refresh = false)
    {
        if (!refresh && _selectionResolved && ReferenceEquals(item, _selectionItem) &&
            ReferenceEquals(node, _selectionNode) && isMedia == _selectionIsMedia)
            return _selectionPath;

        _selectionItem = item;
        _selectionNode = node;
        _selectionIsMedia = isMedia;
        _selectionPath = isMedia ? ResolveItem(item, node, refresh) : ResolveNode(node, refresh);
        _selectionResolved = true;
        return _selectionPath;
    }

    private string? ResolveItem(MediaItem? item, MediaNode? node, bool refresh)
    {
        if (item == null) return null;

        var found = _items.TryGetValue(item.Id, out var cached);
        if (found && !refresh)
            return cached;
        if (!found && _items.Count > MaxItemVideoCacheEntries)
            _items.Clear();

        var videoPath = ExistingAsset(item.GetPrimaryAssetPath(AssetType.Video));
        var isLaunchFile = false;
        videoPath ??= FindLocalVideo(item.GetPrimaryLaunchPath(), out isLaunchFile);
        if (videoPath != null && !isLaunchFile)
        {
            _items[item.Id] = videoPath;
            return videoPath;
        }

        // Neither the launch file itself nor a category fallback belongs in this cache.
        if (found) _items.Remove(item.Id);
        if (videoPath != null) return videoPath;
        return node != null && node.IsFallbackEnabled(AssetType.Video) ? ResolveNode(node, refresh) : null;
    }

    private string? FindLocalVideo(string? primary, out bool isLaunchFile)
    {
        isLaunchFile = false;
        if (string.IsNullOrWhiteSpace(primary) || !Path.IsPathRooted(primary) || !Exists(primary))
            return null;

        try
        {
            if (VideoExtensionOrder.Contains(Path.GetExtension(primary), StringComparer.OrdinalIgnoreCase))
            {
                isLaunchFile = true;
                return primary;
            }

            var dir = Path.GetDirectoryName(primary);
            if (dir == null) return null;
            var name = Path.GetFileNameWithoutExtension(primary);
            foreach (var ext in VideoExtensionOrder)
            {
                var candidate = Path.Combine(dir, name + ext);
                if (Exists(candidate))
                    return candidate;
            }
        }
        catch
        {
            // Best effort: an unusable launch path must not prevent category fallback.
        }
        return null;
    }

    private string? ResolveNode(MediaNode? node, bool refresh)
    {
        if (node == null) return null;

        var found = _nodes.TryGetValue(node.Id, out var cached);
        if (found && !refresh)
            return cached;
        if (!found && _nodes.Count > MaxNodeVideoCacheEntries)
            _nodes.Clear();

        var videoPath = ExistingAsset(node.GetPrimaryAssetPath(AssetType.Video));
        if (videoPath != null)
            _nodes[node.Id] = videoPath;
        else if (found)
            _nodes.Remove(node.Id);
        return videoPath;
    }

    private string? ExistingAsset(string? relativePath)
    {
        if (string.IsNullOrEmpty(relativePath)) return null;
        var candidate = AppPaths.ResolveDataPathInsideRootOrEmpty(relativePath);
        return !string.IsNullOrWhiteSpace(candidate) && Exists(candidate) ? candidate : null;
    }
}
