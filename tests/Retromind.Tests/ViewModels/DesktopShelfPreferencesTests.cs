using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Media;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views.Shelf;

namespace Retromind.Tests.ViewModels;

public sealed class DesktopShelfPreferencesTests
{
    [Fact]
    public async Task ShelfPackagingAndBoardsResolveIndependentlyThroughMovesAndReset()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var item = new MediaItem("Book") { ShelfPackaging = new(PlasticColor: "#346abc") };
            ShelfArtwork.SetPreview(item, new(ShelfPackageKind.Manga, Box: "/preview.png", Pages: 240));
            var leaf = new MediaNode("Leaf")
            {
                Items = [item],
                ShelfPackaging = new(Kind: "unknown", Thickness: .19)
            };
            var middle = new MediaNode("Middle")
            {
                Children = [leaf],
                ShelfBoard = new("none"),
                ShelfPackaging = new(PlasticColor: "#000000")
            };
            var root = new MediaNode("Root")
            {
                Children = [middle],
                ShelfView = "3d",
                ShelfBoard = new("oak"),
                ShelfPackaging = new(Kind: "bluray"),
                ShelfPreferOriginal = false
            };
            var other = new MediaNode("Other") { ShelfPackaging = new(Kind: "jewel") };
            ObservableCollection<MediaNode> roots = [root, other];
            var preferences = new DesktopShelfPreferences(() => roots, new() { Board = new("white") });

            var first = ShelfArtwork.For(item, preferences, detail: false);
            Assert.Equal(ShelfPackageKind.BluRay, first.Kind);
            Assert.Equal(Color.Parse("#346abc"), ShelfPackageModel.Resolve(first).Shell);
            Assert.Equal(.19f, ShelfPackageModel.Resolve(first).Size.Z);
            Assert.Null(first.Box);
            Assert.Equal("/preview.png", ShelfArtwork.For(item, preferences, detail: true).Box);
            Assert.Equal("none", preferences.BoardFor(leaf)!.Kind);
            Assert.Null(leaf.ShelfView);

            root.ShelfPackaging = new(Kind: "dvd");
            preferences.NotifyChanged();
            Assert.Equal(ShelfPackageKind.Dvd, ShelfArtwork.For(item, preferences, detail: false).Kind);
            middle.ShelfBoard = null;
            Assert.Equal("oak", preferences.BoardFor(leaf)!.Kind);
            middle.Children.Remove(leaf);
            other.Children.Add(leaf);
            preferences.NotifyTreeChanged();
            Assert.Equal("white", preferences.BoardFor(leaf)!.Kind);
            Assert.Equal(ShelfPackageKind.Jewel, ShelfArtwork.For(item, preferences, detail: false).Kind);
            Assert.Equal("/preview.png", ShelfArtwork.For(item, preferences, detail: false).Box);

            other.ShelfPackaging = null;
            leaf.ShelfPackaging = null;
            var inheritedDefault = ShelfArtwork.For(item, preferences, detail: false);
            var package = ShelfPackageModel.Resolve(inheritedDefault);
            Assert.Equal(ShelfPackageKind.Manga, inheritedDefault.Kind);
            Assert.Equal(ShelfPackageModel.For(ShelfPackageKind.Manga).Shell, package.Shell);
            Assert.NotEqual(ShelfPackageModel.For(ShelfPackageKind.Manga).Size.Z, package.Size.Z);
            Assert.Equal(ShelfPackageKind.Carton, ShelfArtwork.For(new MediaItem(), preferences, detail: false).Kind);
        });
    }

    [Fact]
    public async Task ShelfOverridesSurviveSnapshotAndRestoreWhileOldAndUnknownValuesFallBack()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var storage = new MediaDataService();
        var old = MediaDataService.ReadValidatedLibrary("""[{"Name":"Old","Items":[{"Title":"Game"}]}]""");
        Assert.Null(old[0].ShelfView);
        Assert.Null(old[0].Items[0].ShelfPackaging);
        var preferences = new DesktopShelfPreferences(() => old,
            JsonSerializer.Deserialize<AppSettings>("""{"Shelf":{"Board":{"Kind":"unsupported"},"Motion":"broken"}}""")!.Shelf);
        Assert.Null(preferences.Motion);
        Assert.Equal(ShelfBoardKind.Walnut, ShelfBoardStyle.For(old[0], preferences).Kind);

        old[0].ShelfView = "3d";
        old[0].ShelfPackaging = new(Kind: "dvd");
        old[0].ShelfBoard = new("black");
        old[0].ShelfPreferOriginal = false;
        old[0].Items[0].ShelfPackaging = new(PlasticColor: "#123456", Orientation: "default");
        var snapshot = storage.CreateSnapshot(old);
        old[0].Items[0].ShelfPackaging = null;
        old[0].ShelfBoard = null;

        await storage.RestoreJsonAsync(storage.Serialize(snapshot));
        var restored = await new MediaDataService().LoadAsync();
        Assert.Equal("3d", restored[0].ShelfView);
        Assert.Equal("black", restored[0].ShelfBoard!.Kind);
        Assert.Equal("dvd", restored[0].ShelfPackaging!.Kind);
        Assert.False(restored[0].ShelfPreferOriginal);
        Assert.Equal("#123456", restored[0].Items[0].ShelfPackaging!.PlasticColor);
        Assert.Equal("default", restored[0].Items[0].ShelfPackaging!.Orientation);
        Assert.Null(restored[0].Items[0].ShelfPackaging!.Kind);
    }
}
