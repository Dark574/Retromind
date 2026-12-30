using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using LibVLCSharp.Shared;
using Retromind.Helpers;
using Retromind.Helpers.Video;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.BigMode;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;
using MediaReference = Retromind.Tests.ViewModels.BigModeVlcOwnershipTests.MediaReference;

namespace Retromind.Tests.ViewModels;

public sealed class BigModePlayerLifetimeTests(ITestOutputHelper log)
{
    [Flags]
    public enum Failure { None = 0, Stop = 1, Detach = 2, DisposePlayer = 4, DetachEvents = 8 }

    private const Failure Both = Failure.Stop | Failure.Detach;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    public static IEnumerable<object[]> Stops =>
        from index in new[] { 0, 1 }
        from failure in new[] { Failure.None, Failure.Stop, Failure.Detach, Both }
        select new object[] { index, failure };

    public static IEnumerable<object[]> Shutdowns =>
        from stop in Stops
        from dispose in new[] { Failure.None, Failure.DisposePlayer, Failure.DetachEvents | Failure.DisposePlayer }
        select new object[] { stop[0], (Failure)stop[1] | dispose };

    [Theory]
    [MemberData(nameof(Stops))]
    public Task CancelIncoming_OnlyReusesAQuiescentSurface(int index, Failure failure) =>
        OnUi(async () =>
        {
            using var fixture = new BigModeNavigationFixture([new MediaNode("Library")]);
            var output = new Output(fixture, index, failure);
            var vm = fixture.Vm;
            var shared = fixture.SeedPreview("category.mp4", surface: 1 - index);
            var incoming = fixture.Preview.Request("comet.mp4", allowed: true).Start!;
            Assert.Equal(index, incoming.Surface);
            fixture.Call("StartPlaybackOnUiThread", incoming);
            Assert.Equal(index, await output.NextPlay());
            var owned = output.AssignMedia();
            fixture.Call("OnMainVideoFrameReady", index);
            var queued = Assert.IsType<Action>(output.Pending);

            fixture.Call("StopVideoIfPreviewPathChanged", shared.Path);
            Assert.Equal(["Stop", "Detach", "Resume"], output.Actions);
            Assert.True(vm.IsVideoVisible);
            Assert.Equal(shared.Surface, vm.MainVideoActiveSurfaceIndex);
            Assert.Null(output.OwnedMedia);
            Assert.Equal(1, owned.DisposeCount);
            Assert.Same(output.Player, output.CurrentPlayer);
            Assert.Equal(output.Buffer, output.Surface.GetCurrentFrame());
            await output.AssertReports("Preview");
            var revision = vm.MainVideoFrameRevision;

            fixture.Call("StopVideoIfPreviewPathChanged", "second.mp4");
            fixture.Call("PlayPreviewForPath", "second.mp4");
            var next = await output.NextPlay();
            log.WriteLine($"slot={index} failure={failure} next={next} operations={string.Join(",", output.Actions)}");
            Assert.Equal(failure == Both ? shared.Surface : index, next);
            Assert.Same(output.Player, output.CurrentPlayer);
            Assert.Same(output.Surface, output.CurrentSurface);
            queued();
            Assert.Equal(revision, vm.MainVideoFrameRevision);
            if (failure == Both)
            {
                fixture.Call("OnMainVideoFrameReady", index);
                Assert.Same(queued, output.Pending);
                Assert.Equal(output.Buffer, output.Surface.GetCurrentFrame());
                Assert.Equal(1, output.Actions.Count(x => x == "Stop"));
            }
            Assert.Equal(1, owned.DisposeCount);
            Assert.DoesNotContain("DisposePlayer", output.Actions);
            Assert.DoesNotContain(2, output.Released);
        });

