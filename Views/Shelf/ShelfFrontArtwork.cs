using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Views.Shelf;

internal enum ShelfFrontKind { Original, Wallpaper, Logo, Screenshot, Title }

internal sealed class ShelfFrontArtwork(IImage image, ShelfFrontKind kind, Color fallbackColor,
    AsyncImageHelper.BitmapLease? primary = null, AsyncImageHelper.BitmapLease? secondary = null) : IDisposable
{
    internal IImage Image { get; } = image;
    internal ShelfFrontKind Kind { get; } = kind;
    internal int LeaseCount => (primary == null ? 0 : 1) + (secondary == null ? 0 : 1);
    internal Color Color => Image is Bitmap bitmap ? ShelfPalette.For(bitmap, fallbackColor) : fallbackColor;

    internal static async Task<ShelfFrontArtwork> LoadAsync(MediaItem item, int? width,
        Func<string, int?, bool, CancellationToken, Task<AsyncImageHelper.BitmapLease?>> acquire,
        CancellationToken token)
    {
        AsyncImageHelper.BitmapLease? primary = null;
        AsyncImageHelper.BitmapLease? secondary = null;
        var transient = item.HasTransientAssetPreviews;
        try
        {
            var color = ShelfPalette.ForId(item.Id);
            primary = await Load(item.PrimaryCoverPath, AssetType.Cover);
            token.ThrowIfCancellationRequested();
            if (primary != null)
                return Transfer(primary.Bitmap, ShelfFrontKind.Original, color);

            primary = await Load(item.PrimaryWallpaperPath, AssetType.Wallpaper);
            token.ThrowIfCancellationRequested();
            if (primary != null)
            {
                secondary = await Load(item.PrimaryLogoPath, AssetType.Logo);
                token.ThrowIfCancellationRequested();
                return Compose(ShelfFrontKind.Wallpaper, color);
            }

            primary = await Load(item.PrimaryLogoPath, AssetType.Logo);
            token.ThrowIfCancellationRequested();
            if (primary != null)
                return Compose(ShelfFrontKind.Logo, color);

            primary = await Load(item.PrimaryScreenshotPath, AssetType.Screenshot);
            token.ThrowIfCancellationRequested();
            return Compose(primary != null ? ShelfFrontKind.Screenshot : ShelfFrontKind.Title, color);
        }
        finally
        {
            primary?.Dispose();
            secondary?.Dispose();
        }

        async Task<AsyncImageHelper.BitmapLease?> Load(string? preferredPath, AssetType type)
        {
            var stagedPrimary = item.Assets.FirstOrDefault(asset => asset.Type == type && asset.HasTransientPreview &&
                asset.RelativePath == item.GetPrimaryAssetPath(type));
            if (stagedPrimary != null)
                preferredPath = stagedPrimary.AbsolutePath;
            var preferred = await LoadLocal(preferredPath, stagedPrimary != null);
            if (preferred != null || transient || item.Assets.Count == 0)
                return preferred;

            token.ThrowIfCancellationRequested();
            var alternatives = item.Assets.Where(asset => asset.Type == type)
                .Select(asset => (Path: asset.AbsolutePath, Transient: asset.HasTransientPreview))
                .Where(candidate => candidate.Path.Length != 0 && !string.Equals(candidate.Path, preferredPath, StringComparison.Ordinal))
                .DistinctBy(candidate => candidate.Path, StringComparer.Ordinal)
                .ToArray();
            foreach (var (path, staged) in alternatives)
            {
                if (await LoadLocal(path, staged) is { } alternative)
                    return alternative;
            }
            return null;
        }

        Task<AsyncImageHelper.BitmapLease?> LoadLocal(string? path, bool staged = false) =>
            !string.IsNullOrEmpty(path) && System.IO.Path.IsPathFullyQualified(path)
                ? acquire(path, width, transient || staged, token)
                : Task.FromResult<AsyncImageHelper.BitmapLease?>(null);

        ShelfFrontArtwork Compose(ShelfFrontKind source, Color color)
        {
            if (primary is { } pixels)
                color = ShelfPalette.For(pixels.Bitmap, color);
            return Transfer(DrawCover(item.Title, source, color, primary?.Bitmap, secondary?.Bitmap), source, color);
        }

        ShelfFrontArtwork Transfer(IImage image, ShelfFrontKind source, Color color)
        {
            var result = new ShelfFrontArtwork(image, source, color, primary, secondary);
            primary = secondary = null;
            return result;
        }
    }

    private static IImage DrawCover(string title, ShelfFrontKind kind, Color color, Bitmap? primary, Bitmap? secondary)
    {
        var paper = new Rect(0, 0, 300, 410);
        var ink = ShelfPalette.Tint(color, .45);
        var border = ShelfPalette.Tint(color, 1.65);
        var background = new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft,
            EndPoint = RelativePoint.BottomRight,
            GradientStops = [new(color, 0), new(ink, 1)]
        }.ToImmutable();
        var fields = new Pen(new SolidColorBrush(Color.FromArgb(74, border.R, border.G, border.B)), 1.3);
        var logo = kind == ShelfFrontKind.Logo ? primary : secondary;
        var text = logo == null ? ShelfDrawing.Text(title, kind == ShelfFrontKind.Title ? 34 : 26, 236, 100) : null;
        return new ShelfComposedImage(paper.Size, dc =>
        {
            dc.FillRectangle(background, paper);
            dc.DrawRectangle(null, fields, paper.Deflate(13));
            dc.DrawLine(fields, new(29, 42), new(97, 42));
            dc.DrawLine(fields, new(203, 368), new(271, 368));
            if (kind == ShelfFrontKind.Wallpaper && primary != null)
            {
                var fit = ShelfDrawing.Fit(primary.Size, new(0, 46, paper.Width, 239));
                dc.DrawImage(primary, new Rect(primary.Size), fit);
            }
            else if (kind == ShelfFrontKind.Screenshot && primary != null)
            {
                var fit = ShelfDrawing.Fit(primary.Size, new(23, 58, 254, 184));
                dc.DrawImage(primary, new Rect(primary.Size), fit);
                dc.DrawRectangle(null, fields, fit.Inflate(2));
            }
            if (logo != null)
            {
                var slot = kind == ShelfFrontKind.Logo ? new Rect(27, 107, 246, 195) : new Rect(30, 278, 240, 74);
                dc.DrawImage(logo, new Rect(logo.Size), ShelfDrawing.Fit(logo.Size, slot));
            }
            else if (text != null)
                dc.DrawText(text, new(32, kind == ShelfFrontKind.Title ? 172 : 282));
        });
    }

    public void Dispose()
    {
        primary?.Dispose();
        secondary?.Dispose();
    }
}

