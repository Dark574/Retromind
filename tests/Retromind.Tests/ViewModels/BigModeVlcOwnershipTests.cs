using System.Reflection;
using System.Runtime.CompilerServices;
using LibVLCSharp.Shared;
using Retromind.Helpers.Video;
using Retromind.Models;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class BigModeVlcOwnershipTests
{
    [Fact]
    public void FinalRetirement_MutesCallbacksAndRemovesTheExactDelegateOnce()
    {
        var received = 0;
        var subscription = new VlcPlayerEventSubscription(() => received++);
        EventHandler<EventArgs>? registered = null;
        subscription.Attach(handler => registered = handler);
        Assert.NotNull(registered);
        registered(null, EventArgs.Empty);

        subscription.Disable();
        var removed = 0;
        subscription.Detach(handler =>
        {
            Assert.Same(registered, handler);
            removed++;
            handler(null, EventArgs.Empty);
        });
        subscription.Detach(_ => throw new InvalidOperationException("Already unregistered."));
        registered(null, EventArgs.Empty);

        Assert.Equal(1, received);
        Assert.Equal(1, removed);
    }

    [Fact]
    public void PartialSetup_MutesAnUnconfirmedRegistrationAndOnlyRemovesTheSuccessfulOne()
    {
        var first = new VlcPlayerEventSubscription(() => throw new InvalidOperationException("Retired."));
        var second = new VlcPlayerEventSubscription(() => throw new InvalidOperationException("Retired."));
        EventHandler<EventArgs>? firstHandler = null;
        EventHandler<EventArgs>? secondHandler = null;
        first.Attach(handler => firstHandler = handler);
        Assert.Throws<IOException>(() => second.Attach(handler =>
        {
            secondHandler = handler;
            throw new IOException();
        }));

        first.Disable();
        second.Disable();
        first.Detach(handler => Assert.Same(firstHandler, handler));
        second.Detach(_ => throw new InvalidOperationException("Native registration did not succeed."));
        Assert.NotNull(firstHandler);
        Assert.NotNull(secondHandler);
        firstHandler(null, EventArgs.Empty);
        secondHandler(null, EventArgs.Empty);
    }

    [Fact]
    public void Retirement_ContinuesAfterStopAndFirstEventRemovalFail()
    {
        var steps = new List<string>();
        var errors = new List<string>();
        void Report(string operation, Exception _) => errors.Add(operation);
        var end = new VlcPlayerEventSubscription(() => throw new InvalidOperationException("Retired."));
        var error = new VlcPlayerEventSubscription(() => throw new InvalidOperationException("Retired."));
        end.Attach(_ => { });
        error.Attach(_ => { });
        end.Disable();
        error.Disable();

        var quiescent = VlcPlayerCleanup.Release(
            () => { steps.Add("stop"); throw new IOException(); },
            () => { steps.Add("detach media"); throw new IOException(); },
            () => steps.Add("dispose player"),
            new OwnedReference(() => steps.Add("release media")), Report,
            detachEvents: () =>
            {
                VlcPlayerCleanup.Try(() => end.Detach(_ =>
                {
                    steps.Add("remove end");
                    throw new IOException();
                }), "DetachEndReached", Report);
                VlcPlayerCleanup.Try(() => error.Detach(_ => steps.Add("remove error")),
                    "DetachEncounteredError", Report);
            });

        end.Detach(_ => throw new InvalidOperationException("Removal was already attempted."));
        Assert.True(quiescent);
        Assert.Equal(["stop", "remove end", "remove error", "detach media", "dispose player", "release media"], steps);
        Assert.Equal(["Stop", "DetachEndReached", "Detach"], errors);
    }

    [Fact]
    public void EventRemovalAlone_DoesNotMakeTheSurfaceSafeToRelease()
    {
        static void Fail() => throw new IOException();
        var eventsRemoved = false;
        var quiescent = VlcPlayerCleanup.Release(Fail, Fail, Fail, null, (_, _) => { },
            detachEvents: () => eventsRemoved = true);

        Assert.True(eventsRemoved);
        Assert.False(quiescent);
    }

    [Fact]
    public async Task AlreadyReleasedPlayer_SkipsNativeCleanupAndReleasesTheRemainingOwnedMedia() =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var fixture = new BigModeNavigationFixture([new MediaNode("Games")]);
            var player = (VlcPreviewPlayer)RuntimeHelpers.GetUninitializedObject(typeof(VlcPreviewPlayer));
            var media = MediaReference.Create(new IntPtr(1));
            var release = typeof(BigModeViewModel).GetMethod("ReleaseVideoPlayer",
                BindingFlags.NonPublic | BindingFlags.Instance)!;

            Assert.Equal(IntPtr.Zero, player.NativeReference);
            Assert.True((bool)release.Invoke(fixture.Vm, [0, player, media, "Test", true, null])!);
            Assert.True((bool)release.Invoke(fixture.Vm, [0, player, null, "Test", true, null])!);
            Assert.True(player.EventsDisabled);
            Assert.Equal(1, media.DisposeCount);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cleanup_AlwaysAttemptsPlayerAndMediaDisposeAfterStopAndDetach(bool playerDisposeFails)
    {
        var operations = new List<string>();
        var media = new OwnedReference(() => operations.Add("release media"));
        var errors = new List<string>();

        var quiescent = VlcPlayerCleanup.Release(
            () => { operations.Add("stop"); throw new IOException(); },
            () => { operations.Add("detach"); throw new IOException(); },
            () => { operations.Add("dispose player"); if (playerDisposeFails) throw new IOException(); },
            media,
            (operation, _) => errors.Add(operation));

        Assert.Equal(["stop", "detach", "dispose player", "release media"], operations);
        Assert.Contains("Stop", errors);
        Assert.Contains("Detach", errors);
        Assert.Equal(playerDisposeFails, errors.Contains("DisposePlayer"));
        Assert.Equal(!playerDisposeFails, quiescent);
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("late")]
    [InlineData("missing")]
    public void StopReleasesOnlyItsOwnedReferenceRegardlessOfStoppedTiming(string delivery)
    {
        var nativeHandle = new IntPtr(42);
        var owner = MediaReference.Create(nativeHandle);
        var observer = MediaReference.Create(nativeHandle);
        Assert.NotSame(owner, observer);
        Assert.Equal(owner.NativeReference, observer.NativeReference);

        // The player has its own native retain. A Stopped observer can hold a
        // separate wrapper over that same native object.
        bool playerRetain = true;
        var stopped = 0;
        void ObserveStopped() => stopped++;
        Assert.True(VlcPlayerCleanup.Release(
            () => { if (delivery == "inline") ObserveStopped(); },
            () => playerRetain = false,
            disposePlayer: null, owner, (_, ex) => throw ex));
        if (delivery == "late") ObserveStopped();

        Assert.False(playerRetain);
        Assert.Equal(1, owner.DisposeCount);
        Assert.Equal(0, observer.DisposeCount);
        Assert.Equal(delivery == "missing" ? 0 : 1, stopped);
        observer.Dispose();
    }

    [Fact]
    public async Task ObsoleteStopAndQueuedFrame_CannotChangeTheReplacementPreview() =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var fixture = new BigModeNavigationFixture([new MediaNode("Games")]);
            var owned = MediaReference.Create(new IntPtr(1));
            fixture.Set("_isViewReady", true);
            fixture.Set("_currentPreviewMediaA", owned);
            var obsolete = fixture.SeedPreview("previous.mp4", awaitingFrame: true);
            fixture.Call("BeginVideoPlayback", 0, obsolete.Path, obsolete.Generation, true);
            fixture.Call("OnMainVideoFrameReady", 0);

            var next = fixture.Preview.Request("replacement.mp4", allowed: true).Start!;
            Assert.True(fixture.Preview.AfterRender(next, allowed: true));
            fixture.Call("BeginVideoPlayback", 0, next.Path, next.Generation, true);
            fixture.Preview.StartCompleted(next, succeeded: true);
            Assert.NotNull(fixture.Preview.FirstFrame(next, 0, fade: false));
            fixture.Call("StopVideoIfPreviewPathChanged", "incoming.mp4");
            var incoming = fixture.Preview.Request("incoming.mp4", allowed: true).Start!;
            Assert.Equal(0, incoming.Previous);
            Assert.NotNull(fixture.Preview.Request("newer.mp4", allowed: true).Start);
            fixture.Vm.CompletePreviewTimeout(incoming);
            dispatcher.RunJobs();

            Assert.True(fixture.Preview.CanReuse(next.Path));
            Assert.Equal(1, fixture.Vm.MainVideoFrameRevision);

            Assert.Same(owned, fixture.Get<Media>("_currentPreviewMediaA"));
            Assert.Equal(0, owned.DisposeCount);
            Assert.False(fixture.Vm.IsVideoVisible);

            fixture.Call("StopPreviewPlayer", 0);
            fixture.Call("StopPreviewPlayer", 0);
            Assert.Equal(1, owned.DisposeCount);
        });

    [Fact]
    public async Task LoopCallbackMustStillOwnItsPlayerAndPlaybackGeneration() =>
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var fixture = new BigModeNavigationFixture([new MediaNode("Games")]);
            var retiredPlayer = (MediaPlayer)RuntimeHelpers.GetUninitializedObject(typeof(MediaPlayer));
            var replacementPlayer = (MediaPlayer)RuntimeHelpers.GetUninitializedObject(typeof(MediaPlayer));
            fixture.Set("_isViewReady", true);
            fixture.Set("_mediaPlayerA", replacementPlayer);
            fixture.Call("BeginVideoPlayback", 0, "replacement.mp4", 8, true);

            var check = typeof(BigModeViewModel).GetMethod("IsCurrentVideoCallback", BindingFlags.NonPublic | BindingFlags.Instance)!;
            bool IsCurrent(MediaPlayer player, int generation) => (bool)check.Invoke(fixture.Vm, [0, player, generation])!;

            Assert.False(IsCurrent(retiredPlayer, 8));
            Assert.False(IsCurrent(replacementPlayer, 7));
            Assert.True(IsCurrent(replacementPlayer, 8));
            fixture.Call("ExpectVideoStop", 0);
            Assert.False(IsCurrent(replacementPlayer, 8));
        });

    [Fact]
    public async Task AttractStop_ReleasesMediaAndPreservesTheAppImageRecreationRule()
    {
        var appImage = (bool)typeof(BigModeViewModel)
            .GetField("IsAppImage", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        BigModeNavigationFixture? fixture = null;
        Task? spin = null;
        var owned = MediaReference.Create(new IntPtr(1));
        try
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                fixture = new BigModeNavigationFixture([new MediaNode("Games") { Items = [new MediaItem("Game")] }]);
                fixture.Session.ActivateSelected();
                fixture.Set("_currentPreviewMediaA", owned);
                spin = fixture.CallAsync("PerformAttractModeStepAnimatedAsync");
            });
            await spin!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(appImage, fixture!.Get<bool>("_forceRecreateMediaPlayerNextTime"));
            Assert.Equal(1, owned.DisposeCount);
            Assert.False(fixture.Vm.IsInAttractMode);
        }
        finally
        {
            if (fixture != null)
                await AvaloniaTestDispatcher.InvokeAsync(_ => fixture.Dispose());
        }
    }

    private sealed class OwnedReference(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    // Supplies a native identity without loading VLC on the CI runner.
    internal sealed class MediaReference : Media
    {
        private MediaReference() : base(null!, "unused") { }

        public int DisposeCount { get; private set; }

        internal static MediaReference Create(IntPtr handle)
        {
            var reference = (MediaReference)RuntimeHelpers.GetUninitializedObject(typeof(MediaReference));
            typeof(Internal).GetProperty(nameof(NativeReference), BindingFlags.Instance | BindingFlags.Public)!
                .SetValue(reference, handle);
            return reference;
        }

        protected override void Dispose(bool disposing) => DisposeCount++;
    }
}