    [Theory]
    [MemberData(nameof(Stops))]
    public Task StopResult_SurvivesAFullPreviewReset(int index, Failure failure) =>
        OnUi(async () =>
        {
            using var fixture = new BigModeNavigationFixture([new MediaNode("Library")]);
            var output = new Output(fixture, index, failure);
            fixture.SeedPreview("shared.mp4", surface: index);
            var media = output.AssignMedia();
            var stop = typeof(BigModeViewModel).GetMethod("StopPreviewPlayer", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var safe = (bool)stop.Invoke(fixture.Vm, [index])!;
            Assert.Equal(failure != Both, safe);
            Assert.Equal(1, media.DisposeCount);
            Assert.Null(output.OwnedMedia);
            Assert.Equal(output.Buffer, output.Surface.GetCurrentFrame());
            await output.AssertReports("Preview");
            fixture.Call("StopVideo");
            fixture.Call("PlayPreviewForPath", "new.mp4");
            var next = await output.NextPlay();
            log.WriteLine($"slot={index} failure={failure} quiescent={safe} next={next}");
            if (!safe)
            {
                Assert.NotEqual(index, next);
                Assert.Equal(1, output.Actions.Count(x => x == "Stop"));
            }
            Assert.Equal(1, media.DisposeCount);
        });

    [Theory]
    [MemberData(nameof(Shutdowns))]
    public Task Teardown_ReleasesBuffersOnlyAfterQuiescence(int index, Failure failure) =>
        OnUi(async () =>
        {
            using var fixture = new BigModeNavigationFixture([new MediaNode("Library")]);
            var output = new Output(fixture, index, failure);
            var media = output.AssignMedia();
            var old = fixture.SeedPreview("shared.mp4", surface: index, awaitingFrame: true);
            fixture.Call("BeginVideoPlayback", index, old.Path, old.Generation, true);
            fixture.Call("OnMainVideoFrameReady", index);
            var queued = Assert.IsType<Action>(output.Pending);
            var revision = fixture.Vm.MainVideoFrameRevision;
            fixture.Set("_disposed", 1);
            fixture.Preview.Close();
            fixture.Call("StartVideoTeardown");
            await fixture.Vm.VideoTeardown.WaitAsync(Limit);
            Assert.False(output.DisposedOnUi);
            Assert.Equal(failure == Failure.None, fixture.Vm.VideoTeardownSucceeded);
            Assert.Equal(["Stop", "DetachEvents", "Detach", "DisposePlayer"], output.Actions);
            Assert.Equal([0, 1, 2], output.Released.Order());
            Assert.Null(output.OwnedMedia);
            Assert.Null(output.CurrentPlayer);
            Assert.Equal(1, media.DisposeCount);
            await output.AssertReports("PreviewOnDispose");
            var safe = !failure.HasFlag(Both | Failure.DisposePlayer);
            log.WriteLine($"slot={index} failure={failure} teardown={fixture.Vm.VideoTeardownSucceeded} free={output.Surface.GetCurrentFrame() == IntPtr.Zero}");
            Assert.Equal(safe ? IntPtr.Zero : output.Buffer, output.Surface.GetCurrentFrame());

            using var reopened = new BigModeNavigationFixture([new MediaNode("Library")]);
            var other = new Output(reopened, index, Failure.None);
            reopened.SeedPreview("shared.mp4", surface: index);
            var current = reopened.Preview.Display;
            Assert.NotSame(output.Player, other.Player);
            Assert.NotSame(output.Surface, other.Surface);
            queued();
            output.Surface.VideoDisplay(IntPtr.Zero, IntPtr.Zero);
            Assert.Equal(current, reopened.Preview.Display);
            Assert.Equal(revision, fixture.Vm.MainVideoFrameRevision);
            // The simulated producer finally relinquishes its own buffer.
            var opaque = IntPtr.Zero;
            output.Surface.VideoCleanup(ref opaque);
            Assert.Equal(IntPtr.Zero, output.Surface.GetCurrentFrame());
        });

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public Task FailedStop_BlocksRecreationUntilFinalRelease(int index, bool disposeFails) =>
        OnUi(async () =>
        {
            using var fixture = new BigModeNavigationFixture([new MediaNode("Library")]);
            var output = new Output(fixture, index, Both);
            fixture.SeedPreview("category.mp4", surface: index);
            var media = output.AssignMedia();
            fixture.Call("StopVideo");
            await output.AssertReports("Preview");
            Assert.True(fixture.Preview.IsUnavailable(index));
            var error = Assert.Throws<TargetInvocationException>(() =>
                fixture.Call("EnsureMediaPlayerForIndex", index, true));
            Assert.IsType<InvalidOperationException>(error.InnerException);
            Assert.Same(output.Player, output.CurrentPlayer);
            Assert.Equal(["Stop", "Detach"], output.Actions);
            Assert.Equal(output.Buffer, output.Surface.GetCurrentFrame());

            if (disposeFails) output.Failures |= Failure.DisposePlayer;
            fixture.Set("_disposed", 1);
            fixture.Preview.Close();
            fixture.Call("StartVideoTeardown");
            await fixture.Vm.VideoTeardown.WaitAsync(Limit);
            await output.AssertReports("PreviewOnDispose");
            Assert.False(fixture.Vm.VideoTeardownSucceeded);
            Assert.Equal(["Stop", "Detach", "Stop", "DetachEvents", "Detach", "DisposePlayer"], output.Actions);
            Assert.Equal(1, media.DisposeCount);
            Assert.Equal(disposeFails ? output.Buffer : IntPtr.Zero, output.Surface.GetCurrentFrame());
            var opaque = IntPtr.Zero;
            output.Surface.VideoCleanup(ref opaque);
        });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task FailedRetirement_DoesNotRetryDisposeOrFreeTheBuffer(int index) =>
        OnUi(async () =>
        {
            using var fixture = new BigModeNavigationFixture([new MediaNode("Library")]);
            var output = new Output(fixture, index, Both | Failure.DisposePlayer);
            fixture.SeedPreview("category.mp4", surface: index);
            var media = output.AssignMedia();
            var error = Assert.Throws<TargetInvocationException>(() =>
                fixture.Call("EnsureMediaPlayerForIndex", index, true));
            Assert.IsType<InvalidOperationException>(error.InnerException);
            await output.AssertReports("RecreatedPlayer");
            Assert.True(fixture.Preview.IsUnavailable(index));
            Assert.Same(output.Player, output.CurrentPlayer);
            Assert.False(fixture.Vm.IsVideoVisible);
            fixture.Call("StopVideo");
            fixture.Set("_disposed", 1);
            fixture.Preview.Close();
            fixture.Call("StartVideoTeardown");
            await fixture.Vm.VideoTeardown.WaitAsync(Limit);
            Assert.False(fixture.Vm.VideoTeardownSucceeded);
            Assert.Equal(["Stop", "DetachEvents", "Detach", "DisposePlayer"], output.Actions);
            Assert.Equal(1, media.DisposeCount);
            Assert.Equal(output.Buffer, output.Surface.GetCurrentFrame());
            var opaque = IntPtr.Zero;
            output.Surface.VideoCleanup(ref opaque);
        });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public Task LastSurfaceFails_NoRenderOrPlayAfterTheFailedCut(int index) =>
        OnUi(async () =>
        {
            using var fixture = new BigModeNavigationFixture([new MediaNode("Library")]);
            var output = new Output(fixture, index, Both);
            fixture.SeedPreview("category.mp4", surface: index);
            fixture.Preview.StopFailed(1 - index);
            var media = output.AssignMedia();
            fixture.Vm.MainVideoHasContent = true;
            fixture.Vm.IsVideoOverlayVisible = true;
            var cut = fixture.Preview.Request("comet.mp4", allowed: true);
            Assert.Equal(index, cut.Stop);
            Assert.Equal(index, cut.Start!.Surface);
            Assert.Equal(-1, cut.Start.Previous);
            fixture.Call("ApplyPreviewChange", cut);
            await output.AssertReports("Preview");
            Assert.Null(fixture.Preview.Rendering);
            fixture.Vm.CompletePreviewAudioRetry(cut.Start);
            Assert.False(fixture.Vm.MainVideoHasContent);
            Assert.False(fixture.Vm.IsVideoOverlayVisible);
            fixture.Call("StartPlaybackOnUiThread", cut.Start);
            Assert.Null(fixture.Preview.Starting);
            fixture.Call("StopVideo");
            Assert.Null(fixture.Preview.Request("new.mp4", allowed: true).Start);
            Assert.False(output.HasPlay);
            Assert.Equal(["Stop", "Detach"], output.Actions);
            Assert.Equal(1, media.DisposeCount);
            Assert.Equal(output.Buffer, output.Surface.GetCurrentFrame());
        });

    private static Task OnUi(Func<Task> test)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        return UiThreadHelper.InvokeAsync(test);
    }

