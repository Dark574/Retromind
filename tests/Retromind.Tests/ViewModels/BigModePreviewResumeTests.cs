using System.Reflection;
using Avalonia.Threading;
using Retromind.Models;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class BigModePreviewResumeTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task FailedResume_ClearsStalePlaybackAndAllowsSameVideoToRestart(int surface, bool throws) =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var path = temp.CreateFile("Library/video.mp4");
            using var fixture = CreatePausedFixture(path, surface);
            // An obsolete incoming surface must also cease to suppress a retry.
            Assert.Equal(surface, fixture.Preview.EndScroll(path));
            var other = fixture.Preview.Request("other.mp4", allowed: true).Start!;
            Assert.True(fixture.Preview.AfterRender(other, allowed: true));
            fixture.Preview.StartCompleted(other, succeeded: true);
            Assert.NotNull(fixture.Preview.Request(path, allowed: true).Start);
            var visibleDuringPlay = false;
            var overlayVisibleDuringPlay = false;
            var calls = 0;
            bool Play()
            {
                calls++;
                visibleDuringPlay = fixture.Vm.IsVideoVisible;
                overlayVisibleDuringPlay = fixture.Vm.IsVideoOverlayVisible;
                if (throws) throw new InvalidOperationException("Simulated native resume failure");
                return false;
            }

            Assert.False(TryResume(fixture, Play));
            Assert.Equal(1, calls);
            Assert.False(visibleDuringPlay);
            Assert.False(overlayVisibleDuringPlay);
            AssertStopped(fixture);
            fixture.Call("TriggerPreviewPlaybackWithDebounce");
            AssertSameVideoCanRestart(fixture, path);
        });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task MissingPausedPlayer_FallsBackToDebouncedStartOfSameVideo(int surface) =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var path = temp.CreateFile("Library/video.mp4");
            using var fixture = CreatePausedFixture(path, surface);

            // Exercise the real caller: a missing native player must not leave
            // stale playing flags that cause the debounced retry to be skipped.
            fixture.Call("ResumePreviewAfterScroll");

            Assert.False(fixture.Preview.Scrolling);
            AssertStopped(fixture);
            AssertSameVideoCanRestart(fixture, path);
        });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task SuccessfulResume_RestoresVisibilityAfterPlayWithoutRestarting(int surface) =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var path = temp.CreateFile("Library/video.mp4");
            using var fixture = CreatePausedFixture(path, surface);
            var visibleDuringPlay = false;
            var overlayVisibleDuringPlay = false;
            var calls = 0;
            bool Play()
            {
                calls++;
                visibleDuringPlay = fixture.Vm.IsVideoVisible;
                overlayVisibleDuringPlay = fixture.Vm.IsVideoOverlayVisible;
                return true;
            }

            var generation = fixture.Preview.Generation;
            Assert.Equal(surface, fixture.Preview.EndScroll(path));
            Assert.True(TryResume(fixture, Play));
            Assert.Equal(1, calls);
            Assert.False(visibleDuringPlay);
            Assert.False(overlayVisibleDuringPlay);
            Assert.True(fixture.Vm.IsVideoVisible);
            Assert.True(fixture.Vm.IsVideoOverlayVisible);
            AssertPauseCleared(fixture);
            Assert.Equal(generation, fixture.Preview.Generation);
            Assert.Equal(surface, fixture.Preview.Display.Surface);
            Assert.Equal(path, fixture.Preview.TargetPath);
            Assert.Equal(path, fixture.Preview.Display.Path);
            Assert.Equal(surface == 0, fixture.Preview.IsPlaying(0));
            Assert.Equal(surface == 1, fixture.Preview.IsPlaying(1));
            Assert.Null(fixture.Preview.Rendering?.Path);
        });

    private static BigModeNavigationFixture CreatePausedFixture(string path, int surface)
    {
        var fixture = new BigModeNavigationFixture([new MediaNode("Library")
        {
            Items = [new MediaItem("Video")
                { Assets = [new() { Type = AssetType.Video, RelativePath = "Library/video.mp4" }] }]
        }]);
        fixture.Session.ActivateSelected();
        fixture.Vm.CanShowVideo = true;
        fixture.Set("_isViewReady", true);
        fixture.SeedPreview(path, surface: surface, paused: true);
        fixture.Vm.IsVideoVisible = false;
        fixture.Vm.IsVideoOverlayVisible = false;
        return fixture;
    }

    private static bool TryResume(BigModeNavigationFixture fixture, Func<bool> play) =>
        (bool)typeof(BigModeViewModel).GetMethod("TryResumePausedPreview", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(fixture.Vm, [play])!;

    private static void AssertPauseCleared(BigModeNavigationFixture fixture)
    {
        Assert.False(fixture.Preview.Paused);
        Assert.False(fixture.Preview.Scrolling);
    }

    private static void AssertStopped(BigModeNavigationFixture fixture)
    {
        AssertPauseCleared(fixture);
        Assert.False(fixture.Vm.IsVideoVisible);
        Assert.False(fixture.Preview.IsPlaying(0));
        Assert.False(fixture.Preview.IsPlaying(1));
        Assert.Equal(-1, fixture.Preview.Display.Surface);
        Assert.Null(fixture.Preview.TargetPath);
        Assert.Null(fixture.Preview.Display.Path);
        Assert.Null(fixture.Preview.Rendering?.Path);
        Assert.Equal(-1, fixture.Preview.Rendering?.Surface ?? -1);
    }

    private static void AssertSameVideoCanRestart(BigModeNavigationFixture fixture, string path)
    {
        var generation = fixture.Preview.Generation;
        try
        {
            Assert.True(fixture.Get<DispatcherTimer>("_previewDebounceTimer").IsEnabled);
            fixture.Call("OnPreviewDebounceTimerTick", null, EventArgs.Empty);
            Assert.True(fixture.Preview.Generation > generation);
            Assert.Equal(path, fixture.Preview.TargetPath);
            Assert.Equal(path, fixture.Preview.Rendering?.Path);
        }
        finally
        {
            // Invalidate render continuations before they can call native VLC.
            fixture.Call("StopVideo");
        }
    }
}
