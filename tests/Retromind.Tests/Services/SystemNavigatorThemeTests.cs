using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Helpers.Video;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.BigMode;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views;

namespace Retromind.Tests.Services;

public sealed class SystemNavigatorThemeTests
{
    [Fact]
    public async Task RapidSelectionKeepsTwoScenesAtMostAndMovesTheSharedVideoControl()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Test.AppImage")));
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var c64 = new MediaNode("C64") { SystemPreviewThemeId = "C64" };
            var gba = new MediaNode("GBA") { SystemPreviewThemeId = "GBA" };
            var nodes = new[] { "Amiga", "MAME", "MegaDrive", "PC", "PS1", "PS2", "SNES", "Default", "Missing" }
                .Select(id => new MediaNode(id) { SystemPreviewThemeId = id });
            using var fixture = new BigModeNavigationFixture([c64, gba, .. nodes], NavigationPresentation.NodeBrowser);
            AppPaths.EnsurePortableThemes();
            var theme = ThemeLoader.LoadTheme("System/theme.axaml");
            Assert.Equal("System Navigator", theme.Name);
            Assert.True(ThemeProperties.GetUseSharedSystemPreview(theme.View));
            ManagedCursorFactory.EnsureRegistered();
            var host = new BigModeHostView { DataContext = fixture.Vm };
            host.SetThemeContent(theme.View, theme);
            try
            {
                Assert.True(theme.View.FindControl<ListBox>("SystemNavigatorList")!.IsHitTestVisible);
                var layout = theme.View.FindControl<ContentControl>("SystemLayoutHost")!;
                var initial = Assert.IsType<SystemPreviewView>(layout.Content);
                var video = Assert.IsType<CrossfadeVideoSurfaceControl>(initial.Stage.VideoSlot.Child);
                Assert.Equal(Stretch.UniformToFill, video.Stretch);
                Assert.Same(fixture.Vm.MainVideoSurfaceA, video.SurfaceA);

                fixture.Session.TrySelect(1);
                var stack = Assert.IsType<Grid>(layout.Content);
                var next = Assert.IsType<SystemPreviewView>(stack.Children[^1]);
                Assert.Equal(Stretch.UniformToFill, video.Stretch);
                Assert.Same(video, next.Stage.VideoSlot.Child);
                Assert.Null(initial.Stage.VideoSlot.Child);

                for (var i = 0; i < 44; i++)
                {
                    fixture.Session.TrySelect(i % 11);
                    Assert.Same(stack, layout.Content);
                    Assert.Equal(2, stack.Children.Count);
                    Assert.IsType<SystemPreviewView>(stack.Children[0]);
                    Assert.Same(video, Assert.IsType<SystemPreviewView>(stack.Children[1]).Stage.VideoSlot.Child);
                }

                Assert.Same(video, ((SystemPreviewView)stack.Children[^1]).Stage.VideoSlot.Child);
                Assert.Equal(Stretch.UniformToFill, video.Stretch);
                typeof(BigModeHostView).GetMethod("FinishSystemTransition", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(host, null);
                Assert.Single(stack.Children);
            }
            finally
            {
                host.RetireThemeContent();
                host.DataContext = null;
            }
        });
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(3840, 2160)]
    public async Task HardwareSurfaceUsesOneScaleForTheFrameAndItsScreen(int width, int height) =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var resources = Assert.IsType<SystemResources>(
                SystemResourceCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Themes"), "GBA"));
            var stage = new SystemHardwareStage(resources, artwork: null);
            var extent = new Size(width, height);
            stage.Measure(extent);
            stage.Arrange(new Rect(extent));
            var surface = Assert.IsType<Canvas>(stage.Child);
            var aperture = Assert.IsType<Grid>(stage.VideoSlot.Parent);
            Assert.Same(surface, aperture.Parent);
            Assert.Equal(414, Canvas.GetLeft(aperture));
            Assert.Equal(267, Canvas.GetTop(aperture));
            Assert.Equal(708, aperture.Bounds.Width);
            Assert.Equal(472, aperture.Bounds.Height);
            Assert.Equal(15, Assert.IsType<RectangleGeometry>(aperture.Clip).RadiusX);
            Assert.True(Assert.Single(surface.Children.OfType<Image>()).ZIndex < aperture.ZIndex);
        });

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(2560, 1440)]
    [InlineData(3840, 2160)]
    public async Task ConvertedStagesUseReferenceClipsAndKeepPortalLayersBehindVideo(int width, int height) =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            foreach (var id in new[] { "Amiga", "MAME", "MegaDrive", "PC", "PS1", "PS2", "SNES" })
            {
                var resources = Assert.IsType<SystemResources>(
                    SystemResourceCatalog.Load(Path.Combine(AppContext.BaseDirectory, "Themes"), id));
                var stage = new SystemHardwareStage(resources, artwork: null);
                var viewport = new Size(width, height);
                stage.Measure(viewport);
                stage.Arrange(new Rect(viewport));

                var canvas = Assert.IsType<Canvas>(stage.Child);
                var aperture = Assert.IsType<Grid>(stage.VideoSlot.Parent);
                var screen = resources.Screen;
                var clip = Assert.IsType<RectangleGeometry>(aperture.Clip);
                Assert.Equal(new Rect(0, 0, screen.Width, screen.Height), clip.Rect);
                Assert.Equal(screen.X, Canvas.GetLeft(aperture));
                Assert.Equal(screen.Y, Canvas.GetTop(aperture));
                Assert.Equal(screen.Width, stage.VideoSlot.Bounds.Width);
                Assert.Equal(screen.Height, stage.VideoSlot.Bounds.Height);
                var layers = canvas.Children.OfType<Border>().ToArray();
                Assert.Equal(id == "PS2" ? 6 : 0, layers.Length);
                Assert.All(layers, layer => Assert.True(layer.ZIndex < aperture.ZIndex));
                Assert.All(canvas.Children.OfType<Image>(), image => Assert.True(image.ZIndex > aperture.ZIndex));
            }
        });

    [Fact]
    public async Task InvalidResourceAndLegacyLayoutUseUniversalPreviewWithFullText()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Test.AppImage")));
        temp.CreateFile("Themes/SystemResources/Invalid/system.json", "{}");
        temp.CreateFile("Themes/System/Invalid/theme.axaml", "<invalid>");
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var description = string.Join('\n', Enumerable.Repeat("Long description", 30));
            var node = new MediaNode("Custom media") { SystemPreviewThemeId = "Invalid", Description = description };
            using var fixture = new BigModeNavigationFixture([node], NavigationPresentation.NodeBrowser);
            AppPaths.EnsurePortableThemes();
            var theme = ThemeLoader.LoadTheme("System/theme.axaml");
            ManagedCursorFactory.EnsureRegistered();
            var host = new BigModeHostView { DataContext = fixture.Vm };
            host.SetThemeContent(theme.View, theme);
            try
            {
                var preview = Assert.IsType<SystemPreviewView>(
                    theme.View.FindControl<ContentControl>("SystemLayoutHost")!.Content);
                Assert.Equal(description, Assert.IsType<TextBlock>(preview.DescriptionScroll.Content).Text);
                Assert.Empty(preview.GetLogicalDescendants().OfType<ListBox>());
                Assert.False(ScrollViewerBehaviors.GetAutoVerticalScrollLoop(preview.DescriptionScroll));
                fixture.Session.ActivateSelected();
                Assert.True(fixture.Vm.IsNavigationEmpty);
                var transition = Assert.IsType<Grid>(theme.View.FindControl<ContentControl>("SystemLayoutHost")!.Content);
                Assert.IsType<SystemPreviewView>(transition.Children[^1]);
                Assert.False(fixture.Vm.CanShowVideo);
            }
            finally
            {
                host.RetireThemeContent();
                host.DataContext = null;
            }
        });
    }
}
