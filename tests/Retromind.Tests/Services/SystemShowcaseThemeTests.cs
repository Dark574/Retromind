using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Helpers.Video;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views;

namespace Retromind.Tests.Services;

public sealed class SystemShowcaseThemeTests
{
    private const string ShowcasePath = "SystemShowcase/theme.axaml";

    [Fact]
    public async Task PortableThemeDiscoveryOffersBothLayoutsWithTheSameSystemChoices()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Test.AppImage")));
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            AppPaths.EnsurePortableThemes();
            var choices = ThemeDiscovery.GetAvailableThemePaths();
            Assert.Contains("System/theme.axaml", choices);
            Assert.Contains(ShowcasePath, choices);
            Assert.Equal("System Showcase", StringConverters.ThemePathToFolderName.Convert(ShowcasePath, typeof(string), null,
                System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal(new[] { "Amiga", "C64", "Default", "GBA", "MAME", "MegaDrive", "PC", "PS1", "PS2", "SNES" },
                SystemThemeDiscovery.GetAvailableSystemThemes().Select(option => option.Id).Order(StringComparer.Ordinal));

            var theme = ThemeLoader.LoadTheme(ShowcasePath);
            Assert.Equal("System Showcase", theme.Name);
            Assert.Equal(NavigationPresentation.NodeBrowser, theme.NavigationPresentation);
            Assert.True(theme.SupportsHome);
            Assert.True(theme.PrimaryVideoEnabled);
            Assert.False(theme.SecondaryVideoEnabled);
            Assert.True(ThemeProperties.GetUseSharedSystemPreview(theme.View));
            Assert.Equal(SystemPreviewLayout.Showcase, ThemeProperties.GetSystemPreviewLayout(theme.View));
            Assert.Equal(SystemPreviewLayout.Navigator,
                ThemeProperties.GetSystemPreviewLayout(ThemeLoader.LoadTheme("System/theme.axaml").View));
        });
    }

    [Fact]
    public async Task ShowcaseCentersTheIdentityAndDescriptionAsOneBlock() =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var node = new MediaNode("Handheld")
            {
                Description = string.Join('\n', Enumerable.Repeat("Original description", 30))
            };
            var showcase = new SystemPreviewView(SystemResources.Default, node, SystemPreviewLayout.Showcase);
            var title = Assert.Single(showcase.GetLogicalDescendants().OfType<TextBlock>(), text => text.Text == node.Name);
            var titleArea = Assert.IsType<Grid>(title.Parent);
            var description = showcase.DescriptionScroll;
            var identity = Assert.IsAssignableFrom<Panel>(description.Parent);
            Assert.Equal(28, Assert.IsType<TextBlock>(description.Content).FontSize);

            // Measure the panel with fixed content sizes in the managed test dispatcher,
            // which has no window templates or text renderer.
            titleArea.Children.Clear();
            titleArea.Height = 100;
            description.MinHeight = 400;
            var reference = new Size(740, 978);
            identity.Measure(reference);
            identity.Arrange(new Rect(reference));

            var spaceBelow = identity.Bounds.Height - description.Bounds.Bottom - description.Margin.Bottom;
            Assert.InRange(titleArea.Bounds.Y, 210, 211);
            Assert.InRange(Math.Abs(titleArea.Bounds.Y - spaceBelow), 0, 1);
            Assert.Equal(400, description.Bounds.Height);
            Assert.Equal(730, description.Bounds.Width);
            Assert.False(ScrollViewerBehaviors.GetAutoVerticalScrollLoop(description));
        });

    [Fact]
    public async Task ShowcaseUsesTheSharedC64OpeningAndProportionalCrop()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Test.AppImage")));
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            AppPaths.EnsurePortableThemes();
            var c64 = new MediaNode("Commodore 64") { SystemPreviewThemeId = "C64" };
            using var fixture = new BigModeNavigationFixture([c64], NavigationPresentation.NodeBrowser);
            var theme = ThemeLoader.LoadTheme(ShowcasePath);
            ManagedCursorFactory.EnsureRegistered();
            var host = new BigModeHostView { DataContext = fixture.Vm };
            host.SetThemeContent(theme.View, theme);
            try
            {
                var layout = theme.View.FindControl<ContentControl>("SystemLayoutHost")!;
                var stage = Assert.IsType<SystemPreviewView>(layout.Content).Stage;
                var video = Assert.IsType<CrossfadeVideoSurfaceControl>(stage.VideoSlot.Child);
                Assert.Equal(Stretch.UniformToFill, video.Stretch);
                Assert.Same(fixture.Vm.MainVideoSurfaceA, video.SurfaceA);
                var clip = Assert.IsType<RectangleGeometry>(Assert.IsType<Grid>(stage.VideoSlot.Parent).Clip);
                Assert.Equal(new Rect(0, 0, 650, 474), clip.Rect);
            }
            finally
            {
                host.RetireThemeContent();
                host.DataContext = null;
            }
        });
    }

    [Fact]
    public async Task ShelfAndMixedPreviewShareSelectionAndTheExistingVideoControl()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Test.AppImage")));
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            AppPaths.EnsurePortableThemes();
            var description = string.Join('\n', Enumerable.Repeat("Original description", 30));
            var child = new MediaNode("Handheld") { SystemPreviewThemeId = "GBA", Description = description };
            var media = new MediaItem("Book");
            var root = new MediaNode("Library") { Children = [child], Items = [media] };
            using var fixture = new BigModeNavigationFixture([root], NavigationPresentation.NodeBrowser);
            fixture.Session.ActivateSelected();
            var theme = ThemeLoader.LoadTheme(ShowcasePath);
            ManagedCursorFactory.EnsureRegistered();
            var host = new BigModeHostView { DataContext = fixture.Vm };
            host.SetThemeContent(theme.View, theme);
            try
            {
                var shelf = theme.View.FindControl<ListBox>("SystemShowcaseShelf")!;
                var panel = Assert.IsType<VirtualizingStackPanel>(shelf.ItemsPanel!.Build());
                Assert.Equal(Orientation.Horizontal, panel.Orientation);
                Assert.True(ListBoxBehaviors.GetScrollWheelHorizontally(shelf));
                Assert.True(ListBoxBehaviors.GetCenterSelectedItemHorizontally(shelf));
                Assert.Equal(2, shelf.ItemCount);

                var layout = theme.View.FindControl<ContentControl>("SystemLayoutHost")!;
                var preview = Assert.IsType<SystemPreviewView>(layout.Content);
                Assert.Equal(1, Grid.GetColumn(preview.Stage));
                Assert.Equal(description, Assert.IsType<TextBlock>(preview.DescriptionScroll.Content).Text);
                var video = Assert.IsType<CrossfadeVideoSurfaceControl>(preview.Stage.VideoSlot.Child);
                Assert.Equal(Stretch.UniformToFill, video.Stretch);
                Assert.Same(fixture.Vm.MainVideoSurfaceA, video.SurfaceA);

                shelf.SelectedItem = fixture.Vm.NavigationEntries[1];
                Assert.Same(media, fixture.Vm.SelectedItem);
                var mediaPreview = Assert.IsType<BigModeMediaPreviewView>(layout.Content);
                Assert.Same(video, mediaPreview.FindControl<Border>("VideoSlot")!.Child);
                Assert.Null(preview.Stage.VideoSlot.Child);

                fixture.Vm.ExitBigModeCommand.Execute(null);
                fixture.Vm.PlayCurrentCommand.Execute(null);
                Assert.Same(media, fixture.Vm.SelectedItem);
                Assert.Same(fixture.Vm.SelectedEntry, shelf.SelectedItem);

                fixture.Session.TrySelect(0);
                fixture.Session.ActivateSelected();
                Assert.True(fixture.Vm.IsNavigationEmpty);
                var transition = Assert.IsType<Grid>(layout.Content);
                var empty = Assert.IsType<SystemPreviewView>(transition.Children[^1]);
                Assert.Single(empty.GetLogicalDescendants().OfType<PathIcon>());
                Assert.False(fixture.Vm.CanShowVideo);
            }
            finally
            {
                host.RetireThemeContent();
                host.DataContext = null;
            }
        });
    }

    [Fact]
    public async Task UniversalShowcaseCanUseAnExistingMediaScreenshot()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Test.AppImage")));
        temp.CreateFile("Library/screenshot.png", "path fixture");
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var item = new MediaItem("Video")
            {
                Assets = [new MediaAsset { Type = AssetType.Screenshot, RelativePath = "Library/screenshot.png" }]
            };
            var node = new MediaNode("Archive") { Items = [new MediaItem("Without artwork"), item] };
            var showcase = new SystemPreviewView(SystemResources.Default, node, SystemPreviewLayout.Showcase);
            var navigator = new SystemPreviewView(SystemResources.Default, node, SystemPreviewLayout.Navigator);
            Assert.Single(showcase.Stage.GetLogicalDescendants().OfType<Image>());
            Assert.Empty(navigator.Stage.GetLogicalDescendants().OfType<Image>());
        });
    }

    [Fact]
    public async Task ActivatingTheParentalFilterReplacesProtectedFallbackArtwork()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Test.AppImage")));
        temp.CreateFile("Library/protected.png", "path fixture");
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            AppPaths.EnsurePortableThemes();
            var node = new MediaNode("Library")
            {
                Items = [new MediaItem("Unrestricted"), new MediaItem("Protected")
                {
                    IsProtected = true,
                    Assets = [new MediaAsset { Type = AssetType.Wallpaper, RelativePath = "Library/protected.png" }]
                }]
            };
            using var fixture = new BigModeNavigationFixture([node], NavigationPresentation.NodeBrowser);
            var theme = ThemeLoader.LoadTheme(ShowcasePath);
            ManagedCursorFactory.EnsureRegistered();
            var host = new BigModeHostView { DataContext = fixture.Vm };
            host.SetThemeContent(theme.View, theme);
            try
            {
                var layout = theme.View.FindControl<ContentControl>("SystemLayoutHost")!;
                var before = Assert.IsType<SystemPreviewView>(layout.Content);
                Assert.Single(before.Stage.GetLogicalDescendants().OfType<Image>());
                fixture.Vm.SetParentalFilterActive(true);
                var after = Assert.IsType<SystemPreviewView>(layout.Content);
                Assert.NotSame(before, after);
                Assert.Empty(after.Stage.GetLogicalDescendants().OfType<Image>());
                Assert.Single(after.Stage.GetLogicalDescendants().OfType<PathIcon>());
            }
            finally
            {
                host.RetireThemeContent();
                host.DataContext = null;
            }
        });
    }

    [Fact]
    public async Task CustomizedPortableAxamlKeepsItsOwnPreviewAndVideoSlot()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Test.AppImage")));
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            AppPaths.EnsurePortableThemes();
            var systemTheme = temp.GetPath("Themes", "System", "PS1", "theme.axaml");
            File.AppendAllText(systemTheme, "<!-- locally customized -->");
            var node = new MediaNode("Customized system") { SystemPreviewThemeId = "PS1" };
            using var fixture = new BigModeNavigationFixture([node], NavigationPresentation.NodeBrowser);
            var theme = ThemeLoader.LoadTheme(ShowcasePath);
            ManagedCursorFactory.EnsureRegistered();
            var host = new BigModeHostView { DataContext = fixture.Vm };
            host.SetThemeContent(theme.View, theme);
            try
            {
                var content = theme.View.FindControl<ContentControl>("SystemLayoutHost")!;
                var legacy = Assert.IsAssignableFrom<Control>(content.Content);
                Assert.IsNotType<SystemPreviewView>(legacy);
                Assert.Same(node, ThemeProperties.GetSystemPreviewNode(legacy));
                var video = Assert.IsType<CrossfadeVideoSurfaceControl>(legacy.FindControl<Border>("SystemPrimaryVideoSlot")!.Child);
                Assert.Equal(Stretch.UniformToFill, video.Stretch);
            }
            finally
            {
                host.RetireThemeContent();
                host.DataContext = null;
            }
        });
    }
}
