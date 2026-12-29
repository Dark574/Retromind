using Retromind.Services.BigMode;

namespace Retromind.Tests.Services;

public sealed class BigModePreviewCoordinatorTests
{
    private const string Shared = "category.mp4";
    private const string Own = "comet.mp4";

    private static PreviewStart Play(BigModePreviewCoordinator preview, string path)
    {
        var start = Assert.IsType<PreviewStart>(preview.Request(path, allowed: true).Start);
        Assert.True(preview.AfterRender(start, allowed: true));
        preview.StartCompleted(start, succeeded: true);
        return start;
    }

    private static PreviewStart Present(BigModePreviewCoordinator preview, string path)
    {
        var start = Play(preview, path);
        Assert.NotNull(preview.FirstFrame(start, start.Surface, fade: false));
        if (start.Previous >= 0) preview.Stopped(start.Previous);
        return start;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void SharedVideoSurvivesScrollAndRepeatedRequestAtEveryStage(int stage)
    {
        var preview = new BigModePreviewCoordinator();
        var start = preview.Request(Shared, allowed: true).Start!;
        if (stage >= 1)
        {
            Assert.True(preview.AfterRender(start, allowed: true));
            preview.StartCompleted(start, succeeded: true);
        }
        if (stage == 2) Assert.NotNull(preview.FirstFrame(start, 0, fade: true));

        Assert.Equal(default, preview.BeginScroll(Shared));
        Assert.Equal(default, preview.Select(Shared));
        Assert.False(preview.Paused);
        Assert.Null(preview.EndScroll(Shared));
        Assert.Equal(default, preview.Request(Shared, allowed: true));
        Assert.Equal(start.Generation, preview.Generation);
        Assert.Equal(stage == 2, preview.Display.Visible);
        Assert.Equal(stage == 2 ? 1 : 0, preview.Display.Revision);
        Assert.Equal(stage >= 1, preview.Display.Playing);
        Assert.Equal(stage == 0 ? start : null, preview.Rendering);
        Assert.Equal(stage == 1 ? start : null, preview.Starting);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReusedSurfaceRejectsOldFrameTimeoutAndDuplicate(bool reverseSlots, bool fade)
    {
        var preview = new BigModePreviewCoordinator();
        if (reverseSlots) Present(preview, "previous.mp4");
        var b = Present(preview, Shared);
        var original = preview.Display;
        preview.Select(Own);
        var c1 = Play(preview, Own);
        Assert.Equal(new PreviewChange(Stop: c1.Surface, Resume: b.Surface), preview.Select(Shared));
        preview.Stopped(c1.Surface);
        preview.ResumeCompleted(true);
        Assert.Equal(original, preview.Display);

        preview.Select(Own);
        var c2 = Play(preview, Own);
        Assert.Equal(c1.Surface, c2.Surface);
        Assert.True(c2.Generation > c1.Generation);
        Assert.Null(preview.FirstFrame(c1, c1.Surface, fade));
        Assert.Null(preview.FirstFrameTimeout(c1));
        Assert.Null(preview.FirstFrame(c2, b.Surface, fade));
        Assert.Equal(original with { Visible = false }, preview.Display);
        Assert.Equal(new PreviewTransition(b.Surface, fade), preview.FirstFrame(c2, c2.Surface, fade));
        Assert.Null(preview.FirstFrame(c2, c2.Surface, fade));
        Assert.Null(preview.FirstFrameTimeout(c2));
        Assert.Equal(new PreviewDisplay(c2.Surface, Own, original.Revision + 1, true, true), preview.Display);
        Assert.Equal(fade ? b.Surface : (int?)null, preview.FadeCompleted(c2));
        Assert.Null(preview.FadeCompleted(c2));
    }

    [Fact]
    public void NextDirectionDoesNotStopTheDiscardedIncomingPlayerTwice()
    {
        var preview = new BigModePreviewCoordinator();
        var b = Present(preview, Shared);
        var c1 = Play(preview, Own);
        Assert.Equal(c1.Surface, preview.Select(Shared).Stop);
        preview.Stopped(c1.Surface);
        preview.ResumeCompleted(true);
        var generation = preview.Generation;

        preview.BeginScroll(Shared);
        Assert.Equal(new PreviewChange(Pause: b.Surface), preview.Select(Own));
        Assert.Null(preview.EndScroll(Own));
        Assert.Equal(generation, preview.Generation);
        Assert.Equal(generation + 1, Play(preview, Own).Generation);
    }

    [Fact]
    public void PreviousFadeCannotStopTheNextStartOnItsOldSurface()
    {
        var preview = new BigModePreviewCoordinator();
        var b = Present(preview, Shared);
        var c = Play(preview, Own);
        Assert.Equal(new PreviewTransition(b.Surface, true), preview.FirstFrame(c, c.Surface, fade: true));
        var again = Play(preview, Shared);
        Assert.Equal(b.Surface, again.Surface);
        Assert.Null(preview.FadeCompleted(c));
        Assert.Equal(c.Surface, preview.Display.Surface);
        Assert.Same(again, preview.Starting);
    }

    [Fact]
    public void TimeoutOnlyRetiresTheOldPlayerAndLateFirstFrameIsValid()
    {
        var preview = new BigModePreviewCoordinator();
        var b = Present(preview, Shared);
        preview.Select(Own);
        var c = Play(preview, Own);
        Assert.Equal(b.Surface, preview.FirstFrameTimeout(c));
        preview.Stopped(b.Surface);
        Assert.Null(preview.FirstFrameTimeout(c));
        Assert.Equal(new PreviewDisplay(-1, null, 1, false, true), preview.Display);
        Assert.Equal(new PreviewTransition(-1, false), preview.FirstFrame(c, c.Surface, fade: true));
        Assert.Null(preview.FadeCompleted(c));
        Assert.Equal(2, preview.Display.Revision);
    }

    [Fact]
    public void ScrollCancelsRenderingAndFailedResumeRequiresFreshRequest()
    {
        var preview = new BigModePreviewCoordinator();
        var b = Present(preview, Shared);
        var c = preview.Request(Own, allowed: true).Start!;
        preview.BeginScroll(Own);
        Assert.Equal(new PreviewChange(Stop: c.Surface, Pause: b.Surface), preview.Select(Shared));
        Assert.False(preview.AfterRender(c, allowed: true));
        Assert.Null(preview.Request(Shared, allowed: true).Start);
        Assert.Equal(b.Surface, preview.EndScroll(Shared));
        Assert.True(preview.ResumeCompleted(false).StopAll);
        preview.Stop();
        Assert.Null(preview.TargetPath);
        Assert.False(preview.Display.Playing);
        Assert.True(Play(preview, Shared).Generation > c.Generation);
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData("", true, true)]
    [InlineData(Shared, false, false)]
    public void MissingMediaAndDeniedPlaybackStopBothPlayers(string? path, bool allowed, bool recreate)
    {
        var preview = new BigModePreviewCoordinator();
        Present(preview, Shared);
        Assert.Equal(new PreviewChange(StopAll: true, RecreatePlayer: recreate), preview.Request(path, allowed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedRenderOrFailedPlayCannotPresentAndCanRetry(bool allowed)
    {
        var preview = new BigModePreviewCoordinator();
        var start = preview.Request(Shared, allowed: true).Start!;
        Assert.Equal(allowed, preview.AfterRender(start, allowed));
        if (allowed) preview.StartCompleted(start, succeeded: false);
        Assert.Null(preview.FirstFrame(start, start.Surface, fade: false));
        Assert.Null(preview.Rendering);
        Assert.False(preview.Display.Playing);
        Assert.True(Present(preview, Shared).Generation > start.Generation);
    }

    [Fact]
    public void CloseAndReopenRejectIdenticalGenerationAndSurfaceFromPreviousSession()
    {
        var old = new BigModePreviewCoordinator();
        Present(old, Shared);
        var late = Play(old, Own);
        old.Close();
        Assert.Null(old.Request(Own, allowed: true).Start);
        Assert.Null(old.FirstFrame(late, late.Surface, fade: true));
        var current = new BigModePreviewCoordinator();
        Present(current, Shared);
        var start = Play(current, Own);
        Assert.Equal(late.Generation, start.Generation);
        Assert.Equal(late.Surface, start.Surface);
        Assert.Null(current.FirstFrameTimeout(late));
        Assert.Null(current.FirstFrame(late, late.Surface, fade: true));
        Assert.NotNull(current.FirstFrame(start, start.Surface, fade: true));
    }
}
