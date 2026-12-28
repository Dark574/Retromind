using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views.Shelf;
using SkiaSharp;

namespace Retromind.Tests.Views;

public sealed class ShelfArtworkTests
{
    [Fact]
    public void LegacyAssetTypeNumbersAndRolesAreStable()
    {
        AssetType[] existing =
        [
            AssetType.Unknown, AssetType.Cover, AssetType.Wallpaper, AssetType.Logo, AssetType.Video, AssetType.Marquee,
            AssetType.Music, AssetType.Banner, AssetType.Bezel, AssetType.ControlPanel, AssetType.Manual, AssetType.Screenshot
        ];
        Assert.Equal(Enumerable.Range(0, 12), existing.Select(type => (int)type));
        Assert.Equal(12, (int)AssetType.Box3D);
        Assert.Equal(13, (int)AssetType.CoverSpine);
        Assert.Equal(14, (int)AssetType.CoverBack);
        var legacy = Retromind.Services.MediaDataService.ReadValidatedLibrary(
            """[{"Name":"Games","Items":[{"Title":"Game","Assets":[{"Type":1,"RelativePath":"Library/Games/Cover/box-shaped.png"}]}]}]""");
        Assert.Equal(AssetType.Cover, Assert.Single(legacy.Single().Items.Single().Assets).Type);
    }

    [Theory]
    [InlineData((int)AssetType.Box3D)]
    [InlineData((int)AssetType.CoverSpine)]
    [InlineData((int)AssetType.CoverBack)]
    public async Task PackagingImagePrefersActiveThenTriesRemainingDraftEntries(int category)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        var type = (AssetType)category;
        using var temp = new TemporaryDirectory();
        string broken = temp.CreateFile("broken.png", "not an image");
        string valid = temp.GetPath("valid.png");
        using (var pixels = new SKBitmap(8, 8))
        using (var stream = File.Create(valid))
        using (var png = pixels.Encode(SKEncodedImageFormat.Png, 100))
            png.SaveTo(stream);

