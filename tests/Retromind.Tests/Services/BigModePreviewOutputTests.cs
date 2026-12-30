using Retromind.Services.BigMode;

namespace Retromind.Tests.Services;

public sealed class BigModePreviewOutputTests
{
    private static PreviewStart Play(BigModePreviewCoordinator preview, string path, bool success = true)
    {
        var start = Assert.IsType<PreviewStart>(preview.Request(path, true).Start);
        Assert.True(preview.AfterRender(start, true));
        preview.StartCompleted(start, success);
        return start;
    }

    private static PreviewStart Present(BigModePreviewCoordinator preview, string path)
    {
        var start = Play(preview, path);
        Assert.NotNull(preview.FirstFrame(start, start.Surface, fade: true));
        return start;
    }

    [Fact]
    public void OverlayOutlivesTheFrameUntilTheMatchingHide()
    {
        var preview = new BigModePreviewCoordinator();
        Assert.False(preview.OverlayVisible);
        Present(preview, "B");
        preview.Stop();
        var stopped = preview.Generation;
        Assert.False(preview.Display.Visible);
        Assert.True(preview.OverlayVisible);
        preview.HideOverlay(stopped);
        Assert.False(preview.OverlayVisible);
        var next = Play(preview, "C");
        preview.HideOverlay(stopped);
        Assert.True(preview.OverlayVisible);
        Assert.False(preview.Display.Visible);
        Assert.NotNull(preview.FirstFrame(next, next.Surface, false));
        preview.HideOverlay(stopped);
        Assert.True(preview.OverlayVisible && preview.Display.Visible);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PostedHideCannotRunOverANewerStartOrStop(bool close)
    {
        var preview = new BigModePreviewCoordinator();
        Present(preview, "B");
        preview.Stop();
        var first = preview.Generation;
        Action posted = () => preview.HideOverlay(first);
        var next = preview.Request("C", true).Start!;
        posted();
        Assert.True(preview.OverlayVisible);
        Assert.Null(preview.AudioFor(next));
        if (close) preview.Close();
        else preview.Stop();
        posted();
        Assert.Equal(!close, preview.OverlayVisible);
        Assert.Null(preview.AudioFor(next));
        preview.HideOverlay(preview.Generation);
        Assert.False(preview.OverlayVisible);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetryRequiresAnExpectedFrameThatHasNotBeenCaptured(bool fade)
    {
        var preview = new BigModePreviewCoordinator();
        var b = Present(preview, "B");
        var c = Play(preview, "C");
        Assert.Null(preview.AudioFor(b));
        var handoff = Assert.IsType<PreviewAudio>(preview.AudioFor(c));
        Assert.Equal(new PreviewAudio(c.Surface, b.Surface), handoff);
        Assert.True(handoff.RecheckHandoff);
        Assert.Equal(c.Surface, preview.RetryAudio(c, c, true));
        Assert.Null(preview.RetryAudio(c, c, false));
        Assert.Null(preview.RetryAudio(c, null, true));
        Assert.Null(preview.RetryAudio(c, b, true));
        Assert.NotNull(preview.FirstFrame(c, c.Surface, fade));
        Assert.Null(preview.RetryAudio(c, c, true));
        var presented = Assert.IsType<PreviewAudio>(preview.AudioFor(c));
        Assert.Equal(new PreviewAudio(c.Surface), presented);
        Assert.False(presented.RecheckHandoff);
        Assert.Null(preview.FirstFrameTimeout(c));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetiredOrUnavailablePlayerCannotReceiveDelayedAudio(bool unavailable)
    {
        var preview = new BigModePreviewCoordinator();
        var first = Play(preview, "B");
        if (unavailable) preview.StopFailed(first.Surface);
        else preview.Stopped(first.Surface);
        Assert.Null(preview.AudioFor(first));
        Assert.Null(preview.RetryAudio(first, first, true));
        var next = Play(preview, "C");
        Assert.Equal(unavailable, first.Surface != next.Surface);
        Assert.Equal(next.Surface, preview.RetryAudio(next, next, true));
        preview.StopFailed(next.Surface);
        if (unavailable) Assert.Null(preview.Request("B", true).Start);
        Assert.Null(preview.AudioFor(next));
        Assert.Null(preview.RetryAudio(next, next, true));
    }

    [Fact]
    public void DelayedFirstFrameCanArriveAfterPreviousPlayerTimesOut()
    {
        var preview = new BigModePreviewCoordinator();
        var b = Present(preview, "B");
        var c = Play(preview, "C");
        Assert.Equal(b.Surface, preview.FirstFrameTimeout(c));
        preview.Stopped(b.Surface);
        Assert.True(preview.OverlayVisible);
        Assert.False(preview.Display.Visible);
        Assert.Equal(c.Surface, preview.RetryAudio(c, c, true));
        Assert.Null(preview.AudioFor(b));
        Assert.NotNull(preview.FirstFrame(c, c.Surface, true));
        Assert.True(preview.Display.Visible);
    }

    [Fact]
    public void SameSlotAndGenerationInANewSessionDoNotAuthorizeOldRequests()
    {
        var previous = new BigModePreviewCoordinator();
        var first = Play(previous, "B");
        previous.Close();
        var current = new BigModePreviewCoordinator();
        var next = Play(current, "B");
        Assert.Equal(first.Generation, next.Generation);
        Assert.Equal(first.Surface, next.Surface);
        Assert.Null(previous.RetryAudio(first, first, true));
        Assert.Null(current.RetryAudio(first, next, true));
        Assert.Null(current.AudioFor(first));
        Assert.Equal(next.Surface, current.RetryAudio(next, next, true));
    }

    [Fact]
    public void QueuedAudioAndStopActionsCannotTouchAReusedSurface()
    {
        var preview = new BigModePreviewCoordinator();
        var b = Present(preview, "B");
        var first = Play(preview, "C");
        Func<int?> retry = () => preview.RetryAudio(first, first, true);
        Assert.Equal(first.Surface, retry());
        Assert.Equal(b.Surface, preview.Select("B").Resume);
        preview.Stopped(first.Surface);
        Assert.Equal(new PreviewAudio(b.Surface), preview.ResumeCompleted(true).Audio);
        var second = Play(preview, "C");
        Assert.Equal(first.Surface, second.Surface);
        Assert.Null(retry());
        Assert.Null(preview.AudioFor(first));
        Assert.Null(preview.FirstFrameTimeout(first));
        Assert.Equal(second.Surface, preview.RetryAudio(second, second, true));
        Assert.NotNull(preview.FirstFrame(second, second.Surface, true));
        var back = Present(preview, "B");
        Assert.Null(preview.FadeCompleted(second));
        Assert.Null(preview.AudioFor(second));
        Assert.Equal(back.Surface, preview.AudioFor(back)?.Surface);
        preview.Close();
        Assert.Null(preview.FadeCompleted(back));
        Assert.Null(preview.AudioFor(back));
        Assert.Null(preview.ResumeCompleted(true).Audio);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedStartLeavesArtworkVisibleOnceNoPreviousPlayerRemains(bool hasPrevious)
    {
        var preview = new BigModePreviewCoordinator();
        if (hasPrevious) Present(preview, "B");
        var failed = Play(preview, "C", success: false);
        Assert.Null(preview.AudioFor(failed));
        Assert.Null(preview.RetryAudio(failed, failed, true));
        Assert.Equal(hasPrevious, preview.OverlayVisible);
        if (hasPrevious)
            preview.Stopped(Assert.IsType<int>(preview.FirstFrameTimeout(failed)));
        Assert.False(preview.Display.Visible || preview.OverlayVisible);
        Present(preview, "C");
        Assert.True(preview.Display.Visible && preview.OverlayVisible);
    }

    [Fact]
    public void SharedVideoNeverRequestsAnotherHandoffOrPause()
    {
        var preview = new BigModePreviewCoordinator();
        var start = Present(preview, "shared");
        var revision = preview.Display.Revision;
        Assert.Null(preview.BeginScroll("shared").Pause);
        Assert.Null(preview.Select("shared").Pause);
        Assert.Null(preview.EndScroll("shared"));
        Assert.Null(preview.Request("shared", true).Start);
        Assert.Equal(start.Generation, preview.Generation);
        Assert.Equal(revision, preview.Display.Revision);
        Assert.True(preview.OverlayVisible && preview.Display.Visible);
    }
}