internal static class ShelfPalette
{
    private static readonly Color[] Colors =
    [
        Color.Parse("#416756"), Color.Parse("#3C5678"), Color.Parse("#6D494B"), Color.Parse("#796343"),
        Color.Parse("#56527C"), Color.Parse("#406373"), Color.Parse("#6D4B65"), Color.Parse("#546045")
    ];
    private sealed record Sample(Color? Color);
    private static readonly ConditionalWeakTable<Bitmap, Sample> Samples = new();

    internal static Color ForId(string id)
    {
        var hash = 2166136261u;
        foreach (var character in id)
            hash = unchecked((hash ^ character) * 16777619u);
        return Colors[hash % (uint)Colors.Length];
    }

    internal static Color For(Bitmap bitmap, Color fallback) =>
        Samples.GetValue(bitmap, static bitmap => new(SampleColor(bitmap))).Color ?? fallback;

    internal static Color Tint(Color color, double factor)
    {
        return Color.FromRgb(Channel(color.R), Channel(color.G), Channel(color.B));
        byte Channel(byte value) => (byte)Math.Clamp(Math.Round(value * factor), 0, 255);
    }

    private static unsafe Color? SampleColor(Bitmap bitmap)
    {
        const int edge = 8;
        try
        {
            using var scaled = bitmap.CreateScaledBitmap(new PixelSize(edge, edge), BitmapInterpolationMode.MediumQuality);
            using var pixels = new WriteableBitmap(scaled.PixelSize, scaled.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var buffer = pixels.Lock();
            scaled.CopyPixels(buffer);
            var data = (byte*)buffer.Address;
            double red = 0, green = 0, blue = 0, total = 0;
            for (var y = 0; y < edge; y++)
            {
                for (var x = 0; x < edge; x++)
                {
                    var color = data + y * buffer.RowBytes + x * 4;
                    if (color[3] < 128) continue;
                    var maximum = Math.Max(color[0], Math.Max(color[1], color[2]));
                    var minimum = Math.Min(color[0], Math.Min(color[1], color[2]));
                    var weight = 1 + (maximum - minimum) / 40d;
                    red += color[2] * weight; green += color[1] * weight; blue += color[0] * weight;
                    total += maximum * weight;
                }
            }
            if (total <= 0) return null;
            // Keep the color in a mid-dark range so white lettering stays legible.
            return Color.FromRgb(Channel(red), Channel(green), Channel(blue));

            byte Channel(double value) => (byte)(29 + 60 * value / total);
        }
        catch (NotSupportedException) { return null; }
    }
}
