using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Retromind.Extensions;
using Retromind.Models;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views.Shelf;

namespace Retromind.Tests.Views;

public sealed class ShelfInspectorOverlayTests
{
    [Theory]
    [InlineData((int)SceneMotionMode.Full, 0)]
    [InlineData((int)SceneMotionMode.Reduced, 0)]
    [InlineData((int)SceneMotionMode.Off, 1)]
    public Task OverlayAndScrimHaveTheCorrectOpacityBeforeTheFirstLayout(int motion, double opacity) =>
        AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var windows = new ManagedTestWindows(_ => { });
            var content = new Border();
            var manager = new VisualLayerManager { EnableOverlayLayer = true, Child = content };
            var layer = OverlayLayer.GetOverlayLayer(content);
            Assert.NotNull(layer);
            var closed = 0;
            var overlay = new ShelfInspectorOverlay(windows.Owner, layer, new MediaItem("Ace of Aces"),
                new Point(140, 180), (SceneMotionMode)motion, () => closed++);
            Assert.Equal(opacity, overlay.Opacity);

            layer.Children.Add(overlay);
            Assert.Equal(opacity, overlay.Opacity);
            overlay.Close();
            Assert.Empty(layer.Children);
            Assert.Equal(1, closed);
        });
}
