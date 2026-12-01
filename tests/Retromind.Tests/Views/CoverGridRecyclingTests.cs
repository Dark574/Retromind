using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;
using SkiaSharp;

namespace Retromind.Tests.Views;

public sealed class CoverGridRecyclingTests
{
    [Fact]
    public async Task RowClearKeepsTheVisualSubtreeButRemovesItsMediaAndMenuScope()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var list = CreateList();
            var a = new MediaItem("Alpha");
            var b = new MediaItem("Beta");
            var container = Prepare(list, a, b);
            var panel = Assert.IsType<UniformGrid>(container.Content);
            var tile = Assert.IsType<CoverGridTile>(panel.Children[0]);
            var contents = Assert.IsType<StackPanel>(tile.Child);
            var title = Assert.IsType<TextBlock>(contents.Children[0]);
            var badge = Assert.IsType<TextBlock>(contents.Children[2]);
            a.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "steam";
            a.LauncherPath = "steam-test";
            Assert.Equal("STEAM", badge.Text);
            var menuController = new MediaItemContextMenuController(new UserControl(), list);
            var menu = menuController.Prepare(tile, new MediaItemMenuContext(
                (MainWindowViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel)), a, null));

            list.ItemContainerGenerator.ClearItemContainer(container);
            Assert.Null(container.Content);
            Assert.Null(container.DataContext);
            Assert.All(panel.Children, child => Assert.Null(child.DataContext));
            Assert.Null(title.Text);
            Assert.Null(badge.Text);
            Assert.Null(menu.DataContext);

            list.ItemContainerGenerator.PrepareItemContainer(container, new MediaItemRow([b], 3), 1);
            Assert.Same(panel, container.Content);
            Assert.Equal(3, panel.Columns);
            Assert.Same(tile, Assert.Single(panel.Children));
            Assert.Same(b, tile.DataContext);
            Assert.Equal("Beta", title.Text);
            b.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "gog";
            b.LauncherPath = "gog-test";
            Assert.Equal("GOG", badge.Text);
            a.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "epic";
            a.LauncherPath = "epic-test";
            Assert.Equal("GOG", badge.Text);
            b.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "epic";
            b.LauncherPath = "epic-test";
            Assert.Equal("EPIC", badge.Text);
            a.Title = "Retired";
            Assert.Equal("Beta", title.Text);
            b.Title = "Updated";
            Assert.Equal("Updated", title.Text);
            list.ItemContainerGenerator.ClearItemContainer(container);
        });
    }

    [Fact]
    public async Task RecycledTileClearsTheCurrentItemOutlineBeforeDisplayingAnotherItem()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var first = new MediaItem("First");
            var current = new MediaItem("Selected projection") { Id = first.Id };
            var list = new CoverGridListBox
            {
                TileTemplate = new FuncDataTemplate<MediaItem>((_, _) =>
                {
                    var tile = new CoverGridTile();
                    var selection = new MultiBinding { Converter = ObjectConverters.MediaTileIsCurrent };
                    selection.Bindings.Add(new Binding());
                    selection.Bindings.Add(new Binding { Source = current });
                    tile.Bind(CoverGridTile.IsCurrentProperty, selection);
                    return tile;
                }, true)
            };
            var container = Prepare(list, first);
            var panel = Assert.IsType<UniformGrid>(container.Content);
            var recycled = Assert.IsType<CoverGridTile>(Assert.Single(panel.Children));
            Assert.True(recycled.IsCurrent);
            Assert.Contains(":current", recycled.Classes);

            list.ItemContainerGenerator.ClearItemContainer(container);
            Assert.False(recycled.IsCurrent);
            Assert.DoesNotContain(":current", recycled.Classes);

            list.ItemContainerGenerator.PrepareItemContainer(container, new MediaItemRow([new MediaItem("Second")], 1), 1);
            Assert.Same(recycled, Assert.Single(panel.Children));
            Assert.False(recycled.IsCurrent);
        });
    }

    [Fact]
    public async Task RecycledTileRejectsADoubleTapStartedOnItsPreviousMedia()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var list = CreateList();
            var container = Prepare(list, new MediaItem("Alpha"));
            var tile = Assert.IsType<CoverGridTile>(Assert.Single(Assert.IsType<UniformGrid>(container.Content).Children));
            var pointer = new Avalonia.Input.Pointer(1, PointerType.Mouse, true);
            var properties = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
            void Press(int count) => tile.RaiseEvent(
                new PointerPressedEventArgs(tile, pointer, tile, default, 1, properties, KeyModifiers.None, count));

            Press(1);
            Assert.True(tile.AllowsDoubleTap);
            list.ItemContainerGenerator.ClearItemContainer(container);
            list.ItemContainerGenerator.PrepareItemContainer(container, new MediaItemRow([new MediaItem("Beta")], 1), 1);
            Press(2);
            Assert.False(tile.AllowsDoubleTap);
            Press(1);
            Press(2);
            Assert.True(tile.AllowsDoubleTap);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RapidRebindingAndInvalidationReleaseLeasesAndIgnoreTheOldLoad(bool obsoleteDecodeCompletes)
    {
        using var files = new TemporaryDirectory();
        var first = files.GetPath("first.png");
        var second = files.GetPath("second.png");
        WritePng(first, 16, 8);
        WritePng(second, 8, 8);

        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            var a = new MediaItem("Alpha");
            var b = new MediaItem("Beta");
            var missing = new MediaItem("No cover");
            a.SetTransientAssetPreview(AssetType.Cover, first);
            b.SetTransientAssetPreview(AssetType.Cover, second);
            var list = CreateList();
            var container = Prepare(list, a);
            var tile = Assert.IsType<CoverGridTile>(Assert.Single(Assert.IsType<UniformGrid>(container.Content).Children));
            var image = Assert.IsType<Image>(Assert.IsType<StackPanel>(tile.Child).Children[1]);
            var leaseProperty = (AvaloniaProperty)ImageField("CurrentBitmapLeaseProperty");
            var ctsProperty = (AvaloniaProperty)ImageField("CurrentLoadCtsProperty");
            var gate = (SemaphoreSlim)ImageField("SerialDecodeGate");
            PumpUntil(dispatcher, () => AsyncImageHelper.GetIsLoaded(image));
            var oldBitmap = Assert.IsType<Bitmap>(image.Source);
            Assert.Equal(new PixelSize(8, 4), oldBitmap.PixelSize);

            gate.Wait();
            var gateHeld = true;
            try
            {
                Rebind(b);
                var obsolete = Assert.IsType<CancellationTokenSource>(image.GetValue(ctsProperty));
                Assert.Equal(second, AsyncImageHelper.GetUrl(image));
                Assert.Null(image.GetValue(leaseProperty));
                if (obsoleteDecodeCompletes)
                {
                    // Join the same decode while holding the UI dispatcher. B's
                    // bitmap is available but its UI callback cannot assign it yet.
                    var pending = AsyncImageHelper.AcquireBitmapAsync(second, 8, true, default);
                    gate.Release();
                    gateHeld = false;
                    using var bitmap = pending.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                    Assert.NotNull(bitmap);
                    Assert.False(AsyncImageHelper.GetIsLoaded(image));
                }

                Rebind(missing);
                Assert.True(obsolete.IsCancellationRequested);
                Assert.Null(image.GetValue(ctsProperty));
                Assert.Null(image.GetValue(leaseProperty));
                Assert.Null(AsyncImageHelper.GetUrl(image));
                Assert.False(AsyncImageHelper.GetIsLoaded(image));

                AsyncImageHelper.InvalidateCache(first);
                WritePng(first, 8, 16);
                Rebind(a);
                Assert.Same(tile, Assert.Single(Assert.IsType<UniformGrid>(container.Content).Children));
                Assert.Equal(first, AsyncImageHelper.GetUrl(image));
            }
            finally
            {
                if (gateHeld)
                    gate.Release();
            }

            PumpUntil(dispatcher, () => AsyncImageHelper.GetIsLoaded(image));
            Assert.Equal(new PixelSize(8, 16), Assert.IsType<Bitmap>(image.Source).PixelSize);
            Assert.NotSame(oldBitmap, image.Source);
            a.SetTransientAssetPreview(AssetType.Cover, second);
            Assert.Equal(second, AsyncImageHelper.GetUrl(image));
            PumpUntil(dispatcher, () => AsyncImageHelper.GetIsLoaded(image));
            Assert.Equal(new PixelSize(8, 8), Assert.IsType<Bitmap>(image.Source).PixelSize);

            list.ItemContainerGenerator.ClearItemContainer(container);
            Assert.Null(image.GetValue(leaseProperty));
            Assert.Null(image.GetValue(ctsProperty));
            AsyncImageHelper.InvalidateCache(first);
            AsyncImageHelper.InvalidateCache(second);

            void Rebind(MediaItem item)
            {
                list.ItemContainerGenerator.ClearItemContainer(container);
                list.ItemContainerGenerator.PrepareItemContainer(container, new MediaItemRow([item], 1), 0);
            }
        });
    }

    private static CoverGridListBox CreateList() => new()
    {
        TileTemplate = new FuncDataTemplate<MediaItem>((_, _) =>
        {
            var title = new TextBlock();
            title.Bind(TextBlock.TextProperty, new Binding(nameof(MediaItem.Title)));
            var badge = new TextBlock();
            badge.Bind(TextBlock.TextProperty, new Binding(nameof(MediaItem.StoreProviderId))
            {
                Converter = ObjectConverters.StoreBadgeText,
            });
            var image = new Image();
            AsyncImageHelper.SetDecodeWidth(image, 8);
            AsyncImageHelper.SetUseSerialDecode(image, true);
            image.Bind(AsyncImageHelper.UrlProperty, new Binding(nameof(MediaItem.PrimaryCoverPath)));
            return new CoverGridTile { Child = new StackPanel { Children = { title, image, badge } } };
        }),
    };

    private static ListBoxItem Prepare(CoverGridListBox list, params MediaItem[] items)
    {
        var row = new MediaItemRow(items, items.Length);
        var generator = list.ItemContainerGenerator;
        Assert.True(generator.NeedsContainer(row, 0, out var key));
        var container = Assert.IsAssignableFrom<ListBoxItem>(generator.CreateContainer(row, 0, key));
        generator.PrepareItemContainer(container, row, 0);
        return container;
    }

    private static object ImageField(string name) =>
        typeof(AsyncImageHelper).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    private static void PumpUntil(Dispatcher dispatcher, Func<bool> ready)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!ready())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(5))
                throw new TimeoutException("The current cover did not load.");
            dispatcher.RunJobs();
            Thread.Sleep(1);
        }
    }

    private static void WritePng(string path, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.Blue);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, encoded.ToArray());
    }
}
