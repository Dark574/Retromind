using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Retromind.Extensions;

namespace Retromind.Helpers;

public static partial class ThemeTransitionHelper
{
    internal static (Vector Offset, double Scale) ResolveSceneTransform(
        SceneMotionLayer layer, SceneMotionMode mode, Vector direction, Size size)
    {
        if (mode != SceneMotionMode.Full || direction == default)
            return (default, 1);

        var offset = new Vector(direction.X * Math.Clamp(layer.Distance.X, -96, 96),
            direction.Y * Math.Clamp(layer.Distance.Y, -96, 96));
        var scale = Math.Clamp(layer.StartScale, .85, 1.15);
        if (layer.CoverViewport)
        {
            if (size.Width <= 0 || size.Height <= 0)
                return (default, 1);
            // Use the same easing for scale and translation. At every point the
            // extra pixels on each side must cover the remaining translation.
            scale = Math.Max(scale, 1 + 2 * Math.Max(Math.Abs(offset.X) / size.Width, Math.Abs(offset.Y) / size.Height));
        }
        return (offset, scale);
    }

    internal static IDisposable? AnimateSceneLayer(
        Control target, SceneMotionLayer layer, SceneMotionMode mode, Vector direction, bool ownsOpacity)
    {
        var duration = Math.Clamp(layer.DurationMs, 0, mode == SceneMotionMode.Reduced ? 100 : 1000);
        if (mode == SceneMotionMode.Off || duration == 0) return null;
        var (offset, scale) = ResolveSceneTransform(layer, mode, direction, target.Bounds.Size);
        var opacity = ownsOpacity ? Math.Clamp(layer.StartOpacity, 0, 1) : 1;
        if (offset == default && scale == 1 && opacity == 1) return null;

        return Animate(target, TimeSpan.FromMilliseconds(duration),
            mode == SceneMotionMode.Reduced ? 0 : Math.Clamp(layer.DelayMs, 0, 500), layer.Easing,
            offset, default, scale, target.Opacity * opacity, target.Opacity);
    }

    internal static SceneAnimation AnimateSlideCrossfadeImage(
        Control target, TimeSpan duration, Easing easing, Vector offset, bool outgoing)
    {
        return outgoing
            ? Animate(target, duration, 0, easing, default, -offset, 1, 1, 0)
            : Animate(target, duration, 0, easing, offset, default, 1, 0, 1);
    }

    private static SceneAnimation Animate(Control target, TimeSpan duration, int delay, Easing easing,
        Vector fromOffset, Vector toOffset, double scale, double fromOpacity, double toOpacity)
    {
        var start = new KeyFrame { Cue = new Cue(0) };
        var end = new KeyFrame { Cue = new Cue(1) };
        var animation = new Animation
        {
            Duration = duration,
            Delay = TimeSpan.FromMilliseconds(delay),
            Easing = easing,
            FillMode = FillMode.Backward,
            Children = { start, end }
        };

        void Animate(AvaloniaProperty property, double from, double to)
        {
            start.Setters.Add(new Setter(property, from));
            end.Setters.Add(new Setter(property, to));
        }

        var moves = fromOffset != toOffset || scale != 1;
        var run = new SceneAnimation(target);
        if (moves)
        {
            target.SetCurrentValue(Visual.RenderTransformOriginProperty, RelativePoint.Center);
            target.SetCurrentValue(Visual.RenderTransformProperty, new TransformGroup
            {
                Children = { new ScaleTransform(), new TranslateTransform() }
            });
            if (scale != 1)
            {
                Animate(ScaleTransform.ScaleXProperty, scale, 1);
                Animate(ScaleTransform.ScaleYProperty, scale, 1);
            }
            if (fromOffset.X != toOffset.X) Animate(TranslateTransform.XProperty, fromOffset.X, toOffset.X);
            if (fromOffset.Y != toOffset.Y) Animate(TranslateTransform.YProperty, fromOffset.Y, toOffset.Y);
        }
        if (fromOpacity != toOpacity) Animate(Visual.OpacityProperty, fromOpacity, toOpacity);

        run.Start(animation);
        return run;
    }

    internal sealed class SceneAnimation(Control target) : IDisposable
    {
        private readonly ITransform? _transform = target.RenderTransform;
        private readonly RelativePoint _origin = target.RenderTransformOrigin;
        private readonly CancellationTokenSource _cancellation = new();
        private bool _finished;

        internal Task Completion { get; private set; } = Task.CompletedTask;

        public void Start(Animation animation) => Completion = RunAsync(animation);

        private async Task RunAsync(Animation animation)
        {
            try { await animation.RunAsync(target, _cancellation.Token); }
            catch (OperationCanceledException) { }
            finally { Dispose(); }
        }

        public void Dispose()
        {
            if (_finished) return;
            _finished = true;
            _cancellation.Cancel();
            _cancellation.Dispose();
            target.SetCurrentValue(Visual.RenderTransformProperty, _transform);
            target.SetCurrentValue(Visual.RenderTransformOriginProperty, _origin);
        }
    }
}
