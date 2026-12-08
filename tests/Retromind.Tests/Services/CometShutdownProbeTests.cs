using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Xunit.Abstractions;

namespace Retromind.Tests.Services;

public sealed class CometShutdownProbeTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("active-close")]
    [InlineData("active-lifetime")]
    [InlineData("failed-save-exit")]
    public async Task FinalHostExitStopsOnlyTheOwnedSidecarDuringAnActiveGame(string scenario)
    {
        if (!OperatingSystem.IsLinux()) return;

        using var temp = new TemporaryDirectory();
        var run = await RunProbeAsync(temp.RootPath, scenario);

        AssertReleasedPort(run, gameSurvived: true);
        var active = run.Step("active");
        Assert.True(active.GameAlive);
        Assert.True(active.CometAlive);
        if (scenario != "active-lifetime")
        {
            var prepared = run.Step("prepared");
            Assert.True(prepared.GameAlive);
            Assert.True(prepared.CometAlive);
            Assert.Equal(scenario == "failed-save-exit", prepared.SaveFailed);
            Assert.InRange(prepared.Milliseconds!.Value, 4_900, 8_000);
        }
        var cleanup = run.Step("cleanup");
        Assert.True(cleanup.GameAlive);
        Assert.False(cleanup.CometAlive);
        Assert.Equal(0, cleanup.Completes);
        Assert.InRange(cleanup.Disposes, scenario == "active-lifetime" ? 0 : 1, 1);
        AssertNoPublication(cleanup);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("pending-close")]
    [InlineData("pending-lifetime")]
    [InlineData("end-in-grace")]
    [InlineData("transition")]
    public async Task ObservedGameEndAndShutdownPublishExactlyOnce(string scenario)
    {
        if (!OperatingSystem.IsLinux()) return;

        using var temp = new TemporaryDirectory();
        var run = await RunProbeAsync(temp.RootPath, scenario);
        AssertReleasedPort(run, gameSurvived: false);
        var final = run.Step("cleanup");
        AssertPublication(final);
        Assert.Equal(scenario == "end-in-grace" ? 0 : 1, final.Completes);
        Assert.Equal(scenario == "end-in-grace" ? 1 : 0, final.Disposes);
        if (scenario != "pending-lifetime")
            Assert.True(final.Released);
        if (scenario is "normal" or "pending-close" or "pending-lifetime")
            Assert.True(run.Step("pending").CometAlive);
        if (scenario == "end-in-grace")
            Assert.InRange(run.Step("prepared").Milliseconds!.Value, 0, 4_000);
        if (scenario == "transition")
            Assert.True(run.Step("transition-paused").CometAlive);
    }

    [Theory]
    [InlineData("resume-active")]
    [InlineData("resume-deferred")]
    [InlineData("resume-starting")]
    public async Task CancelledClosePreservesActiveAndStartingCometAndReplaysStatisticsOnce(string scenario)
    {
        if (!OperatingSystem.IsLinux()) return;

        using var temp = new TemporaryDirectory();
        var run = await RunProbeAsync(temp.RootPath, scenario);
        AssertReleasedPort(run, gameSurvived: false);
        Assert.True(run.Step("prepared").SaveFailed);
        var resumed = run.Step("resumed");
        Assert.False(resumed.Closing);
        if (scenario == "resume-deferred")
        {
            var frozen = run.Step("frozen");
            Assert.Equal(0, frozen.StatisticEvents);
            Assert.Equal(1, frozen.PlaytimeRequests);
            AssertPublication(resumed);
        }
        else
        {
            Assert.True(resumed.CometAlive);
            Assert.Equal(scenario == "resume-active", resumed.GameAlive);
            AssertNoPublication(resumed);
            if (scenario == "resume-starting")
            {
                var ready = run.Step("ready-during-close");
                Assert.True(ready.CometAlive);
                Assert.False(ready.GameAlive);
                Assert.Equal(0, ready.Disposes);
            }
        }
        AssertPublication(run.Step("result"));
    }

    [Theory]
    [InlineData("early-preparation", false)]
    [InlineData("startup-close", true)]
    [InlineData("late-readiness", true)]
    [InlineData("ready-then-close", true)]
    public async Task SealingDuringStartupPreventsBothAnOrphanAndANewGame(string scenario, bool processHadStarted)
    {
        if (!OperatingSystem.IsLinux()) return;

        using var temp = new TemporaryDirectory();
        var run = await RunProbeAsync(temp.RootPath, scenario);
        AssertReleasedPort(run, gameSurvived: false);
        Assert.Equal(processHadStarted, run.Step("starting").CometAlive);
        Assert.False(run.Step("cleanup").CometAlive);
        var result = run.Step("result");
        Assert.Equal(LaunchOutcome.StartFailed, result.Outcome);
        Assert.Equal(scenario is "late-readiness" or "ready-then-close" ? 1 : 0, result.Disposes);
        if (scenario == "ready-then-close")
        {
            var ready = run.Step("ready-during-close");
            Assert.True(ready.CometAlive);
            Assert.False(ready.GameAlive);
            Assert.Equal(0, ready.Disposes);
        }
        AssertNoPublication(result);
    }

    [Fact]
    public async Task AdvancingAPausedPendingTransitionAfterFinalCleanupCannotRepublishIt()
    {
        if (!OperatingSystem.IsLinux()) return;

        using var temp = new TemporaryDirectory();
        var run = await RunProbeAsync(temp.RootPath, "late-pending");
        AssertReleasedPort(run, gameSurvived: false);
        Assert.True(run.Step("transition-paused").CometAlive);
        var cleanup = run.Step("cleanup");
        Assert.Contains("GogComet.CleanupTimedOut", cleanup.Errors);
        Assert.DoesNotContain("GogComet.ExitUnconfirmed", cleanup.Errors);
        Assert.False(cleanup.CometAlive);
        var result = run.Step("result");
        Assert.True(result.Released);
        Assert.Equal(1, result.Completes);
        Assert.Equal(0, result.Disposes);
        Assert.True(result.Tracked);
        Assert.Equal(0, result.StatisticEvents);
        Assert.Equal(1, result.PlaytimeRequests);
    }

    [Theory]
    [InlineData("concurrent-release")]
    [InlineData("cleanup-timeout")]
    public async Task CompetingCleanupSharesTheReleaseAndTheWaitIsBounded(string scenario)
    {
        if (!OperatingSystem.IsLinux()) return;

        using var temp = new TemporaryDirectory();
        var run = await RunProbeAsync(temp.RootPath, scenario);
        AssertReleasedPort(run, gameSurvived: true);
        var first = run.Step("first-cleanup");
        Assert.False(first.CometAlive);
        Assert.Equal(1, first.Disposes);
        var timeout = scenario == "cleanup-timeout";
        Assert.Equal(timeout, first.Errors.Contains("GogComet.CleanupTimedOut"));
        Assert.DoesNotContain("GogComet.ExitUnconfirmed", first.Errors);
        Assert.Equal(!timeout, first.Released);
        Assert.InRange(first.Milliseconds!.Value, timeout ? 900 : 0, 3_000);
        if (!timeout)
            Assert.True(run.Step("second-cleanup").Released);
        Assert.True(run.Step("release-complete").Released);
        AssertNoPublication(run.Step("release-complete"));
    }

    [Theory]
    [InlineData("startup-fail", true)]
    [InlineData("startup-cancel", false)]
    [InlineData("foreign-port", true)]
    public async Task StartupErrorsAndCancellationCleanOnlyTheOwnedAttempt(string scenario, bool gameWasObserved)
    {
        if (!OperatingSystem.IsLinux()) return;

        using var temp = new TemporaryDirectory();
        var run = await RunProbeAsync(temp.RootPath, scenario);
        Assert.Equal(0, run.HostExitCode);
        Assert.False(run.GameSurvived);
        Assert.False(run.CometSurvived);
        var foreign = scenario == "foreign-port";
        Assert.Equal(foreign, run.ForeignSurvived);
        Assert.Equal(!foreign, run.PortFree);
        var result = run.Step("result");
        Assert.NotNull(result.StartFailure);
        Assert.Equal(gameWasObserved, result.Tracked);
        if (gameWasObserved) AssertPublication(result);
        else AssertNoPublication(result);
    }

    [Fact]
    public async Task ASecondHostCanUseTheSamePortAfterConfirmedClose()
    {
        if (!OperatingSystem.IsLinux()) return;

        using var first = new TemporaryDirectory();
        var closed = await RunProbeAsync(first.RootPath, "active-close");
        AssertReleasedPort(closed, gameSurvived: true);
        using var second = new TemporaryDirectory();
        var restarted = await RunProbeAsync(second.RootPath, "normal", closed.Port);
        Assert.Equal(closed.Port, restarted.Port);
        Assert.True(restarted.Step("active").CometAlive);
        AssertReleasedPort(restarted, gameSurvived: false);
        AssertPublication(restarted.Step("result"));
    }

    private async Task<CometProbeRun> RunProbeAsync(string profile, string scenario, int port = 0)
    {
        var run = await CometProbeProgram.RunAsync(profile, scenario, port);
        output.WriteLine($"{scenario}: host exit {run.HostExitCode} after {run.Milliseconds:F0} ms, " +
            $"game alive {run.GameSurvived}, Sidecar alive {run.CometSurvived}, port {run.Port} free {run.PortFree}");
        foreach (var step in run.Observations.Where(step => step.Milliseconds.HasValue))
            output.WriteLine($"{step.Name}: {step.Milliseconds:F0} ms, disposals {step.Disposes}, " +
                $"completions {step.Completes}, diagnostics [{string.Join(", ", step.Errors)}]");
        return run;
    }

    private static void AssertReleasedPort(CometProbeRun run, bool gameSurvived)
    {
        Assert.Equal(0, run.HostExitCode);
        Assert.Equal(gameSurvived, run.GameSurvived);
        Assert.False(run.CometSurvived);
        Assert.True(run.PortFree);
    }

    private static void AssertPublication(CometProbeObservation observation)
    {
        Assert.Equal(1, observation.Plays);
        Assert.True(observation.LastPlayed);
        Assert.Equal(1, observation.StatisticEvents);
        Assert.Equal(1, observation.PlaytimeRequests);
        Assert.Equal(1, observation.SyncRequests);
    }

    private static void AssertNoPublication(CometProbeObservation observation)
    {
        Assert.Equal(0, observation.Plays);
        Assert.False(observation.LastPlayed);
        Assert.Equal(0, observation.PlaySeconds);
        Assert.Equal(0, observation.StatisticEvents);
        Assert.Equal(0, observation.PlaytimeRequests);
        Assert.Equal(0, observation.SyncRequests);
    }
}