        var active = new MediaAsset { Type = type, RelativePath = "broken.png", TransientPreviewPath = broken };
        var alternate = new MediaAsset { Type = type, RelativePath = "valid.png", TransientPreviewPath = valid };
        var other = new MediaAsset { Type = AssetType.Cover, RelativePath = "front.png", TransientPreviewPath = valid };
        var draft = new MediaItem("Draft") { Assets = [alternate, other, active] };
        draft.SetActiveAsset(type, active.RelativePath);
        var calls = new List<string>();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            using (var result = await ShelfAssetImage.LoadAsync(draft, type, null, null, Acquire, default))
                Assert.NotNull(result);
            Assert.Equal([broken, valid], calls);
            draft.Assets.Remove(active);
            calls.Clear();
            using (var result = await ShelfAssetImage.LoadAsync(draft, type, null, null, Acquire, default))
                Assert.NotNull(result);
            Assert.Equal([valid], calls);
            draft.Assets.Remove(alternate);
            calls.Clear();
            Assert.Null(await ShelfAssetImage.LoadAsync(draft, type, null, null, Acquire, default));
            Assert.Empty(calls);
        });

        Task<AsyncImageHelper.BitmapLease?> Acquire(string path, int? _, bool transient, CancellationToken token)
        {
            calls.Add(path);
            Assert.True(transient);
            if (path == broken)
                return Task.FromResult<AsyncImageHelper.BitmapLease?>(null);
            var bitmap = new Bitmap(path);
            return Task.FromResult<AsyncImageHelper.BitmapLease?>(new(bitmap, bitmap.Dispose));
        }
    }

    [Fact]
    public void FrontBandsOnlyCoverUnusedSpaceInsideTheFrame()
    {
        var inner = new Rect(10, 10, 180, 180);
        var wide = ShelfDrawing.Fit(new Size(2, 1), inner);
        var horizontal = ShelfDrawing.FrontBands(inner, wide).GetValueOrDefault();
        Assert.Equal(new Rect(10, 10, 180, 45), horizontal.First);
        Assert.Equal(new Rect(10, 145, 180, 45), horizontal.Second);

        var tall = ShelfDrawing.Fit(new Size(1, 2), inner);
        var vertical = ShelfDrawing.FrontBands(inner, tall).GetValueOrDefault();
        Assert.Equal(new Rect(10, 10, 45, 180), vertical.First);
        Assert.Equal(new Rect(145, 10, 45, 180), vertical.Second);

        Assert.Null(ShelfDrawing.FrontBands(inner, inner));
        Assert.Null(ShelfDrawing.FrontBands(inner, default));
    }

    [Theory]
    [InlineData((int)ShelfMaterial.Plastic)]
    [InlineData((int)ShelfMaterial.Metal)]
    public Task FrontInlayPreservesTheArtworkAndShellAndFadesWithAssembly(int material) =>
        AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var shell = new ShelfPackageModel(new(.6f, .8f, .1f), (ShelfMaterial)material, Color.FromRgb(10, 55, 120));
            var coverColor = Color.FromRgb(170, 80, 40);
            var cover = new ShelfComposedImage(new Size(200, 100),
                dc => dc.FillRectangle(Brushes.Cyan, new Rect(28, 12, 45, 50)));
            var title = ShelfDrawing.Text("Cover", 20, 160, 80);

            using var front = Render(ShelfFace.Front, shell, 1);
            using var back = Render(ShelfFace.Back, shell, 1);
            using var tintedShell = Render(ShelfFace.Back, shell with { Shell = ShelfPalette.Tint(coverColor, .8) }, 1);
            using var partial = Render(ShelfFace.Front, shell, .5);
            using var flat = Render(ShelfFace.Front, shell, 0);

            foreach (var y in new[] { 30, 170 })
                Assert.Equal(tintedShell.GetPixel(100, y), front.GetPixel(100, y));
            Assert.NotEqual(back.GetPixel(100, 30), front.GetPixel(100, 30));
            Assert.Equal(back.GetPixel(100, 100), front.GetPixel(100, 100)); // Transparent area
            Assert.Equal(back.GetPixel(55, 90), front.GetPixel(55, 90)); // Painted area
            Assert.Equal(back.GetPixel(100, 5), front.GetPixel(100, 5)); // Plastic frame
            Assert.Equal((byte)0, flat.GetPixel(100, 30).Alpha);
            Assert.InRange(partial.GetPixel(100, 30).Alpha, 1, 254);
            Assert.Equal((byte)255, front.GetPixel(100, 30).Alpha);

            SKBitmap Render(ShelfFace side, ShelfPackageModel model, double progress)
            {
                using var output = new RenderTargetBitmap(new PixelSize(200, 200));
                using (var context = output.CreateDrawingContext())
                    ShelfDrawing.DrawFace(context, new(side, Matrix.CreateScale(200, 200), 0, 1),
                        model, coverColor, cover, title, 1, progress);
                using var png = new MemoryStream();
                output.Save(png, new PngBitmapEncoderOptions());
                png.Position = 0;
                return SKBitmap.Decode(png);
            }
        });

    [Fact]
    public void EveryModelFitsTheShelfAndUsesTheSameBodyAspect()
    {
        foreach (var kind in Enum.GetValues<ShelfPackageKind>())
        {
            var model = ShelfPackageModel.For(kind);
            foreach (var size in new[] { new Size(125, 121), new Size(350, 346) })
            {
                var flat = ShelfDrawing.Fit(new Size(450, 320), new Rect(size));
                var shelf = ShelfGeometry.Upright(size, flat, model, 40, 1.065, 1);
                Assert.InRange(Math.Abs(shelf.FrontAspect - model.Size.X / model.Size.Y), 0, .001);
                Assert.All(new[] { shelf.BackLeft, shelf.FrontLeft, shelf.FrontRight, shelf.BackRight },
                    point => Assert.InRange(point.Y, ShelfGeometry.BoardY(size, -.55), ShelfGeometry.BoardY(size, .46)));
                Assert.NotNull(shelf.Front);
                Assert.Contains(ShelfGeometry.Project(model, size, 24, 12, 1), face => face.Side == ShelfFace.Front);
            }
        }
        var carton = ShelfPackageModel.For(ShelfPackageKind.BigBox);
        var cd = ShelfPackageModel.For(ShelfPackageKind.Jewel);
        Assert.True(carton.Size.X > cd.Size.X && carton.Size.Y > cd.Size.Y && carton.Size.Z > cd.Size.Z);
        Assert.True(ShelfPackageModel.For(ShelfPackageKind.DoubleJewel).Size.Z > cd.Size.Z);
    }

    [Fact]
    public void ExplicitPreviewGroupsHaveTheRequestedDefaults()
    {
        Assert.Equal(ShelfPackageKind.BluRay, ShelfPackageModel.DefaultFor(ShelfMediaGroup.Film));
        Assert.Equal(ShelfPackageKind.Collection, ShelfPackageModel.DefaultFor(ShelfMediaGroup.Series));
        Assert.Equal(ShelfPackageKind.Dvd, ShelfPackageModel.DefaultFor(ShelfMediaGroup.Documentary));
        Assert.Equal(ShelfPackageKind.Hardcover, ShelfPackageModel.DefaultFor(ShelfMediaGroup.Book));
        Assert.Equal(ShelfPackageKind.ComicAlbum, ShelfPackageModel.DefaultFor(ShelfMediaGroup.Comic));
        Assert.Equal(ShelfPackageKind.Manga, ShelfPackageModel.DefaultFor(ShelfMediaGroup.Manga));
    }

    [Fact]
    public void PositiveFiniteManualThicknessWinsAndPlasticColorOnlyChangesShells()
    {
        var thin = ShelfPackageModel.Resolve(new(ShelfPackageKind.Manga, Pages: 40));
        var thick = ShelfPackageModel.Resolve(new(ShelfPackageKind.Manga, Pages: 600));
        var max = ShelfPackageModel.Resolve(new(ShelfPackageKind.Manga, Pages: int.MaxValue));
        Assert.True(thin.Size.Z < thick.Size.Z && thick.Size.Z <= max.Size.Z);
        Assert.Equal(.24f, max.Size.Z);
        Assert.Equal(.088f, ShelfPackageModel.Resolve(new(ShelfPackageKind.Manga, Thickness: .088, Pages: int.MaxValue)).Size.Z);
        Assert.Equal(.38f, ShelfPackageModel.Resolve(new(ShelfPackageKind.Manga, Thickness: 10)).Size.Z);
        Assert.Equal(.02f, ShelfPackageModel.Resolve(new(ShelfPackageKind.Manga, Thickness: .001)).Size.Z);
        Assert.Equal(thin, ShelfPackageModel.Resolve(new(ShelfPackageKind.Manga, Thickness: double.NaN, Pages: 40)));
        Assert.Equal(ShelfPackageModel.For(ShelfPackageKind.Manga).Size.Z,
            ShelfPackageModel.Resolve(new(ShelfPackageKind.Manga, Pages: -10)).Size.Z);
        Assert.Equal(Colors.Green, ShelfPackageModel.Resolve(new(ShelfPackageKind.Dvd, PlasticColor: Colors.Green)).Shell);
        Assert.Equal(ShelfPackageModel.For(ShelfPackageKind.Carton).Shell,
            ShelfPackageModel.Resolve(new(ShelfPackageKind.Carton, PlasticColor: Colors.Green)).Shell);
    }

    [Fact]
    public async Task FrontChoosesUsableLocalArtworkAndReplacesItWhenAnOriginalIsAdded()
    {
        var root = Path.Combine(Path.GetTempPath(), $"retromind-tests-shelf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var photo = Path.Combine(root, "photo.png");
            var logo = Path.Combine(root, "logo.png");
            var corrupt = Path.Combine(root, "corrupt.png");
            WritePng(photo, new SKColor(184, 69, 45));
            WritePng(logo, new SKColor(40, 121, 164));
            File.WriteAllText(corrupt, "not an image");
            var item = new MediaItem("First title");
            item.SetTransientAssetPreview(AssetType.Cover, corrupt);
            item.SetTransientAssetPreview(AssetType.Wallpaper, photo);
            item.SetTransientAssetPreview(AssetType.Logo, logo);
            item.SetTransientAssetPreview(AssetType.Screenshot, photo);
            await Check(ShelfFrontKind.Wallpaper, 2, color => Assert.True(color.R > color.B));

            item.SetTransientAssetPreview(AssetType.Logo, corrupt);
            await Check(ShelfFrontKind.Wallpaper, 1);
            item.SetTransientAssetPreview(AssetType.Wallpaper, Path.Combine(root, "missing.png"));
            item.SetTransientAssetPreview(AssetType.Logo, logo);
            await Check(ShelfFrontKind.Logo, 1);
            File.Delete(logo);
            await Check(ShelfFrontKind.Screenshot, 1);
            item.SetTransientAssetPreview(AssetType.Screenshot, corrupt);
            await Check(ShelfFrontKind.Title, 0, color => Assert.Equal(ShelfPalette.ForId(item.Id), color));
            var colorBefore = ShelfPalette.ForId(item.Id);
            item.Title = "Renamed";
            await Check(ShelfFrontKind.Title, 0, color => Assert.Equal(colorBefore, color));
            Assert.Equal(corrupt, item.PrimaryCoverPath);
            item.SetTransientAssetPreview(AssetType.Cover, photo);
            await Check(ShelfFrontKind.Original, 1);
            item.SetTransientAssetPreview(AssetType.Cover, null);
            await Check(ShelfFrontKind.Title, 0);
            Assert.Equal(2, Directory.GetFiles(root).Length);

            async Task Check(ShelfFrontKind kind, int leases, Action<Color>? checkColor = null)
            {
                Task? work = null;
                await AvaloniaTestDispatcher.InvokeAsync(_ => work = Run());
                await work!.WaitAsync(TimeSpan.FromSeconds(4));

                async Task Run()
                {
                    using var artwork = await ShelfFrontArtwork.LoadAsync(item, 100,
                        AsyncImageHelper.AcquireShelfBitmapAsync, CancellationToken.None);
                    Assert.Equal(kind, artwork.Kind);
                    Assert.Equal(leases, artwork.LeaseCount);
                    if (kind != ShelfFrontKind.Original)
                    {
                        Assert.IsType<ShelfComposedImage>(artwork.Image);
                        Assert.Equal(new Size(300, 410), artwork.Image.Size);
                    }
                    checkColor?.Invoke(artwork.Color);
                }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void BoardStylesOnlyFallBackForUnavailableTextures()
    {
        foreach (var kind in Enum.GetValues<ShelfBoardKind>())
        {
            var style = new ShelfBoardStyle(kind);
            Assert.Equal(kind, style.EffectiveKind(true));
            Assert.Equal(kind == ShelfBoardKind.Texture ? ShelfBoardKind.Walnut : kind, style.EffectiveKind(false));
        }
    }

    private static void WritePng(string path, SKColor color)
    {
        using var bitmap = new SKBitmap(32, 24);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = File.Create(path);
        data.SaveTo(stream);
    }
}
