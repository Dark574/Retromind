using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia;
using Avalonia.Media;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.GameSystems;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views.Shelf;

namespace Retromind.Tests.ViewModels;

public sealed class ShelfSystemPackagingTests
{
    [Fact]
    public void BundledProfilesMatchEveryCatalogIdAndContainValidValues()
    {
        Assert.Equal(111, GameSystemCatalog.All.Count);
        Assert.Equal(111, ShelfSystemPackaging.Bundled.Count);
        Assert.Equal(GameSystemCatalog.All.Select(system => system.Id).Order(StringComparer.Ordinal),
            ShelfSystemPackaging.Bundled.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(11, ShelfSystemPackaging.Models.Count);
        Assert.Equal(11, ShelfSystemPackaging.Bundled.Values.Select(value => value.Kind).Distinct().Count());
        Assert.All(ShelfSystemPackaging.Bundled.Values, value =>
        {
            Assert.Contains(value.Kind, ShelfSystemPackaging.Models);
            Assert.True(Enum.IsDefined(value.Format));
            Assert.True(value.PlasticColor == null || ShelfIds.IsPlasticColor(value.PlasticColor));
            Assert.True(value.Thickness == null || ShelfSystemPackaging.IsThickness(value.Thickness));
            if (value.PlasticColor != null)
                Assert.Contains(ShelfPackageModel.For(value.Kind).Material, new[] { ShelfMaterial.Plastic, ShelfMaterial.ClearPlastic });
        });
        Assert.Equal(new(ShelfPackageKind.Universal, ShelfPackageFormat.Square), ShelfSystemPackaging.DefaultFor("nintendo.game-boy"));
        Assert.Equal(new(ShelfPackageKind.Cassette, ShelfPackageFormat.Portrait), ShelfSystemPackaging.DefaultFor("sinclair.zx-spectrum"));
        Assert.Equal(new(ShelfPackageKind.Landscape), ShelfSystemPackaging.DefaultFor("nintendo.snes"));
        Assert.Equal(new(ShelfPackageKind.Jewel, PlasticColor: "#3575B4", Thickness: .105), ShelfSystemPackaging.DefaultFor("sega.dreamcast"));
        Assert.Equal(new(ShelfPackageKind.BigBox), ShelfSystemPackaging.DefaultFor("microsoft.ms-dos"));
    }

    [Fact]
    public void AllFormatsAreDerivedFromTheUnmodifiedModelAndStayOnTheBoard()
    {
        foreach (var kind in ShelfSystemPackaging.Models)
        {
            var original = ShelfPackageModel.For(kind).Size;
            var shorter = Math.Min(original.X, original.Y);
            var longer = Math.Max(original.X, original.Y);
            var square = MathF.Sqrt(original.X * original.Y);
            var artwork = new ShelfArtwork(kind);
            foreach (var format in Enum.GetValues<ShelfPackageFormat>().Concat(
                new[] { ShelfPackageFormat.Square, ShelfPackageFormat.Landscape, ShelfPackageFormat.Default }))
            {
                artwork = artwork with { Format = format };
                var package = ShelfPackageModel.Resolve(artwork);
                var (width, height) = format switch
                {
                    ShelfPackageFormat.Square => (square, square),
                    ShelfPackageFormat.Portrait => (shorter, longer),
                    ShelfPackageFormat.Landscape => (longer, shorter),
                    _ => (original.X, original.Y)
                };
                Assert.Equal(width, package.Size.X);
                Assert.Equal(height, package.Size.Y);
                Assert.Equal(original.Z, package.Size.Z);
                Assert.Equal(.244f, ShelfPackageModel.Resolve(artwork with { Thickness = .244 }).Size.Z);
                foreach (var (size, yaw, zoom) in new[]
                {
                    (new Size(128, 132), 40d, 1d),
                    (new Size(260, 254), 5d, 1.04),
                    (new Size(336, 312), 0d, 1.065)
                })
                {
                    var flat = ShelfDrawing.Fit(new Size(580, 720), new Rect(size));
                    var start = ShelfGeometry.Upright(size, flat, package, yaw, zoom, 0);
                    var box = ShelfGeometry.Upright(size, flat, package, yaw, zoom, 1);
                    Assert.Equal(flat.TopLeft.X, start.Front!.Value.Transform(default).X, 5);
                    Assert.NotEqual(start.Front, ShelfGeometry.Upright(size, flat, package, yaw, zoom, .56).Front);
                    Assert.InRange(Math.Abs(box.FrontAspect - width / height), 0, .001);
                    Assert.All(new[] { box.BackLeft, box.FrontLeft, box.FrontRight, box.BackRight }, point =>
                        Assert.InRange(point.Y, ShelfGeometry.BoardY(size, -.55), ShelfGeometry.BoardY(size, .46)));
                    Assert.InRange(Math.Abs(box.FrontLeft.Y - box.Front!.Value.Transform(new(0, 1)).Y), 0, .001);
                    Assert.InRange(Math.Abs(box.FrontRight.Y - box.Front.Value.Transform(new(1, 1)).Y), 0, .001);
                    Assert.InRange(Math.Abs(box.Front.Value.Transform(new(0, 1)).X - box.Front.Value.Transform(default).X), 0, .001);
                    var detail = ShelfGeometry.Project(package, size, 22, 10, 1).Single(face => face.Side == ShelfFace.Front);
                    Assert.True(detail.Projection.ContainsPerspective());
                }
            }
        }
    }

    [Fact]
    public async Task GameIdentityAndExplicitPropertiesResolveIndependentlyThroughMoves()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var game = new MediaItem("Actual game") { ShelfPackaging = new(PlasticColor: "#D39059") };
            var omitted = new MediaItem("SNES • GOG • Windows") { Platform = "SNES" };
            var nonGame = new MediaItem("Book") { ShelfPackaging = new(Kind: "hardcover") };
            var leaf = new MediaNode("Leaf") { Items = [game, nonGame] };
            var dreamcast = new MediaNode("Dreamcast") { GameSystemId = "  sega.dreamcast ", Children = [leaf] };
            var saturn = new MediaNode("Saturn") { GameSystemId = "sega.saturn" };
            var roots = new ObservableCollection<MediaNode> { dreamcast, saturn, new("No ID") { Items = [omitted] } };
            var settings = new ShelfSettings
            {
                SystemPackaging = new Dictionary<string, ShelfSystemPackagingOverride>
                {
                    ["sega.saturn"] = new(Orientation: "portrait"),
                    ["future.system"] = new(Kind: "jewel", Orientation: "square")
                }
            };
            var preferences = new DesktopShelfPreferences(() => roots, settings);
            var tracker = new LibraryChangeTracker(new MediaDataService(), (_, _) => { }, preferences.NotifyTreeChanged,
                null, null, () => Task.CompletedTask);
            tracker.Initialize(roots);
            tracker.ShelfAppearanceChanged += preferences.NotifyChanged;
            var appearanceChanges = 0;
            tracker.ShelfAppearanceChanged += () => appearanceChanges++;
            try
            {
                AssertGame(ShelfPackageKind.Jewel, ShelfPackageFormat.Default, .105);
                dreamcast.Children.Remove(leaf);
                saturn.Children.Add(leaf);
                AssertGame(ShelfPackageKind.Dvd, ShelfPackageFormat.Portrait, .13);
                game.ShelfPackaging = game.ShelfPackaging with { Orientation = "default" };
                AssertGame(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, .13);
                game.ShelfPackaging = game.ShelfPackaging with { Orientation = null };
                saturn.GameSystemId = "nintendo.ds-not-in-catalog";
                AssertGame(ShelfPackageKind.Universal, ShelfPackageFormat.Default, null);
                game.GameSystemId = " NINTENDO.POKEMON-MINI ";
                AssertGame(ShelfPackageKind.Universal, ShelfPackageFormat.Square, .09);
                game.GameSystemId = "future.system";
                AssertGame(ShelfPackageKind.Universal, ShelfPackageFormat.Default, null);
                game.GameSystemId = null;
                saturn.GameSystemId = "sega.saturn";
                AssertGame(ShelfPackageKind.Dvd, ShelfPackageFormat.Portrait, .13);
                preferences.UpdateSettings(settings with { AutomaticGamePackaging = false });
                AssertGame(ShelfPackageKind.Carton, ShelfPackageFormat.Default, null);
                preferences.UpdateSettings(settings);
                AssertGame(ShelfPackageKind.Dvd, ShelfPackageFormat.Portrait, .13);
                AssertGameWithoutId(omitted, ShelfPackageKind.Carton);
                AssertGameWithoutId(nonGame, ShelfPackageKind.Hardcover);
                Assert.Equal(7, appearanceChanges);
            }
            finally
            {
                tracker.StopTracking();
            }

            void AssertGame(ShelfPackageKind kind, ShelfPackageFormat format, double? thickness)
            {
                var inShelf = ShelfArtwork.For(game, preferences, false);
                Assert.Equal(inShelf, ShelfArtwork.For(game, preferences, true));
                Assert.Equal(kind, inShelf.Kind);
                Assert.Equal(format, inShelf.Format);
                Assert.Equal(thickness, inShelf.Thickness);
                Assert.Equal(Color.Parse("#D39059"), inShelf.PlasticColor);
            }

            void AssertGameWithoutId(MediaItem item, ShelfPackageKind kind)
            {
                var artwork = ShelfArtwork.For(item, preferences, false);
                Assert.Equal(kind, artwork.Kind);
                Assert.Equal(ShelfPackageFormat.Default, artwork.Format);
                Assert.Null(artwork.Thickness);
            }
        });
    }

    [Fact]
    public void PetSystemDefaultAndPackageShapeStayDistinctAfterSavingAndResetting()
    {
        var editor = new ShelfSystemSettingsViewModel(null);
        var pet = editor.All.Single(row => row.Id == "commodore.pet");
        Assert.Null(pet.Format!.Id);
        Assert.Equal(ShelfPackageFormat.Portrait, pet.Effective.Format);
        Assert.True(pet.FormatDefaultSuffix.Length > 0);

        pet.Format = ShelfSystemSettingsRow.Formats.Single(choice => choice.Id == "default");
        var package = ShelfPackageModel.For(pet.Effective.Kind).WithFormat(pet.Effective.Format).Size;
        Assert.True(package.X > package.Y);
        Assert.Empty(pet.FormatDefaultSuffix);
        var saved = editor.BuildOverrides();
        Assert.Equal("default", saved[pet.Id].Orientation);
        var reloaded = new ShelfSystemSettingsViewModel(saved).All.Single(row => row.Id == pet.Id);
        Assert.Equal(ShelfPackageFormat.Default, reloaded.Effective.Format);

        reloaded.Reset();
        Assert.Equal(ShelfPackageFormat.Portrait, reloaded.Effective.Format);
        Assert.Null(reloaded.BuildOverride());
    }

    [Fact]
    public void SystemEditorSearchAndResetKeepTheDraftSparseAndIndependent()
    {
        var initial = new Dictionary<string, ShelfSystemPackagingOverride>
        {
            ["sega.dreamcast"] = new(Orientation: "square", UseModelColor: true),
            ["future.system"] = new(Kind: "jewel")
        };
        var editor = new ShelfSystemSettingsViewModel(initial);
        Assert.Equal(111, editor.VisibleSystems.Count);
        editor.SearchText = "  SEGA.DREAMCAST ";
        var row = Assert.Single(editor.VisibleSystems);
        Assert.Same(row, editor.Selected);
        Assert.Null(row.Effective.PlasticColor);
        Assert.Equal(.105, row.Effective.Thickness);
        row.ColorSource = ShelfSystemSettingsRow.Sources[2];
        row.Color = "#ZZZZZZ";
        Assert.False(editor.CanApply);
        row.ChooseColor("#3575b4");
        Assert.True(editor.CanApply);
        row.ThicknessSource = ShelfSystemSettingsRow.Sources[1];
        Assert.Equal(new ShelfSystemPackagingOverride(Orientation: "square", UseModelThickness: true),
            editor.BuildOverrides()[row.Id]);
        row.Reset();
        Assert.Equal("#3575B4", row.Effective.PlasticColor);
        Assert.Equal(.105, row.Effective.Thickness);
        Assert.Equal("future.system", Assert.Single(editor.BuildOverrides()).Key);
        Assert.True(initial["sega.dreamcast"].UseModelColor);

        editor.SearchText = "game boy";
        Assert.Contains(editor.VisibleSystems, candidate => candidate.Id == "nintendo.game-boy");
        var gameBoy = editor.VisibleSystems.Single(candidate => candidate.Id == "nintendo.game-boy");
        gameBoy.Format = ShelfSystemSettingsRow.Formats.Single(choice => choice.Id == "default");
        var settings = new ShelfSettings { AutomaticGamePackaging = false, SystemPackaging = editor.BuildOverrides() };
        var saved = JsonSerializer.Serialize(settings);
        Assert.Contains("\"nintendo.game-boy\":{\"Orientation\":\"default\"}", saved);
        Assert.DoesNotContain("nintendo.snes", saved);
        var reloaded = JsonSerializer.Deserialize<ShelfSettings>(saved)!;
        Assert.False(reloaded.AutomaticGamePackaging);
        Assert.Equal(new(Orientation: "default"), reloaded.SystemPackaging!["nintendo.game-boy"]);
        editor.ResetAll();
        Assert.Empty(editor.BuildOverrides());
        editor.SearchText = "not-a-system";
        Assert.Empty(editor.VisibleSystems);
        Assert.Null(editor.Selected);
    }
}
