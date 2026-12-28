using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Retromind.Views.Shelf;

internal sealed record ShelfSpineTitle(string Label, FormattedText Text)
{
    internal static ShelfSpineTitle Fit(string title, Size space, Typeface typeface)
    {
        const double referenceSize = 24;
        var largest = Math.Min(30, space.Height * referenceSize / Measure("Ag", referenceSize).Height);
        var (label, fontSize) = FitLine(title, space.Width, largest, (line, size) => Measure(line, size).Width);
        return new(label, Measure(label, fontSize));

        FormattedText Measure(string value, double size) => new(value, CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, typeface, size, Brushes.WhiteSmoke) { MaxLineCount = 1 };
    }

    internal static (string Label, double FontSize) FitLine(string title, double width, double largest,
        Func<string, double, double> measureWidth)
    {
        var line = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var minimum = Math.Min(15, largest);
        var measured = measureWidth(line, largest);
        if (measured <= width)
            return (line, largest);

        var fitted = largest * width / measured;
        if (fitted >= minimum)
            return (line, fitted);

        var starts = StringInfo.ParseCombiningCharacters(line);
        var first = 0;
        var last = starts.Length - 1;
        var label = "…";
        while (first < last)
        {
            var count = first + (last - first + 1) / 2;
            var left = (count + 1) / 2;
            var right = count / 2;
            var candidate = line[..starts[left]].TrimEnd() + "…" +
                (right > 0 ? line[starts[starts.Length - right]..].TrimStart() : "");
            if (measureWidth(candidate, minimum) <= width)
            {
                first = count;
                label = candidate;
            }
            else
                last = count - 1;
        }
        return (label, minimum);
    }
}

internal static class ShelfSpineArtwork
{
    private sealed record Bounds(Rect? Source);
    private static readonly ConditionalWeakTable<Bitmap, Bounds> VisibleBounds = new();

    internal static Rect? GetVisibleBounds(Bitmap bitmap) => VisibleBounds.GetValue(bitmap, ReadBounds).Source;

    internal static bool HasVisibleArt(Bitmap bitmap)
    {
        var size = bitmap.PixelSize;
        if (Math.Max(size.Width, size.Height) <= 128)
            return GetVisibleBounds(bitmap) != null;
        var scale = 128d / Math.Max(size.Width, size.Height);
        using var sample = CreateSample(bitmap, scale);
        return ReadBounds(sample).Source != null;
    }

    internal static Bitmap CreateSample(Bitmap bitmap, double scale) => bitmap.CreateScaledBitmap(
        new PixelSize(Math.Max(1, (int)Math.Round(bitmap.PixelSize.Width * scale)),
            Math.Max(1, (int)Math.Round(bitmap.PixelSize.Height * scale))), BitmapInterpolationMode.MediumQuality);

    private static unsafe Bounds ReadBounds(Bitmap bitmap)
    {
        using var pixels = new WriteableBitmap(bitmap.PixelSize, bitmap.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var buffer = pixels.Lock();
        bitmap.CopyPixels(buffer);
        var data = (byte*)buffer.Address;
        var width = buffer.Size.Width;
        var height = buffer.Size.Height;
        var left = width;
        var top = height;
        var right = -1;
        var bottom = -1;
        for (var y = 0; y < height; y++)
        {
            var row = data + y * buffer.RowBytes + 3;
            for (var x = 0; x < width; x++)
            {
                if (row[x * 4] == 0)
                    continue;
                left = Math.Min(x, left);
                right = Math.Max(x, right);
                top = Math.Min(y, top);
                bottom = y;
            }
        }
        if (right < 0)
            return new(null);
        var scaleX = bitmap.Size.Width / width;
        var scaleY = bitmap.Size.Height / height;
        return new(new Rect(left * scaleX, top * scaleY, (right - left + 1) * scaleX, (bottom - top + 1) * scaleY));
    }

    // Work in proportional coordinates before rotating on the projected face.
    internal static Rect Slot(Rect inner, double aspect) =>
        new(-inner.Height / 2, -inner.Width * aspect / 2, inner.Height, inner.Width * aspect);
}

internal sealed record ShelfSpineEdges(bool HasArt, IBrush? Left, IBrush? Right, IBrush? Top, IBrush? Bottom)
{
    private static readonly ConditionalWeakTable<Bitmap, ShelfSpineEdges> Samples = new();

    internal static ShelfSpineEdges For(Bitmap bitmap) => Samples.GetValue(bitmap, Read);

    private static unsafe ShelfSpineEdges Read(Bitmap bitmap)
    {
        var scale = Math.Min(1, 200d / Math.Max(bitmap.PixelSize.Width, bitmap.PixelSize.Height));
        using var sample = scale < 1 ? ShelfSpineArtwork.CreateSample(bitmap, scale) : null;
        var source = sample ?? bitmap;
        using var pixels = new WriteableBitmap(source.PixelSize, source.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var buffer = pixels.Lock();
        source.CopyPixels(buffer);
        var data = (byte*)buffer.Address;
        var width = buffer.Size.Width;
        var height = buffer.Size.Height;
        var hasArt = false;
        for (var y = 0; y < height && !hasArt; y++)
            for (var x = 0; x < width && !hasArt; x++)
                hasArt = data[y * buffer.RowBytes + x * 4 + 3] != 0;
        return hasArt
            ? new(true, SampleEdge(vertical: true, end: false), SampleEdge(vertical: true, end: true),
                SampleEdge(vertical: false, end: false), SampleEdge(vertical: false, end: true))
            : new(false, null, null, null, null);

        IBrush? SampleEdge(bool vertical, bool end)
        {
            var length = vertical ? height : width;
            var breadth = vertical ? width : height;
            var strip = Math.Clamp((breadth + 15) / 16, 1, 4);
            var bins = new Dictionary<int, (int Count, int Red, int Green, int Blue)>();
            var visible = 0;
            var best = (Count: 0, Red: 0, Green: 0, Blue: 0);
            for (var offset = 0; offset < strip; offset++)
            {
                var fixedCoordinate = end ? breadth - 1 - offset : offset;
                for (var position = 0; position < length; position++)
                {
                    var x = vertical ? fixedCoordinate : position;
                    var y = vertical ? position : fixedCoordinate;
                    var pixel = data + y * buffer.RowBytes + x * 4;
                    var alpha = pixel[3];
                    if (alpha < 200)
                        continue;
                    var r = Math.Min(255, pixel[2] * 255 / alpha);
                    var g = Math.Min(255, pixel[1] * 255 / alpha);
                    var b = Math.Min(255, pixel[0] * 255 / alpha);
                    var key = ((r >> 5) << 6) | ((g >> 5) << 3) | (b >> 5);
                    var bin = bins.GetValueOrDefault(key);
                    bin = (bin.Count + 1, bin.Red + r, bin.Green + g, bin.Blue + b);
                    bins[key] = bin;
                    if (bin.Count > best.Count)
                        best = bin;
                    visible++;
                }
            }

            // Transparent or multicolored edges have no representative fill.
            if (visible * 3 < length * strip || best.Count * 5 < visible * 3)
                return null;
            return new SolidColorBrush(Color.FromRgb((byte)(best.Red / best.Count),
                (byte)(best.Green / best.Count), (byte)(best.Blue / best.Count))).ToImmutable();
        }
    }
}