    private sealed class Output : IBigModePreviewOutput, IErrorService
    {
        private readonly BigModeNavigationFixture _fixture;
        private readonly int _index;
        internal Failure Failures;
        private readonly Channel<int> _plays = Channel.CreateUnbounded<int>();
        private readonly Channel<ErrorReport> _reports = Channel.CreateUnbounded<ErrorReport>();
        private string PlayerField => _index == 0 ? "_mediaPlayerA" : "_mediaPlayerB";
        private string MediaField => _index == 0 ? "_currentPreviewMediaA" : "_currentPreviewMediaB";
        internal Media? OwnedMedia => _fixture.Get<Media?>(MediaField);
        internal MediaPlayer? CurrentPlayer => _fixture.Get<MediaPlayer?>(PlayerField);
        internal LibVlcVideoSurface CurrentSurface => _fixture.Get<LibVlcVideoSurface>(_index == 0 ? "_videoSurfaceA" : "_videoSurfaceB");
        internal readonly MediaPlayer Player;
        internal readonly LibVlcVideoSurface Surface;
        internal readonly IntPtr Buffer;
        internal readonly List<string> Actions = [];
        internal readonly List<int> Released = [];
        internal bool DisposedOnUi;
        internal Action? Pending;

        internal Output(BigModeNavigationFixture fixture, int index, Failure failure)
        {
            _fixture = fixture;
            _index = index;
            Failures = failure;
            fixture.Set("_previewOutput", this);
            fixture.Set("_canShowVideo", true);
            fixture.Set("_isViewReady", true);
            fixture.Set("_errorService", this);
            // Marker for the retained native owner. No native methods on the shell.
            Player = (MediaPlayer)RuntimeHelpers.GetUninitializedObject(typeof(MediaPlayer));
            GC.SuppressFinalize(Player);
            fixture.Set(PlayerField, Player);
            Surface = CurrentSurface;
            var chroma = Marshal.AllocHGlobal(4);
            try
            {
                var opaque = IntPtr.Zero;
                uint width = 16, height = 16, pitch = 0, lines = 0;
                Assert.Equal(1U, Surface.VideoFormat(ref opaque, chroma, ref width, ref height, ref pitch, ref lines));
                Buffer = Surface.GetCurrentFrame();
                Assert.NotEqual(IntPtr.Zero, Buffer);
            }
            finally { Marshal.FreeHGlobal(chroma); }
        }

