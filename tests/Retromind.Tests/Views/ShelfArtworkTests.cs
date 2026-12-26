using Avalonia;
using Avalonia.Media;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views.Shelf;
using SkiaSharp;

namespace Retromind.Tests.Views;

public sealed class ShelfArtworkTests
{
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
