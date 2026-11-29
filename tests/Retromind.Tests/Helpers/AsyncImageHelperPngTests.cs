using System.Buffers.Binary;
using System.Collections;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Retromind.Helpers;
using Retromind.Tests.TestInfrastructure;
using SkiaSharp;

namespace Retromind.Tests.Helpers;

public sealed partial class AsyncImageHelperTests
{
    [Theory]
    [InlineData(2, 600, 20, true)]  // RGB, sharp edges and fine stripes
    [InlineData(6, 600, 20, true)]  // RGBA, including transparent and partly transparent pixels
    [InlineData(0, 600, 20, true)]  // grayscale
    [InlineData(4, 600, 20, true)]  // grayscale with alpha
    [InlineData(3, 600, 20, true)]  // palette with tRNS
    [InlineData(6, 600, 21, false)] // odd height
    [InlineData(6, 601, 20, false)] // adjacent width
    public async Task LocalCoverPng_MatchesAvalonia(int colorType, int width, int height, bool exactHalf)
    {
        using var temp = new TemporaryDirectory();
        var path = temp.GetPath("cover.jpg"); // Eligibility follows the codec.
        var input = CoverPng(width, height, colorType);
        await File.WriteAllBytesAsync(path, input);

        using var cover = await AsyncImageHelper.LoadBitmapAsync(path, 300, false, default);
        using var reference = await AsyncImageHelper.LoadBitmapAsync(path, 300, true, default);
        var pixels = AssertPixelParity(reference!, cover!);
        if (colorType is 3 or 4 or 6)
        {
            var hasPartialAlpha = false;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                byte alpha = pixels[i + 3];
                hasPartialAlpha |= alpha is > 0 and < 255;
                Assert.True(pixels[i] <= alpha && pixels[i + 1] <= alpha && pixels[i + 2] <= alpha);
            }
            Assert.True(hasPartialAlpha);
        }

