using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Retromind.Helpers;

namespace Retromind.Extensions;

public partial class CrossfadeImage
{
    private ThemeTransitionHelper.SceneAnimation? _incomingSceneFade;
    private ThemeTransitionHelper.SceneAnimation? _outgoingSceneFade;
    private Vector _sceneDirection;

    internal bool UsesSlidingCrossfade => SceneMotion.GetLayer(this)?.SlideCrossfade == true;
    private bool IsSceneFadeRunning =>
        _incomingSceneFade is { Completion.IsCompleted: false } ||
        _outgoingSceneFade is { Completion.IsCompleted: false };

    internal void SetSceneDirection(Vector direction) => _sceneDirection = direction;

    internal void CancelSceneCrossfade()
    {
        _sceneDirection = default;
        StopSceneFade();
    }

    private void StopSceneFade()
    {
        _incomingSceneFade?.Dispose();
        _outgoingSceneFade?.Dispose();
        _incomingSceneFade = _outgoingSceneFade = null;
    }

    private void PresentSlidingCrossfade(Image? incoming, Image outgoing)
    {
        var showOutgoing = AsyncImageHelper.GetIsLoaded(outgoing) && outgoing.Opacity > 0;
        if (incoming != null) incoming.Opacity = 1;
        outgoing.Opacity = 0;
        StopSceneFade();

        var mode = SceneMotion.GetMode(this);
        if (mode == SceneMotionMode.Off || SceneMotion.GetLayer(this) is not { } layer) return;

        var milliseconds = Math.Clamp(layer.DurationMs, 0, mode == SceneMotionMode.Reduced ? 100 : 1000);
        if (milliseconds == 0) return;
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var (offset, _) = ThemeTransitionHelper.ResolveSceneTransform(layer, mode, _sceneDirection, Bounds.Size);
        if (incoming != null)
            _incomingSceneFade = ThemeTransitionHelper.AnimateSlideCrossfadeImage(incoming, duration, layer.Easing, offset, outgoing: false);
        if (showOutgoing)
            _outgoingSceneFade = ThemeTransitionHelper.AnimateSlideCrossfadeImage(outgoing, duration, layer.Easing, offset, outgoing: true);
    }

    private void ClearSlidingCrossfade(int generation)
    {
        UpdateTransitions();
        PresentSlidingCrossfade(null, GetActiveImage());
        AfterSceneFade(generation, ClearImagesImmediately);
    }

    private void ReleaseSceneSlotAfterFade(int generation, int activeIndex) =>
        AfterSceneFade(generation, () => HideInactiveImage(activeIndex));

    private async void AfterSceneFade(int generation, Action action)
    {
        // The two image slots may both be visible. Leave them in place until the
        // outgoing slot can be reused, then apply only the latest request.
        var incoming = _incomingSceneFade?.Completion;
        var outgoing = _outgoingSceneFade?.Completion;
        if (incoming != null) await incoming.ConfigureAwait(false);
        if (outgoing != null) await outgoing.ConfigureAwait(false);
        Dispatcher.Post(() =>
        {
            if (generation == _loadGeneration)
                action();
        }, DispatcherPriority.Render);
    }
}
