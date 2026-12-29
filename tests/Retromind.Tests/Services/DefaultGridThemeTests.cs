using Avalonia.Controls;
using Avalonia;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.BigMode;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views;
using Direction = Retromind.Services.GamepadService.GamepadDirection;

namespace Retromind.Tests.Services;

public sealed class DefaultGridThemeTests
{
    [Fact]
    public async Task DefaultLoadsTheApprovedVirtualizedGrid()
    {
        var themes = Path.Combine(AppContext.BaseDirectory, "Themes");
        var defaultTheme = File.ReadAllText(Path.Combine(themes, "Default", "theme.axaml"));
        using var directory = new TemporaryDirectory();
        directory.CreateFile("Themes/Default/theme.axaml", defaultTheme);
        using var environment = new EnvironmentVariableScope(("APPIMAGE", directory.GetPath("Retromind.AppImage")));
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            Assert.NotNull(AvaloniaRuntimeXamlLoader.Parse<Control>(defaultTheme));
            Assert.Equal(["Default/theme.axaml"], ThemeDiscovery.GetAvailableThemePaths());
            var theme = ThemeLoader.LoadTheme("Default/theme.axaml");
            Assert.Equal("Default", theme.Name);
            Assert.Equal(NavigationPresentation.MixedEntries, theme.NavigationPresentation);
            Assert.True(theme.SupportsHome);
            Assert.Equal(SceneMotionMode.Full, SceneMotion.GetMode(theme.View));
            using var scene = SceneTransition.Create(theme.View);
            Assert.NotNull(scene);
            Assert.True(theme.PrimaryVideoEnabled);
            Assert.False(theme.SecondaryVideoEnabled);
            Assert.True(ThemeProperties.GetProvidesEmptyState(theme.View));
            Assert.Equal("UniformToFill", ThemeProperties.GetVideoStretchMode(theme.View));
            var videoSlot = theme.View.FindControl<Border>(theme.VideoSlotName);
            Assert.NotNull(videoSlot);
            Assert.True(videoSlot.FindAncestorOfType<Border>()?.ClipToBounds);
            var grid = theme.View.FindControl<BigModeCoverGrid>("CoverGrid")!;
            Assert.True(grid.EnableGridNavigation);
            Assert.IsType<VirtualizingStackPanel>(grid.ItemsPanel!.Build());
            Assert.False(ThemeProperties.GetUseHostListGuardrails(grid));
            Assert.False(ThemeProperties.GetUseHostSelectionEffects(grid));
            var wallpaper = SceneMotion.GetLayer(theme.View.FindControl<Control>("WallpaperImage")!);
            var light = SceneMotion.GetLayer(theme.View.FindControl<Control>("AmbientLightLayer")!);
            var logo = SceneMotion.GetLayer(theme.View.FindControl<Control>("PreviewLogo")!);
            Assert.True(wallpaper!.CoverViewport);
            Assert.Equal(new Vector(48, 48), wallpaper.Distance);
            Assert.Equal(400, wallpaper.DurationMs);
            Assert.Equal(new Vector(72, 72), light!.Distance);
            Assert.True(logo!.SlideCrossfade);
            Assert.Equal(new Vector(32, 32), logo.Distance);
            Assert.Equal(300, logo.DurationMs);
            Assert.IsType<Avalonia.Animation.Easings.CubicEaseOut>(logo.Easing);

            var tile = Assert.IsType<CoverGridTile>(grid.TileTemplate!.Build(null));
            Assert.Contains("gallery-tile", tile.Classes);
            var cover = Assert.IsType<Border>(tile.Child);
            var badges = Assert.Single(Assert.IsType<Grid>(cover.Child).Children.OfType<Canvas>());
            var badge = Assert.IsType<Border>(badges.Children.Single(control => control.Name == "FavoriteBadge"));
            var favorite = new MediaItem("Favorite") { IsFavorite = true };
            var other = new MediaItem("Other");
            var category = new MediaNode("Category") { Items = [favorite, other] };
            using var fixture = new BigModeNavigationFixture([category]);
            fixture.Session.ActivateSelected();
            tile.DataContext = fixture.Vm.NavigationEntries[0];
            Assert.True(badge.IsVisible);
            favorite.IsFavorite = false;
            Assert.False(badge.IsVisible);
            favorite.IsFavorite = true;
            tile.DataContext = null;
            tile.DataContext = fixture.Vm.NavigationEntries[1];
            Assert.False(badge.IsVisible);
        });
    }

    [Fact]
    public async Task FolderBadgeHidesOnlyWhenTheCategoryTileShowsALoadedLogo()
    {
        using var directory = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", directory.GetPath("Retromind.AppImage")));
        var themePath = Path.Combine(AppContext.BaseDirectory, "Themes", "Default", "theme.axaml");
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var view = AvaloniaRuntimeXamlLoader.Parse<Control>(File.ReadAllText(themePath));
            var grid = view.FindControl<BigModeCoverGrid>("CoverGrid")!;
            var tile = Assert.IsType<CoverGridTile>(grid.TileTemplate!.Build(null));
            var content = Assert.IsType<Grid>(Assert.IsType<Border>(tile.Child).Child);
            var artwork = Assert.Single(content.Children.OfType<Image>());
            var badge = Assert.IsType<Border>(Assert.Single(content.Children.OfType<Canvas>())
                .Children.Single(child => child.Name == "FolderBadge"));
            var category = new MediaNode("Category")
            {
                Assets = [new MediaAsset { Type = AssetType.Logo, RelativePath = "logo.png" }]
            };
            var entry = new BigModeNodeNavigationEntry(category, category.Id, null);
            Assert.True(entry.HasNodeLogoFallback);

            tile.DataContext = entry;
            Assert.True(badge.IsVisible);
            AsyncImageHelper.SetIsLoaded(artwork, true);
            Assert.False(badge.IsVisible);

            var withCover = new MediaNode("Cover")
            {
                Assets = [new MediaAsset { Type = AssetType.Cover, RelativePath = "cover.png" }]
            };
            tile.DataContext = new BigModeNodeNavigationEntry(withCover, withCover.Id, null);
            AsyncImageHelper.SetIsLoaded(artwork, true);
            Assert.True(badge.IsVisible);

            tile.DataContext = new BigModeMediaNavigationEntry(new MediaItem("Media"), "media", category);
            Assert.False(badge.IsVisible);

            var fallback = new MediaNode("No artwork");
            tile.DataContext = new BigModeNodeNavigationEntry(fallback, fallback.Id, null);
            Assert.True(badge.IsVisible);
        });
    }

    [Fact]
    public async Task BackAtRootKeepsTheDefaultGridSelectionAndPreviewGeneration()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Themes", "Default", "theme.axaml");
            var root = AvaloniaRuntimeXamlLoader.Parse<Control>(File.ReadAllText(path));
            var theme = new Theme(root, new ThemeSounds(), AppContext.BaseDirectory,
                primaryVideoEnabled: true, secondaryVideoEnabled: false);
            using var fixture = new BigModeNavigationFixture([new MediaNode("Category"), new MediaNode("Other")]);
            fixture.Set("_theme", theme);
            var generation = fixture.SeedPreview("category.mp4").Generation;
            var vm = fixture.Vm;
            var entries = vm.NavigationEntries;
            var selected = vm.SelectedEntry;
            var exits = 0;
            vm.RequestClose += () => { exits++; return Task.CompletedTask; };
            var selectionChanges = 0;
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(vm.SelectedEntry)) selectionChanges++;
            };
            vm.IsInAttractMode = true;

            for (var index = 0; index < 12; index++) vm.BackCommand.Execute(null);

            Assert.False(vm.IsInAttractMode);
            Assert.Equal(0, exits);
            Assert.Equal(0, selectionChanges);
            Assert.Same(entries, vm.NavigationEntries);
            Assert.Same(selected, vm.SelectedEntry);
            Assert.Equal(generation, fixture.Preview.Generation);
            Assert.Equal(SceneMotionMode.Full, SceneMotion.GetMode(root));
        });
    }

    [Fact]
    public async Task SharedCursorRetainsPreferredColumnAndProducesViewportPages()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var empty = new MediaNode("Empty");
            var root = new MediaNode("Mixed")
            {
                Children = [empty],
                Items = new(Enumerable.Range(1, 13).Select(index => new MediaItem($"Media {index:00}")))
            };
            using var fixture = new BigModeNavigationFixture([root]);
            var vm = fixture.Vm;
            fixture.Session.ActivateSelected();
            var owner = new object();
            vm.SetGridNavigation(owner, columns: 4, pageRows: 2);
            var projection = vm.NavigationEntries;
            vm.SelectedEntryIndex = 3;
            Direction? publishedDirection = null;
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(vm.SelectedEntry))
                    publishedDirection = vm.SelectionDirection;
            };

            vm.NavigateFromKeyboard(Direction.Right);
            Assert.Equal(3, vm.SelectedEntryIndex);
            vm.NavigatePage(1);
            Assert.Equal(11, vm.SelectedEntryIndex);
            Assert.Equal(Direction.Down, publishedDirection);
            vm.NavigateFromKeyboard(Direction.Down);
            Assert.Equal(13, vm.SelectedEntryIndex);
            vm.NavigateFromKeyboard(Direction.Up);
            Assert.Equal(11, vm.SelectedEntryIndex);
            Assert.Same(projection, vm.NavigationEntries);

            vm.SelectedEntry = projection[12];
            Assert.Null(publishedDirection);
            vm.NavigateFromKeyboard(Direction.Up);
            Assert.Equal(8, vm.SelectedEntryIndex);
            vm.NavigatePage(-1);
            Assert.Same(empty, vm.SelectedCategory);
            vm.PlayCurrentCommand.Execute(null);
            Assert.True(vm.IsNavigationEmpty);
            vm.NavigateFromKeyboard(Direction.Down);
            Assert.Equal(-1, vm.SelectedEntryIndex);
            vm.ExitBigModeCommand.Execute(null);
            Assert.Same(empty, vm.SelectedCategory);

            vm.ClearGridNavigation(new object());
            vm.NavigateFromKeyboard(Direction.Down);
            Assert.Equal(4, vm.SelectedEntryIndex);
            vm.ClearGridNavigation(owner);
            vm.NavigateFromKeyboard(Direction.Down);
            Assert.Equal(5, vm.SelectedEntryIndex);
        });
    }
}