        if (LinuxSkiaPngDecoder.IsAvailable)
        {
            using var stream = new MemoryStream(input);
            using var codec = SKCodec.Create(stream);
            using var optimized = LinuxSkiaPngDecoder.TryDecodeHalf(codec, codec.Info, default);
            if (exactHalf)
                AssertPixelParity(reference!, optimized!);
            else
                Assert.Null(optimized);
        }
    }

    [Fact]
    public async Task LocalJpegWithPngExtension_UsesTheOriginalPath()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.GetPath("jpeg.png");
        using var image = new SKBitmap(600, 20);
        image.Erase(SKColors.OrangeRed);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        var input = encoded.ToArray();
        await File.WriteAllBytesAsync(path, input);

        using var stream = new MemoryStream(input);
        using var codec = SKCodec.Create(stream);
        using var optimized = LinuxSkiaPngDecoder.TryDecodeHalf(codec, codec.Info, default);
        Assert.Null(optimized);
        using var cover = await AsyncImageHelper.LoadBitmapAsync(path, 300, false, default);
        using var reference = await AsyncImageHelper.LoadBitmapAsync(path, 300, true, default);
        AssertPixelParity(reference!, cover!);
    }

    [Fact]
    public async Task PartialLocalCover_RewindsForAvaloniasIncompleteInputPolicy()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.GetPath("partial.png");
        var input = CoverPng(600, 20, 6);
        Array.Resize(ref input, input.Length / 2);
        await File.WriteAllBytesAsync(path, input);

        using var stream = new MemoryStream(input);
        using var codec = SKCodec.Create(stream);
        using var rejected = LinuxSkiaPngDecoder.TryDecodeHalf(codec, codec.Info, default);
        Assert.Null(rejected);
        using var reference = await AsyncImageHelper.LoadBitmapAsync(path, 300, true, default);
        using var cover = await AsyncImageHelper.LoadBitmapAsync(path, 300, false, default);
        AssertPixelParity(reference!, cover!);
        using var reopened = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(input.Length, reopened.Length);
    }

    [Fact]
    public async Task InvalidLocalCover_UsesTheExistingErrorsAndReleasesTheFile()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.GetPath("invalid.png");
        var errors = new RecordingErrorService();
        await File.WriteAllBytesAsync(path, "not an image"u8.ToArray());
        Assert.Null(await AsyncImageHelper.LoadBitmapAsync(path, 300, false, default, errorService: errors));
        Assert.Single(errors.Reports);

        path = temp.GetPath("oversized.png");
        await File.WriteAllBytesAsync(path, PngWithDimensions(600, 16_386));
        var sizeErrors = new RecordingErrorService();
        Assert.Null(await AsyncImageHelper.LoadBitmapAsync(path, 300, false, default, errorService: sizeErrors));
        AssertLimitReport(sizeErrors, "Image.DimensionsExceeded");
        using var reopened = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.True(reopened.Length > 0);
    }

    [Fact]
    public void CanceledPixelRead_DoesNotEnterFallback()
    {
        var input = CoverPng(600, 20, 6);
        Array.Resize(ref input, input.Length / 2);
        using var token = new CancellationTokenSource();
        using var stream = new CancellationStream(input, token);
        Assert.Throws<OperationCanceledException>(() => DecodeCover(stream, token.Token));
        Assert.True(token.IsCancellationRequested);
        Assert.Equal(0, stream.RewindsAfterCancellation);
    }

    [Fact]
    public void CanceledFallbackRewind_DoesNotStartAnotherDecode()
    {
        var input = CoverPng(601, 20, 6);
        // Count Skia's own rewinds during the same metadata read on this runtime.
        using var header = new CancellationStream(input, token: null);
        header.Position = 0;
        using (var native = new SKManagedStream(header, disposeManagedStream: false))
        using (var codec = SKCodec.Create(native))
            _ = codec.Info;

        using var token = new CancellationTokenSource();
        using var stream = new CancellationStream(input, token, cancelAtRewind: header.Rewinds + 1);
        Assert.Throws<OperationCanceledException>(() => DecodeCover(stream, token.Token));
        Assert.Equal(header.Rewinds + 1, stream.Rewinds);
        Assert.Equal(0, stream.ReadsAfterCancellation);
    }

    [Fact]
    public async Task LocalPngSharedLoad_OneCanceledWaiterLeavesAnIndependentLease()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.GetPath("shared-cover.png");
        await File.WriteAllBytesAsync(path, CoverPng(600, 20, 6));
        using var token = new CancellationTokenSource();
        try
        {
            Task<AsyncImageHelper.BitmapLease?> second;
            using (await HoldDesktopDecoders())
            {
                var first = AsyncImageHelper.AcquireBitmapAsync(path, 300, false, token.Token);
                second = AsyncImageHelper.AcquireBitmapAsync(path, 300, false, default);
                token.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
                Assert.False(second.IsCompleted);
            }

            using var survivor = await second.WaitAsync(TestTimeout);
            using var cached = await AsyncImageHelper.AcquireBitmapAsync(path, 300, false, default).WaitAsync(TestTimeout);
            Assert.Same(survivor!.Bitmap, cached!.Bitmap);
            AsyncImageHelper.InvalidateCache(path);
            cached.Dispose();
            using var output = new MemoryStream();
            survivor.Bitmap.Save(output, new PngBitmapEncoderOptions());
            Assert.True(output.Length > 0);
            survivor.Dispose();
            AssertBitmapDisposed(survivor.Bitmap);
        }
        finally { AsyncImageHelper.InvalidateCache(path); }
    }

    [Fact]
    public async Task InvalidatePendingLocalPng_PublishesOnlyTheReplacement()
    {
        // Linux can atomically replace the file while the old open handle retains its inode.
        if (!OperatingSystem.IsLinux())
            return;

        using var temp = new TemporaryDirectory();
        var path = temp.GetPath("cover.png");
        var replacement = temp.GetPath("replacement.png");
        await File.WriteAllBytesAsync(path, CoverPng(600, 20, 6));
        await File.WriteAllBytesAsync(replacement, CoverPng(600, 24, 6));
        try
        {
            Task<AsyncImageHelper.BitmapLease?> first, second;
            using (await HoldDesktopDecoders())
            {
                first = AsyncImageHelper.AcquireBitmapAsync(path, 300, false, default);
                using var timeout = new CancellationTokenSource(TestTimeout);
                while (!IsOpenForReading(path))
                    await Task.Delay(5, timeout.Token);

                File.Move(replacement, path, overwrite: true);
                AsyncImageHelper.InvalidateCache(path);
                second = AsyncImageHelper.AcquireBitmapAsync(path, 300, false, default);
                Assert.False(second.IsCompleted);
            }

            using var old = await first.WaitAsync(TestTimeout);
            using var current = await second.WaitAsync(TestTimeout);
            Assert.Equal(new PixelSize(300, 10), old!.Bitmap.PixelSize);
            Assert.Equal(new PixelSize(300, 12), current!.Bitmap.PixelSize);
            using var fromCache = await AsyncImageHelper.AcquireBitmapAsync(path, 300, false, default);
            Assert.Same(current.Bitmap, fromCache!.Bitmap);
            old.Dispose();
            AssertBitmapDisposed(old.Bitmap);
        }
        finally { AsyncImageHelper.InvalidateCache(path); }
    }

    [Fact]
    public async Task RebindingLocalPng_AbaKeepsTheCurrentBitmapAndReleasesItsLease()
    {
        using var temp = new TemporaryDirectory();
        var a = temp.GetPath("a.png");
        var b = temp.GetPath("b.png");
        await File.WriteAllBytesAsync(a, CoverPng(600, 20, 6));
        await File.WriteAllBytesAsync(b, CoverPng(600, 24, 6));

        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            var image = new Image();
            AsyncImageHelper.SetDecodeWidth(image, 300);
            try
            {
                AsyncImageHelper.SetUrl(image, a);
                WaitForImage(dispatcher, () => AsyncImageHelper.GetIsLoaded(image));
                var first = Assert.IsType<Bitmap>(image.Source);
                using (HoldDesktopDecoders().GetAwaiter().GetResult())
                {
                    AsyncImageHelper.SetUrl(image, b);
                    WaitForImage(dispatcher, () => HasPendingCover(b));
                    AsyncImageHelper.SetUrl(image, a);
                }

                WaitForImage(dispatcher, () => AsyncImageHelper.GetIsLoaded(image) && !HasPendingCover(b));
                Assert.Same(first, image.Source);
                AsyncImageHelper.InvalidateCache(a);
                AsyncImageHelper.SetUrl(image, null);
                AssertBitmapDisposed(first);
            }
            finally
            {
                AsyncImageHelper.SetUrl(image, null);
                AsyncImageHelper.InvalidateCache(a);
                AsyncImageHelper.InvalidateCache(b);
            }
        }).WaitAsync(TestTimeout + TestTimeout);
    }

    private static byte[] AssertPixelParity(Bitmap expected, Bitmap actual)
    {
        Assert.NotNull(expected);
        Assert.NotNull(actual);
        Assert.Equal(expected.PixelSize, actual.PixelSize);
        Assert.Equal(expected.Dpi, actual.Dpi);
        Assert.Equal(expected.Format, actual.Format);
        var pixels = CopyPixels(actual);
        Assert.Equal(CopyPixels(expected), pixels);
        return pixels;

        static byte[] CopyPixels(Bitmap bitmap)
        {
            var size = bitmap.PixelSize;
            var bytes = new byte[size.Width * size.Height * 4];
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try { bitmap.CopyPixels(new PixelRect(size), pin.AddrOfPinnedObject(), bytes.Length, size.Width * 4); }
            finally { pin.Free(); }
            return bytes;
        }
    }

    private static Bitmap DecodeCover(Stream stream, CancellationToken token) =>
        typeof(AsyncImageHelper).GetMethod("DecodeBitmap", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<Stream, int?, bool, CancellationToken, Bitmap>>()(stream, 300, true, token);

    private static async Task<IDisposable> HoldDesktopDecoders()
    {
        var gate = (SemaphoreSlim)typeof(AsyncImageHelper).GetField(
            "DesktopDecodeGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var held = 0;
        try
        {
            while (held < 4)
            {
                if (!await gate.WaitAsync(TestTimeout).ConfigureAwait(false))
                    throw new TimeoutException("Desktop decoder gate did not become idle.");
                held++;
            }
            return new HeldDecoders(gate);
        }
        catch
        {
            if (held > 0) gate.Release(held);
            throw;
        }
    }

    private sealed class HeldDecoders(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release(4);
    }

    private static bool HasPendingCover(string path)
    {
        const BindingFlags fields = BindingFlags.Static | BindingFlags.NonPublic;
        var cacheLock = typeof(AsyncImageHelper).GetField("CacheLock", fields)!.GetValue(null)!;
        var shared = (IDictionary)typeof(AsyncImageHelper).GetField("SharedLoads", fields)!.GetValue(null)!;
        lock (cacheLock) return shared.Contains(path + "_300");
    }

    private static bool IsOpenForReading(string path)
    {
        try { using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (IOException) { return true; }
        return false;
    }

    private static void WaitForImage(Dispatcher dispatcher, Func<bool> completed)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (!completed())
        {
            if (timer.Elapsed > TestTimeout) throw new TimeoutException("Image operation did not settle.");
            dispatcher.RunJobs();
            Thread.Sleep(1);
        }
    }

    private sealed class CancellationStream(byte[] bytes, CancellationTokenSource? token, int? cancelAtRewind = null)
        : MemoryStream(bytes)
    {
        public int Rewinds { get; private set; }
        public int RewindsAfterCancellation { get; private set; }
        public int ReadsAfterCancellation { get; private set; }

        public override long Position
        {
            get => base.Position;
            set
            {
                base.Position = value;
                if (value != 0) return;
                if (token?.IsCancellationRequested == true) RewindsAfterCancellation++;
                if (++Rewinds == cancelAtRewind) token?.Cancel();
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            ObserveRead();
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = base.Read(buffer);
            ObserveRead();
            return read;
        }

        private void ObserveRead()
        {
            if (token?.IsCancellationRequested == true)
                ReadsAfterCancellation++;
            if (cancelAtRewind == null && Position >= 4_096)
                token?.Cancel();
        }
    }

    private static byte[] CoverPng(int width, int height, int colorType)
    {
        using var png = new MemoryStream();
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        header[9] = (byte)colorType;
        WritePngChunk(png, "IHDR"u8, header);
        if (colorType == 3)
        {
            WritePngChunk(png, "PLTE"u8, new byte[] { 255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255 });
            WritePngChunk(png, "tRNS"u8, new byte[] { 0, 1, 127, 255 });
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.NoCompression, leaveOpen: true))
        {
            var channels = colorType switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
            var scan = new byte[1 + width * channels];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var at = 1 + x * channels;
                    var stripe = (byte)(x < width / 2 ? x % 2 * 255 : 255 - x % 3 * 127);
                    var alpha = (byte)((x + 13 * y) % 256);
                    scan[at] = colorType == 3 ? (byte)((x + y) % 4) : stripe;
                    if (colorType is 2 or 6)
                    {
                        scan[at + 1] = (byte)(x + 17 * y);
                        scan[at + 2] = (byte)(x * 11 - y * 31);
                    }
                    if (colorType is 4 or 6)
                        scan[at + channels - 1] = alpha;
                }
                zlib.Write(scan);
            }
        }
        WritePngChunk(png, "IDAT"u8, compressed.ToArray());
        WritePngChunk(png, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return png.ToArray();
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, payload.Length);
        stream.Write(word);
        stream.Write(type);
        stream.Write(payload);
        var crc = uint.MaxValue;
        Update(type);
        Update(payload);
        BinaryPrimitives.WriteUInt32BigEndian(word, ~crc);
        stream.Write(word);

        void Update(ReadOnlySpan<byte> bytes)
        {
            foreach (var value in bytes)
            {
                crc ^= value;
                for (var bit = 0; bit < 8; bit++)
                    crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0U : 0xedb88320U);
            }
        }
    }
}
