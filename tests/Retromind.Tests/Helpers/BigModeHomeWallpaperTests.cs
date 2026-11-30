using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;
using SkiaSharp;

namespace Retromind.Tests.Helpers;

public sealed class BigModeHomeWallpaperTests
{
    [Fact]
    public Task HiddenHome_SelectsItsOwnArtworkAndReusesItAfterLibraryNavigation() =>
        OnUi(dispatcher =>
        {
            using var files = new TemporaryDirectory();
            using var fixture = CreateFixture();
            var vm = fixture.Vm;
            var firstLibrary = Artwork("First library title", WritePng(files.GetPath("library.png")));
            var nextLibrary = Artwork("Next library title", WritePng(files.GetPath("other.png")));
            var home = Artwork("Home", WritePng(files.GetPath("home.png")));
            vm.SelectedHomeEntry = Entry(home);
            fixture.Set("_selectedItem", firstLibrary);

            var (view, backdrop) = CreateView(vm);
            try
            {
                var requested = new List<string>();
                backdrop.PropertyChanged += (_, e) =>
                {
                    if (e.Property == CrossfadeImage.UrlProperty && e.NewValue is string path)
                        requested.Add(path);
                };

                NotifyLibrarySelection(fixture, firstLibrary);
                NotifyLibrarySelection(fixture, nextLibrary);
                Assert.Empty(requested);
                Assert.Empty(LeasedSlots(backdrop));

                vm.IsHomeActive = true;
                Assert.Equal(home.PrimaryWallpaperPath, backdrop.Url);
                var bitmap = WaitForBitmap(dispatcher, backdrop);

                for (var i = 0; i < 4; i++)
                {
                    vm.IsHomeActive = false;
                    NotifyLibrarySelection(fixture, i % 2 == 0 ? firstLibrary : nextLibrary);
                    vm.IsHomeActive = true;
                    Assert.True(backdrop.IsCurrentImageReady);
                    Assert.Same(bitmap, CurrentSlot(backdrop).Source);
                }

                Assert.Equal(new[] { home.PrimaryWallpaperPath }, requested);
            }
            finally
            {
                view.RetireWallpaper();
            }
        });