        internal MediaReference AssignMedia()
        {
            var media = MediaReference.Create(new IntPtr(1));
            _fixture.Set(MediaField, media);
            return media;
        }

        public void Report(ErrorReport error, Func<Task>? notifyUser = null) => _reports.Writer.TryWrite(error);
        internal async Task AssertReports(string suffix)
        {
            var expected = Enum.GetValues<Failure>().Where(f => f != Failure.None && Failures.HasFlag(f))
                .Select(f => f + suffix).ToHashSet();
            while (expected.Count > 0)
            {
                var error = await _reports.Reader.ReadAsync().AsTask().WaitAsync(Limit);
                var operation = error.Context!["Operation"];
                Assert.True(expected.Remove(operation), operation);
                Assert.Equal(_index.ToString(), error.Context["SurfaceIndex"]);
                Assert.Equal(operation.StartsWith("Stop", StringComparison.Ordinal) ? "Video.StopFailed" : "Video.ResourceCleanupFailed", error.Code);
            }
        }

        internal bool HasPlay => _plays.Reader.TryPeek(out _);
        internal Task<int> NextPlay() => _plays.Reader.ReadAsync().AsTask().WaitAsync(Limit);
        public bool Play(int index, string path, LibVlcVideoSurface surface) => _plays.Writer.TryWrite(index);
        public void PostFrame(PreviewStart start, Action present) => Pending = present;
        public void SetVolume(int index, int volume)
        {
            Assert.DoesNotContain(index, Released);
            Assert.False(_fixture.Preview.IsUnavailable(index));
        }
        public void Pause(int index) => Actions.Add("Pause");
        public bool Resume(int index) { Actions.Add("Resume"); return true; }

        public PreviewRelease Release(int index, bool dispose)
        {
            if (dispose) Released.Add(index);
            if (index != _index) return new PreviewRelease(() => { });
            void Operation(Failure operation)
            {
                Actions.Add(operation.ToString());
                if (operation == Failure.DisposePlayer) DisposedOnUi = UiThreadHelper.CheckAccess();
                if (Failures.HasFlag(operation)) throw new IOException(operation.ToString());
            }
            return new PreviewRelease(() => Operation(Failure.Stop), () => Operation(Failure.Detach),
                dispose ? () => Operation(Failure.DisposePlayer) : null,
                dispose ? () => Operation(Failure.DetachEvents) : null);
        }
    }
}
