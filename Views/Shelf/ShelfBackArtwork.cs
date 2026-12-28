using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Views.Shelf;

internal sealed class ShelfBackArtwork(AsyncImageHelper.BitmapLease? original, AsyncImageHelper.BitmapLease? logo,
    IReadOnlyList<AsyncImageHelper.BitmapLease> screenshots) : IDisposable
{
    internal int LeaseCount => (original == null ? 0 : 1) + (logo == null ? 0 : 1) + screenshots.Count;

    internal IImage Create(MediaItem item, Color color) =>
        (IImage?)original?.Bitmap ?? ShelfDrawing.DrawBack(item, color, logo?.Bitmap, screenshots.Select(s => (IImage)s.Bitmap).ToArray());

    internal static async Task<ShelfBackArtwork> LoadAsync(MediaItem item, string? originalPath,
        Func<string, int?, bool, CancellationToken, Task<AsyncImageHelper.BitmapLease?>> acquire, CancellationToken token)
    {
        AsyncImageHelper.BitmapLease? original = null;
        AsyncImageHelper.BitmapLease? logo = null;
        var screenshots = new List<AsyncImageHelper.BitmapLease>(2);
        var transferred = false;
        try
        {
            original = await ShelfAssetImage.LoadAsync(item, AssetType.CoverBack, originalPath, null, acquire, token);
            token.ThrowIfCancellationRequested();
            if (original == null)
            {
                logo = await Load(item.PrimaryLogoPath, 400);
                token.ThrowIfCancellationRequested();
                var candidates = ScreenshotPaths(item).Distinct(StringComparer.Ordinal).ToArray();
                foreach (var path in candidates)
                {
                    if (await Load(path, 700) is { } screenshot)
                        screenshots.Add(screenshot);
                    token.ThrowIfCancellationRequested();
                    if (screenshots.Count == 2) break;
                }
            }

            var result = new ShelfBackArtwork(original, logo, screenshots);
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred)
            {
                original?.Dispose();
                logo?.Dispose();
                foreach (var screenshot in screenshots) screenshot.Dispose();
            }
        }

        Task<AsyncImageHelper.BitmapLease?> Load(string? path, int? width) =>
            path != null && Path.IsPathFullyQualified(path)
                ? acquire(path, width, item.HasTransientAssetPreviews, token)
                : Task.FromResult<AsyncImageHelper.BitmapLease?>(null);
    }

    private static IEnumerable<string> ScreenshotPaths(MediaItem item)
    {
        var primary = item.PrimaryScreenshotPath;
        if (primary != null) yield return primary;
        // Bound alternate sources even when a library contains many unreadable screenshots.
        foreach (var asset in item.Assets.Where(asset => asset.Type == AssetType.Screenshot).Take(4))
        {
            var path = AppPaths.ResolveDataPathInsideRootOrEmpty(asset.RelativePath);
            if (path.Length != 0 && path != primary)
                yield return path;
        }
    }

    public void Dispose()
    {
        original?.Dispose();
        logo?.Dispose();
        foreach (var screenshot in screenshots) screenshot.Dispose();
    }
}
