using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Retromind.Helpers;

internal static class LinuxSkiaPngDecoder
{
    internal const int CoverWidth = 300;
    internal static bool IsAvailable { get; private set; }

    internal static void Configure(AppBuilder builder)
    {
        IsAvailable = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
                      builder.RenderingSubsystemName == "Skia";
    }

    // The caller has validated both image sizes and retains ownership of the codec and stream.
    internal static Bitmap? TryDecodeHalf(SKCodec codec, SKImageInfo source, CancellationToken token)
    {
        if (codec.EncodedFormat != SKEncodedImageFormat.Png || source.Width != 2 * CoverWidth)
            return null;

        // Match Avalonia's height calculation, including cases rounded down by floating-point arithmetic.
        var outputHeight = (int)((double)source.Height / source.Width * CoverWidth);
        if (source.Height != 2 * outputHeight)
            return null;

        var decodedSize = codec.GetScaledDimensions(0.5f);
        if (decodedSize.Width != source.Width || decodedSize.Height != source.Height)
            return null;

        var decodedInfo = new SKImageInfo(decodedSize.Width, decodedSize.Height);
        var outputInfo = new SKImageInfo(CoverWidth, outputHeight);
        SKBitmap? scaled = null;
        try
        {
            token.ThrowIfCancellationRequested();
            using (var decoded = new SKBitmap(decodedInfo))
            {
                var status = codec.GetPixels(decodedInfo, decoded.GetPixels());
                token.ThrowIfCancellationRequested();
                // Avalonia owns the policy for incomplete or invalid decodes.
                if (status != SKCodecResult.Success)
                    return null;

                scaled = decoded.Resize(outputInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Nearest));
            }

            token.ThrowIfCancellationRequested();
            if (scaled == null ||
                scaled.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888) ||
                scaled.AlphaType is not (SKAlphaType.Premul or SKAlphaType.Opaque))
                return null;

            var format = scaled.ColorType == SKColorType.Bgra8888 ? PixelFormat.Bgra8888 : PixelFormat.Rgba8888;
            var alpha = scaled.AlphaType == SKAlphaType.Opaque ? AlphaFormat.Opaque : AlphaFormat.Premul;
            // The immutable Avalonia bitmap copies these pixels before the Skia raster is released.
            return new Bitmap(format, alpha, scaled.GetPixels(), new PixelSize(CoverWidth, outputHeight),
                new Vector(96, 96), scaled.RowBytes);
        }
        finally
        {
            scaled?.Dispose();
        }
    }
}