    [Fact]
    public Task ChangedHomeEntryAndSamePathReplacementLoadFreshBitmaps() =>
        OnUi(dispatcher =>
        {
            using var files = new TemporaryDirectory();
            using var fixture = CreateFixture();
            var vm = fixture.Vm;
            var first = Artwork("First", WritePng(files.GetPath("first.png")));
            var secondPath = WritePng(files.GetPath("second.png"), height: 12);
            var second = Artwork("Second", secondPath);
            var (view, backdrop) = CreateView(vm);
            try
            {
                vm.SelectedHomeEntry = Entry(first);
                vm.IsHomeActive = true;
                var firstBitmap = WaitForBitmap(dispatcher, backdrop);

                vm.SelectedHomeEntry = Entry(second);
                var secondBitmap = WaitForBitmap(dispatcher, backdrop);
                Assert.NotSame(firstBitmap, secondBitmap);
                Assert.Equal(new PixelSize(16, 12), secondBitmap.PixelSize);

                var previousWrite = File.GetLastWriteTimeUtc(secondPath);
                WritePng(secondPath, height: 16);
                File.SetLastWriteTimeUtc(secondPath, previousWrite.AddSeconds(2));
                second.NotifyAssetPathsChanged();
                var replaced = WaitForBitmap(dispatcher, backdrop);
                Assert.NotSame(secondBitmap, replaced);
                Assert.Equal(new PixelSize(16, 16), replaced.PixelSize);

                vm.IsHomeActive = false;
                previousWrite = File.GetLastWriteTimeUtc(secondPath);
                WritePng(secondPath, height: 10);
                File.SetLastWriteTimeUtc(secondPath, previousWrite.AddSeconds(2));
                vm.IsHomeActive = true;
                Assert.Equal(new PixelSize(16, 10), WaitForBitmap(dispatcher, backdrop).PixelSize);
            }
            finally
            {
                view.RetireWallpaper();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedArtworkRecoversThroughNodeAndScreenshotFallbacks(bool corrupt)
    {
        using var files = new TemporaryDirectory();
        var invalid = files.GetPath("invalid.png");
        if (corrupt)
            File.WriteAllText(invalid, "Invalid PNG");
        Assert.Null(await AsyncImageHelper.LoadBitmapAsync(invalid, 16, true, CancellationToken.None));
        await OnUi(dispatcher =>
        {
            using var environment = new EnvironmentVariableScope(
                ("APPIMAGE", files.GetPath("Retromind.AppImage")), ("APPDIR", null));
            using var fixture = CreateFixture();
            var vm = fixture.Vm;
            var fallback = WritePng(files.GetPath("fallback.png"));
            var node = new MediaNode { WallpaperFallbackEnabled = true };
            node.SetActiveAsset(AssetType.Wallpaper, "fallback.png");
            var first = Artwork("Broken", invalid);
            var second = Artwork("Inherited artwork");
            var (view, backdrop) = CreateView(vm);
            try
            {
                vm.SelectedHomeEntry = Entry(first, node);
                vm.IsHomeActive = true;
                Assert.Equal(invalid, backdrop.Url);
                Assert.False(backdrop.IsCurrentImageReady);
                vm.SelectedHomeEntry = Entry(second, node);
                Assert.Equal(fallback, backdrop.Url);
                var inherited = WaitForBitmap(dispatcher, backdrop);
                vm.SelectedHomeEntry = new BigModeHomeEntryViewModel { Title = "Node", Node = node };
                Assert.Same(inherited, CurrentSlot(backdrop).Source);

                vm.SelectedHomeEntry = Entry(second, node);
                node.WallpaperFallbackEnabled = false;
                Assert.Null(backdrop.Url);
                var screenshot = WritePng(files.GetPath("screenshot.png"));
                second.SetTransientAssetPreview(AssetType.Screenshot, screenshot);
                Assert.Equal(screenshot, backdrop.Url);
                Assert.NotSame(inherited, WaitForBitmap(dispatcher, backdrop));
            }
            finally
            {
                view.RetireWallpaper();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TemporaryVisualDetachOnlyKeepsTheOptedInHomeSlots(bool home) =>
        OnUi(dispatcher =>
        {
            using var files = new TemporaryDirectory();
            using var fixture = CreateFixture();
            var vm = fixture.Vm;
            var path = WritePng(files.GetPath("art.png"));
            var (view, homeBackdrop) = CreateView(vm);
            var common = new CrossfadeImage { DisableCache = true };
            var backdrop = home ? homeBackdrop : common;
            try
            {
                if (home)
                {
                    vm.SelectedHomeEntry = Entry(Artwork("Home", path));
                    vm.IsHomeActive = true;
                }
                else
                {
                    common.Url = path;
                }

                var initial = WaitForBitmap(dispatcher, backdrop);
                DetachSlots(backdrop);
                if (home)
                    Assert.Same(initial, CurrentSlot(backdrop).Source);
                else
                    Assert.Empty(LeasedSlots(backdrop));

                typeof(CrossfadeImage).GetMethod("OnAttachedToVisualTree", Members)!.Invoke(backdrop, [TreeEvent]);
                var reattached = WaitForBitmap(dispatcher, backdrop);
                if (home)
                    Assert.Same(initial, reattached);
                else
                    Assert.NotSame(initial, reattached);
            }
            finally
            {
                view.RetireWallpaper();
                common.Url = null;
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RetiringHomeClearsBothSlotsExactlyOnceAndUnsubscribes(bool visible) =>
        OnUi(dispatcher =>
        {
            using var files = new TemporaryDirectory();
            using var fixture = CreateFixture();
            var vm = fixture.Vm;
            var first = Artwork("First", WritePng(files.GetPath("first.png")));
            var second = Artwork("Second", WritePng(files.GetPath("second.png")));
            var (view, backdrop) = CreateView(vm);
            try
            {
                vm.SelectedHomeEntry = Entry(first);
                if (visible)
                {
                    vm.IsHomeActive = true;
                    WaitForBitmap(dispatcher, backdrop);
                    vm.SelectedHomeEntry = Entry(second);
                    WaitForBitmap(dispatcher, backdrop);
                }

                var leases = LeasedSlots(backdrop).Select(CountLeaseReleases).ToArray();
                Assert.Equal(visible ? 2 : 0, leases.Length);
                using var renderReference = visible ? CloneRenderReference((Bitmap)CurrentSlot(backdrop).Source!) : null;
                view.RetireWallpaper();
                Assert.Empty(LeasedSlots(backdrop));
                Assert.All(leases, count => Assert.Equal(1, count()));
                if (renderReference != null)
                {
                    using var output = new MemoryStream();
                    renderReference.Save(output, new PngBitmapEncoderOptions());
                    Assert.True(output.Length > 0);
                }

                view.RetireWallpaper();
                second.SetTransientAssetPreview(AssetType.Wallpaper, first.PrimaryWallpaperPath);
                vm.IsHomeActive = false;
                vm.IsHomeActive = true;
                view.DataContext = new object();
                view.DataContext = vm;
                Assert.Null(backdrop.Url);
                Assert.Empty(LeasedSlots(backdrop));
                Assert.All(leases, count => Assert.Equal(1, count()));
            }
            finally
            {
                view.RetireWallpaper();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDiscardsAnInFlightDecodeAfterHomeRetirement(bool reopen)
    {
        using var files = new TemporaryDirectory();
        var firstPath = WritePng(files.GetPath("old.png"));
        var secondPath = WritePng(files.GetPath("new.png"), height: 12);
        using var stream = new HeldDecodeStream(File.ReadAllBytes(firstPath));
        using var cancellation = new CancellationTokenSource();
        var method = typeof(AsyncImageHelper).GetMethod("DecodeBitmapUnlessCancelledAsync", Members)!;
        var decode = Task.Run(() => (Task<Bitmap?>)method.Invoke(
            null, [stream, 1920, cancellation.Token, true])!);
        try
        {
            await stream.PixelReadStarted.WaitAsync(TimeSpan.FromSeconds(10));
            await OnUi(dispatcher =>
            {
                using var first = CreateFixture();
                var (oldView, oldBackdrop) = CreateView(first.Vm);
                first.Vm.SelectedHomeEntry = Entry(Artwork("Old", firstPath));
                first.Vm.IsHomeActive = true;
                oldView.RetireWallpaper();

                using var next = CreateFixture();
                var (newView, newBackdrop) = CreateView(next.Vm);
                try
                {
                    if (reopen)
                    {
                        next.Vm.SelectedHomeEntry = Entry(Artwork("New", secondPath));
                        next.Vm.IsHomeActive = true;
                    }

                    // The real decoder still occupies the serial lane while the old view retires.
                    cancellation.Cancel();
                    Assert.False(decode.IsCompleted);
                    Assert.Empty(LeasedSlots(oldBackdrop));
                    Assert.Empty(LeasedSlots(newBackdrop));
                    stream.AllowDecodeToFinish();
                    PumpUntil(dispatcher, () => decode.IsCompleted);
                    Assert.Null(decode.GetAwaiter().GetResult());

                    if (reopen)
                    {
                        var bitmap = WaitForBitmap(dispatcher, newBackdrop);
                        Assert.Equal(secondPath, newBackdrop.Url);
                        Assert.Equal(new PixelSize(16, 12), bitmap.PixelSize);
                    }
                    Assert.Null(oldBackdrop.Url);
                    Assert.Empty(LeasedSlots(oldBackdrop));
                }
                finally
                {
                    newView.RetireWallpaper();
                }
            });
        }
        finally
        {
            stream.AllowDecodeToFinish();
            (await decode.WaitAsync(TimeSpan.FromSeconds(10)))?.Dispose();
        }
    }

    [Fact]
    public Task OrdinaryThemeStillBindsToActiveWallpaperPath() =>
        OnUi(dispatcher =>
        {
            using var files = new TemporaryDirectory();
            using var fixture = CreateFixture();
            var path = WritePng(files.GetPath("library.png"));
            NotifyLibrarySelection(fixture, Artwork("Library", path));
            var theme = new CrossfadeImage { DataContext = fixture.Vm, DisableCache = true };
            using var binding = theme.Bind(CrossfadeImage.UrlProperty, new Binding(nameof(BigModeViewModel.ActiveWallpaperPath)));
            try
            {
                Assert.Equal(path, theme.Url);
                WaitForBitmap(dispatcher, theme);
            }
            finally
            {
                theme.Url = null;
            }
        });

    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;

    private static readonly AttachedProperty<AsyncImageHelper.BitmapLease?> LeaseProperty =
        (AttachedProperty<AsyncImageHelper.BitmapLease?>)typeof(AsyncImageHelper)
            .GetField("CurrentBitmapLeaseProperty", Members)!.GetValue(null)!;

    private static BigModeNavigationFixture CreateFixture() =>
        new([], home: true, settings: new AppSettings { EnableBigModeHomeScreen = true });

    private static (BigModeHomeView, CrossfadeImage) CreateView(BigModeViewModel vm)
    {
        var view = new BigModeHomeView { DataContext = vm };
        var backdrop = view.FindControl<CrossfadeImage>("HomeBackdrop")!;
        backdrop.DecodeWidth = 16;
        return (view, backdrop);
    }

    private static MediaItem Artwork(string title, string? path = null)
    {
        var item = new MediaItem { Title = title };
        if (path != null)
            item.SetTransientAssetPreview(AssetType.Wallpaper, path);
        return item;
    }

    private static BigModeHomeEntryViewModel Entry(MediaItem item, MediaNode? source = null) =>
        new() { Title = item.Title, Item = item, SourceNode = source };

    private static void NotifyLibrarySelection(BigModeNavigationFixture fixture, MediaItem item)
    {
        fixture.Set("_isGameListActive", true);
        fixture.Set("_selectedItem", item);
        fixture.Call("NotifyHomeSelectionPropertiesChanged");
    }

    private static Image CurrentSlot(CrossfadeImage backdrop) => LeasedSlots(backdrop)
        .Single(i => string.Equals(AsyncImageHelper.GetUrl(i), backdrop.Url, StringComparison.Ordinal));

    private static IEnumerable<Image> LeasedSlots(CrossfadeImage backdrop) =>
        backdrop.Children.OfType<Image>().Where(i => i.GetValue(LeaseProperty) != null);

    private static Bitmap WaitForBitmap(Dispatcher dispatcher, CrossfadeImage backdrop)
    {
        PumpUntil(dispatcher, () => backdrop.IsCurrentImageReady && LeasedSlots(backdrop).Any());
        return Assert.IsType<Bitmap>(CurrentSlot(backdrop).Source);
    }

    private static Bitmap CloneRenderReference(Bitmap bitmap)
    {
        // Avalonia's internal Bitmap constructor clones the counted platform reference.
        var platform = typeof(Bitmap).GetProperty("PlatformImpl", Members)!;
        var constructor = typeof(Bitmap).GetConstructor(Members, null, [platform.PropertyType], null)!;
        return (Bitmap)constructor.Invoke([platform.GetValue(bitmap)]);
    }

    private static Func<int> CountLeaseReleases(Image image)
    {
        var lease = image.GetValue(LeaseProperty)!;
        var count = 0;
        image.SetValue(LeaseProperty, new AsyncImageHelper.BitmapLease(lease.Bitmap, () =>
        {
            count++;
            lease.Dispose();
        }));
        return () => count;
    }

    private static void PumpUntil(Dispatcher dispatcher, Func<bool> done)
    {
        var elapsed = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), "The expected decode did not complete.");
            dispatcher.RunJobs();
            Thread.Sleep(1);
        }
    }

    private static Task OnUi(Action<Dispatcher> work) =>
        AvaloniaTestDispatcher.InvokeAsync(work).WaitAsync(TimeSpan.FromSeconds(20));

    private static string WritePng(string path, int height = 8)
    {
        using var bitmap = new SKBitmap(16, height);
        bitmap.Erase(SKColors.CadetBlue);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, png.ToArray());
        return path;
    }

    private static readonly VisualTreeAttachmentEventArgs TreeEvent =
        (VisualTreeAttachmentEventArgs)RuntimeHelpers.GetUninitializedObject(typeof(VisualTreeAttachmentEventArgs));

    private static void DetachSlots(CrossfadeImage backdrop)
    {
        // Replay the control callbacks without a native window. The Wayland run also removes
        // and reinserts the view in the real visual tree.
        typeof(CrossfadeImage).GetMethod("OnDetachedFromVisualTree", Members)!.Invoke(backdrop, [TreeEvent]);
        var detachedEvent = typeof(Visual).GetField(nameof(Visual.DetachedFromVisualTree), Members)!;
        foreach (var image in backdrop.Children.OfType<Image>())
            ((EventHandler<VisualTreeAttachmentEventArgs>?)detachedEvent.GetValue(image))?.Invoke(image, TreeEvent);
    }

    private sealed class HeldDecodeStream(byte[] bytes) : MemoryStream(bytes)
    {
        private readonly TaskCompletionSource _pixelRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _rewinds;

        internal Task PixelReadStarted => _pixelRead.Task;
        internal void AllowDecodeToFinish() => _release.TrySetResult();

        public override long Position
        {
            get => base.Position;
            set
            {
                base.Position = value;
                if (value == 0)
                    _rewinds++;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            WaitForRelease();
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            WaitForRelease();
            return base.Read(buffer);
        }

        private void WaitForRelease()
        {
            // The width-1920 path opens the codec for validation, rewinds, then decodes.
            if (_rewinds < 2)
                return;
            _pixelRead.TrySetResult();
            _release.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        }
    }
}
