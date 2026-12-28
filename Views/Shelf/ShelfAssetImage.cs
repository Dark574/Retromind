using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Views.Shelf;

internal static class ShelfAssetImage
{
    internal static async Task<AsyncImageHelper.BitmapLease?> LoadAsync(MediaItem item, AssetType type, string? fixturePath,
        int? width, Func<string, int?, bool, CancellationToken, Task<AsyncImageHelper.BitmapLease?>> acquire,
        CancellationToken token, string? preferredPath = null, Func<Bitmap, bool>? isUsable = null,
        Action<string>? loaded = null)
    {
        var candidates = Candidates(item, type, fixturePath);
        if (preferredPath != null)
            candidates = candidates.OrderByDescending(candidate => candidate.Path == preferredPath);
        foreach (var (path, transient) in candidates)
        {
            token.ThrowIfCancellationRequested();
            var lease = await acquire(path, width, transient, token);
            if (lease == null)
                continue;
            try
            {
                if (!token.IsCancellationRequested && (isUsable == null || isUsable(lease.Bitmap)))
                {
                    loaded?.Invoke(path);
                    var result = lease;
                    lease = null;
                    return result;
                }
            }
            finally { lease?.Dispose(); }
        }
        token.ThrowIfCancellationRequested();
        return null;
    }

    private static IEnumerable<(string Path, bool Transient)> Candidates(MediaItem item, AssetType type, string? fixturePath)
    {
        // Capture the collection and active assignment on the UI thread before decoding.
        var active = item.GetPrimaryAssetPath(type);
        var assets = item.Assets.Where(asset => asset.Type == type).ToArray();
        if (assets.Length == 0)
            return Path.IsPathFullyQualified(fixturePath ?? "") ? [(fixturePath!, false)] : [];

        var first = Array.FindIndex(assets, asset => string.Equals(asset.RelativePath, active, StringComparison.Ordinal));
        var paths = new List<(string, bool)>(assets.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (first >= 0)
            Add(assets[first]);
        foreach (var asset in assets)
            Add(asset);
        return paths;

        void Add(MediaAsset asset)
        {
            var path = asset.AbsolutePath;
            if (Path.IsPathFullyQualified(path) && seen.Add(path))
                paths.Add((path, asset.HasTransientPreview));
        }
    }
}
