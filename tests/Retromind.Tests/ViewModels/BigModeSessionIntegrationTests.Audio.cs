using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retromind.Helpers.Video;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed partial class BigModeSessionIntegrationTests
{
    private static async Task<Action?> ExerciseAudioAsync(string scenario, BigModeViewModel vm, Playback output,
        BigModeHostView host)
    {
        var navigator = scenario is "audio-overlay" or "audio-failure";
        var initial = await output.NextAsync(navigator ? Own : Shared);
        await initial.PresentAsync(vm);
        var video = host.GetVisualDescendants().OfType<CrossfadeVideoSurfaceControl>()
            .Single(control => ReferenceEquals(control.SurfaceA, vm.MainVideoSurfaceA));

        void Observe(string step)
        {
            Console.WriteLine($"AUDIO {step} generation={vm.Preview.Generation} revision={vm.MainVideoFrameRevision} " +
                $"active={vm.MainVideoActiveSurfaceIndex} visible={vm.IsVideoVisible} overlay={vm.IsVideoOverlayVisible} " +
                $"element={video.IsEffectivelyVisible} starts={output.Starts} tones={string.Join(",", output.Tones)}");
        }

        if (navigator)
        {
            var art = host.GetVisualDescendants().OfType<Grid>().Single(c => c.Name == "PreviewArtwork");
            Assert.True(video.IsEffectivelyVisible);
            Assert.False(art.IsEffectivelyVisible);
            vm.SelectedEntryIndex = 0;
            Observe("no-video");
            Assert.False(vm.IsVideoVisible);
            Assert.True(vm.IsVideoOverlayVisible);
            Assert.Empty(output.Tones);
            if (scenario == "audio-overlay")
            {
                // Return before the overlay's delayed hide. Wait for the real new frame.
                var stopped = vm.Preview.Generation;
                vm.SelectedEntryIndex = 2;
                var restored = await output.NextAsync(Own);
                await Dispatcher.UIThread.InvokeAsync(() => vm.CompleteOverlayHide(stopped), DispatcherPriority.Background);
                Assert.False(vm.IsVideoVisible);
                Assert.True(vm.IsVideoOverlayVisible && video.IsEffectivelyVisible);
                await restored.PresentAsync(vm);
                await Task.Delay(320);
                Observe("returned");
                Assert.True(vm.IsVideoOverlayVisible && video.IsEffectivelyVisible);
                Assert.False(art.IsEffectivelyVisible);
                restored.AssertCurrent(vm, output);
                vm.SelectedEntryIndex = 0;
            }
            await WaitForHiddenOverlayAsync(vm);
            Observe("fallback");
            Assert.True(art.IsEffectivelyVisible);
            Assert.False(vm.IsVideoVisible || video.IsEffectivelyVisible);

            output.FailNextPlay = scenario == "audio-failure";
            vm.SelectedEntryIndex = 2;
            var next = await output.NextAsync(Own);
            if (scenario == "audio-failure")
            {
                await next.Stopped.Task.WaitAsync(Timeout);
                await Task.Delay(320);
                Observe("failed");
                Assert.False(vm.IsVideoVisible);
                Assert.Empty(output.Tones);
                Assert.False(vm.IsVideoOverlayVisible);
                Assert.False(vm.MainVideoHasContent || video.IsEffectivelyVisible);
                Assert.True(art.IsEffectivelyVisible);
                vm.SelectedEntryIndex = 0;
                vm.SelectedEntryIndex = 2;
                next = await output.NextAsync(Own);
            }
            await next.PresentAsync(vm);
            Observe("after-fallback");
            Assert.False(art.IsEffectivelyVisible);
            Assert.True(vm.IsVideoOverlayVisible && video.IsEffectivelyVisible);
            next.AssertCurrent(vm, output);
            return null;
        }

        var shared = initial;
        await SelectAndSettleAsync(vm, 0);
        await SelectAndSettleAsync(vm, 1);
        Observe("shared");
        shared.AssertCurrent(vm, output);
        Assert.Equal(1, output.Starts);
        Assert.Equal(1, vm.MainVideoFrameRevision);
        Assert.Equal(0, output.Pauses);

        vm.VideoFadeDurationMs = 700;
        vm.SelectedEntryIndex = 2;
        var first = await output.NextAsync(Own);
        var start = vm.Preview.Starting!;
        Observe("play");
        Assert.True(vm.IsVideoOverlayVisible);
        Assert.False(vm.IsVideoVisible);
        Assert.False(shared.Stopped.Task.IsCompleted);

        if (scenario == "audio-close")
        {
            var writes = output.VolumeWrites.Count;
            vm.CompletePreviewAudioRetry(start);
            Assert.Equal(writes + 1, output.VolumeWrites.Count);
            Assert.Equal((first.Index, 100), output.VolumeWrites[^1]);
            output.HoldFrame = true;
            first.DeliverLateFrame();
            var (_, deliver) = output.Captured!.Value;
            vm.CompletePreviewAudioRetry(start);
            Assert.Equal(writes + 1, output.VolumeWrites.Count);
            return () =>
            {
                vm.CompletePreviewAudioRetry(start);
                vm.CompleteOverlayHide(start.Generation);
                deliver();
                Assert.Equal(writes + 1, output.VolumeWrites.Count);
                vm.CompletePreviewTimeout(start);
                Assert.Equal(1, vm.MainVideoFrameRevision);
                Assert.Empty(output.Tones);
            };
        }

        if (scenario == "audio-cancel")
        {
            // Withhold the first frame. Both the early handoff retry and the
            // existing bundled-player fallback must precede the old player's timeout.
            var completed = await Task.WhenAny(first.BothRetries.Task, shared.Stopped.Task).WaitAsync(Timeout);
            Assert.Same(first.BothRetries.Task, completed);
            Assert.Equal([880], output.Tones);

            // Cancel before the first frame and restore the previous player's audio.
            Dispatcher.UIThread.Post(() => vm.CompletePreviewAudioRetry(start), DispatcherPriority.Background);
            vm.SelectedEntryIndex = 1;
            var writes = output.VolumeWrites.Count;
            await DrainAsync();
            Assert.Equal(writes, output.VolumeWrites.Count);
            Observe("cancel");
            shared.AssertCurrent(vm, output);
            Assert.Equal(1, vm.MainVideoFrameRevision);
            Assert.True(first.Stopped.Task.IsCompleted);

            output.FailNextPlay = true;
            vm.SelectedEntryIndex = 2;
            var failed = await output.NextAsync(Own);
            await failed.Stopped.Task.WaitAsync(Timeout);
            Observe("failed-with-previous");
            Assert.Equal([440], output.Tones);
            vm.SelectedEntryIndex = 1;
            shared.AssertCurrent(vm, output);
            await vm.PrepareForThemeSwapAsync();
            await WaitForHiddenOverlayAsync(vm);
            Assert.Empty(output.Tones);
            vm.NotifyViewReady();
            var resumed = await output.NextAsync(Shared);
            await resumed.PresentAsync(vm);
            Observe("after-theme");
            resumed.AssertCurrent(vm, output);
            return null;
        }

        var heard = new List<int[]> { output.Tones.ToArray() };
        await first.PresentAsync(vm);
        Observe("fade");
        heard.Add(output.Tones.ToArray());
        Assert.False(shared.Stopped.Task.IsCompleted);
        vm.SelectedEntryIndex = 1;
        var back = await output.NextAsync(Shared);
        Assert.Equal(shared.Index, back.Index);
        await back.PresentAsync(vm);
        Observe("back");
        heard.Add(output.Tones.ToArray());
        vm.SelectedEntryIndex = 2;
        var reused = await output.NextAsync(Own);
        Assert.Equal(first.Index, reused.Index);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var beforeRetry = output.VolumeWrites.Count;
            vm.CompletePreviewAudioRetry(start);
            Assert.Equal(beforeRetry, output.VolumeWrites.Count);
        }, DispatcherPriority.Background);
        vm.CompletePreviewTimeout(start);
        await reused.PresentAsync(vm);
        Observe("reuse");
        heard.Add(output.Tones.ToArray());
        await back.Stopped.Task.WaitAsync(Timeout);
        reused.AssertCurrent(vm, output);
        Assert.Equal(4, vm.MainVideoFrameRevision);
        Assert.Equal([880], heard[0]);
        Assert.Equal([880], heard[1]);
        Assert.Equal([440], heard[2]);
        Assert.Equal([880], heard[3]);
        return null;
    }

    private static async Task WaitForHiddenOverlayAsync(BigModeViewModel vm)
    {
        using var limit = new CancellationTokenSource(Timeout);
        while (vm.IsVideoOverlayVisible) await Task.Delay(10, limit.Token);
        await DrainAsync();
    }
}
