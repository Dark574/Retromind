using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views.Shelf;
using SkiaSharp;

namespace Retromind.Tests.Services;

public sealed class ShelfTextureStoreTests
{
    [Fact]
    public async Task ShelfTextureCopyStaysPortableAndUnreadableOrMissingFilesUseWalnut()
    {
        using var temp = new TemporaryDirectory();
        using var image = Png();
        ShelfTexture texture;
        using (new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("original/Retromind.AppImage"))))
        {
            Directory.CreateDirectory(temp.GetPath("original"));
            texture = await ShelfTextureStore.ImportAsync(image, "Wood.png", CancellationToken.None);
            Assert.False(Path.IsPathRooted(texture.Path));
            Assert.True(File.Exists(ShelfTextureStore.Resolve(texture.Path)));
        }

        Directory.Move(temp.GetPath("original"), temp.GetPath("relocated"));
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("relocated/Retromind.AppImage")));
        var path = Assert.IsType<string>(ShelfTextureStore.Resolve(texture.Path));
        Assert.StartsWith(temp.GetPath("relocated"), path);
        var style = new ShelfBoardStyle(ShelfBoardKind.Texture, path);
        using (var loaded = await AsyncImageHelper.AcquireShelfBitmapAsync(path, 768, true, CancellationToken.None))
            Assert.Equal(ShelfBoardKind.Texture, style.EffectiveKind(loaded != null));
        await File.WriteAllTextAsync(path, "broken image");
        using (var damaged = await AsyncImageHelper.AcquireShelfBitmapAsync(path, 768, true, CancellationToken.None))
            Assert.Equal(ShelfBoardKind.Walnut, style.EffectiveKind(damaged != null));
        File.Delete(path);
        using (var absent = await AsyncImageHelper.AcquireShelfBitmapAsync(path, 768, true, CancellationToken.None))
            Assert.Equal(ShelfBoardKind.Walnut, style.EffectiveKind(absent != null));
    }

    [Fact]
    public async Task ShelfTextureRejectsBadImportsAndChecksAllDirectReferences()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var original = temp.CreateFile("original.png", "broken image");
        await using (var bytes = File.OpenRead(original))
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ShelfTextureStore.ImportAsync(bytes, "original.png", CancellationToken.None));
        Assert.Equal("broken image", File.ReadAllText(original));
        Assert.Empty(Directory.GetFiles(temp.GetPath("ShelfTextures")));
        Assert.Null(ShelfTextureStore.Resolve("ShelfTextures/../original.png"));
        Assert.Null(ShelfTextureStore.Resolve(original));

        using var image = Png();
        var texture = await ShelfTextureStore.ImportAsync(image, "Wood.png", CancellationToken.None);
        var board = new ShelfBoardPreference("texture", texture.Path);
        var first = new MediaNode("First") { ShelfBoard = board };
        var second = new MediaNode("Second") { ShelfBoard = board };
        var root = new MediaNode("Root") { Children = [first, second] };
        Assert.True(ShelfTextureStore.IsUsedByBoard(texture.Path, null, [root]));
        first.ShelfBoard = null;
        Assert.True(ShelfTextureStore.IsUsedByBoard(texture.Path, null, [root]));
        second.ShelfBoard = null;
        Assert.True(ShelfTextureStore.IsUsedByBoard(texture.Path, board, [root]));
        Assert.False(ShelfTextureStore.IsUsedByBoard(texture.Path, null, [root]));
        Assert.True(File.Exists(ShelfTextureStore.Resolve(texture.Path)));
    }

    internal static MemoryStream Png()
    {
        using var pixels = new SKBitmap(32, 24);
        using var canvas = new SKCanvas(pixels);
        canvas.Clear(SKColors.DarkOrange);
        using var encoded = pixels.Encode(SKEncodedImageFormat.Png, 100);
        return new MemoryStream(encoded.ToArray());
    }
}
