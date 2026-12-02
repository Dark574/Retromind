using Avalonia;
using Retromind.Extensions;
using Retromind.Helpers;
using Direction = Retromind.Services.GamepadService.GamepadDirection;

namespace Retromind.Tests.Helpers;

public sealed class SceneMotionTests
{
    [Theory]
    [InlineData(Direction.Left, -12, 0)]
    [InlineData(Direction.Right, 12, 0)]
    [InlineData(Direction.Up, 0, -20)]
    [InlineData(Direction.Down, 0, 20)]
    [InlineData(null, 0, 0)]
    public void FullMotionUsesTheInputDirectionAndKeepsTheViewportCovered(Direction? direction, double x, double y)
    {
        var layer = new SceneMotionLayer { Distance = new Vector(12, 20), CoverViewport = true };
        var result = ThemeTransitionHelper.ResolveSceneTransform(
            layer, SceneMotionMode.Full, SceneTransition.DirectionVector(direction), new Size(1920, 1080));

        Assert.Equal(new Vector(x, y), result.Offset);
        Assert.True(result.Scale >= 1 + 2 * Math.Max(Math.Abs(x) / 1920, Math.Abs(y) / 1080));
        Assert.Equal((default(Vector), 1d),
            ThemeTransitionHelper.ResolveSceneTransform(layer, SceneMotionMode.Reduced, new Vector(1, 0), new Size(1920, 1080)));
    }
}
