using Retromind.Services;

namespace Retromind.Tests.Services;

public sealed class LaunchCompletionDecisionTests
{
    [Fact]
    public void NamedWatchUsesFullLaunchTimeLocallyAndTimeAfterProcessStartForGog()
    {
        var decision = LaunchCompletionDecision.Evaluate(
            new(ProcessObservationOutcome.ObservedEnd), TimeSpan.FromSeconds(65), TimeSpan.FromSeconds(10),
            isDelegatedCommand: false, tracksByName: true, wasStoppedByUser: false, recordStatistics: true,
            consoleOutput: null);

        Assert.Equal(LaunchResult.TrackedSessionCompleted, decision.Result);
        Assert.Equal(TimeSpan.FromSeconds(65), decision.LocalPlayTime);
        Assert.Equal(TimeSpan.FromSeconds(55), decision.GogPlaytime);
    }

    [Theory]
    [InlineData(10 * TimeSpan.TicksPerSecond, true)]
    [InlineData(10 * TimeSpan.TicksPerSecond + 1, false)]
    public void MeasuredDurationControlsEarlyExitWithoutSuppressingTrackedPlaytime(long durationTicks, bool early)
    {
        var duration = TimeSpan.FromTicks(durationTicks);
        var decision = LaunchCompletionDecision.Evaluate(
            new(ProcessObservationOutcome.ObservedEnd, duration, new(23, ObservedExitSource.DirectRoot)),
            TimeSpan.FromSeconds(37), TimeSpan.FromSeconds(12),
            isDelegatedCommand: false, tracksByName: false, wasStoppedByUser: false, recordStatistics: true,
            consoleOutput: "root output");

        Assert.Equal(early ? LaunchResult.ExitedEarly(23, "root output") : LaunchResult.TrackedSessionCompleted,
            decision.Result);
        Assert.Equal(duration, decision.LocalPlayTime);
        Assert.Equal(duration, decision.GogPlaytime);
        Assert.Equal(early ? "Process started and exited early with an error" : "Tracked session completed",
            decision.LogOutcome);
    }

    [Theory]
    [InlineData(false, 10 * TimeSpan.TicksPerSecond, true)]
    [InlineData(false, 10 * TimeSpan.TicksPerSecond + 1, false)]
    [InlineData(true, 10 * TimeSpan.TicksPerSecond, true)]
    public void IncompleteObservationUsesProcessStartOffsetForAnAlreadyObservedRootExit(
        bool cancelled, long runtimeTicks, bool early)
    {
        var processStartedAt = TimeSpan.FromSeconds(4);
        var elapsed = processStartedAt + TimeSpan.FromTicks(runtimeTicks);
        var decision = LaunchCompletionDecision.Evaluate(
            new(cancelled ? ProcessObservationOutcome.Cancelled : ProcessObservationOutcome.Failed,
                Exit: new(23, ObservedExitSource.DirectRoot)),
            elapsed, processStartedAt, isDelegatedCommand: false, tracksByName: false, wasStoppedByUser: false,
            recordStatistics: true, consoleOutput: "root output");

        Assert.Equal(early ? LaunchResult.ExitedEarly(23, "root output", wasSessionTracked: false) : LaunchResult.Started,
            decision.Result);
        Assert.Null(decision.LocalPlayTime);
        Assert.Null(decision.GogPlaytime);
        Assert.Equal(early ? "Process started and exited early with an error" : "Process started; session observation failed",
            decision.LogOutcome);
    }

    [Fact]
    public void MissingWatchedProcessKeepsItsOwnResultAndConsoleOutput()
    {
        var decision = LaunchCompletionDecision.Evaluate(
            new(ProcessObservationOutcome.ExpectedProcessNotFound, MissingWatchedProcessName: "game"),
            TimeSpan.FromSeconds(61), TimeSpan.FromSeconds(1),
            isDelegatedCommand: false, tracksByName: true, wasStoppedByUser: false, recordStatistics: true,
            consoleOutput: "launcher output");

        Assert.Equal(LaunchResult.WatchedProcessNotFound("game", "launcher output"), decision.Result);
        Assert.Null(decision.LocalPlayTime);
        Assert.Null(decision.GogPlaytime);
        Assert.Equal("Launcher started, but the configured game process was not found", decision.LogOutcome);
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(0, false, true)]
    [InlineData(23, false, false)]
    [InlineData(0, true, false)]
    public void ADelegatedHandoffCanOnlyRecordAStart(int? exitCode, bool cancelled, bool recordsStart)
    {
        var decision = LaunchCompletionDecision.Evaluate(
            new(cancelled ? ProcessObservationOutcome.Cancelled : ProcessObservationOutcome.Handoff,
                Exit: exitCode is { } code ? new ObservedProcessExit(code, ObservedExitSource.Handoff) : null),
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1),
            isDelegatedCommand: true, tracksByName: false, wasStoppedByUser: false, recordStatistics: true,
            consoleOutput: "handoff output");

        Assert.Equal(exitCode == 23
            ? LaunchResult.ExitedEarly(23, "handoff output", wasSessionTracked: false)
            : LaunchResult.Started, decision.Result);
        Assert.Equal(recordsStart ? TimeSpan.Zero : (TimeSpan?)null, decision.LocalPlayTime);
        Assert.Null(decision.GogPlaytime);
    }

    [Theory]
    [InlineData(true, "Launch handed off successfully")]
    [InlineData(false, "Process started; session observation failed")]
    public void FailureLogDistinguishesTheEffectiveNamedWatchFromTheRootPath(bool tracksByName, string logOutcome)
    {
        var decision = LaunchCompletionDecision.Evaluate(
            new(ProcessObservationOutcome.Failed), TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(1),
            isDelegatedCommand: false, tracksByName: tracksByName, wasStoppedByUser: false, recordStatistics: true,
            consoleOutput: null);

        Assert.Equal(LaunchResult.Started, decision.Result);
        Assert.Null(decision.LocalPlayTime);
        Assert.Null(decision.GogPlaytime);
        Assert.Equal(logOutcome, decision.LogOutcome);
    }
}
