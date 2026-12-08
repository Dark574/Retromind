using System;

namespace Retromind.Services;

internal enum ProcessObservationOutcome
{
    Unattributed,
    ObservedEnd,
    Handoff,
    ExpectedProcessNotFound,
    Cancelled,
    Failed
}

internal enum ObservedExitSource { DirectRoot, Handoff }

internal readonly record struct ObservedProcessExit(int Code, ObservedExitSource Source);

internal readonly record struct ProcessObservationResult(
    ProcessObservationOutcome Outcome,
    TimeSpan? Duration = null,
    ObservedProcessExit? Exit = null,
    string? MissingWatchedProcessName = null);

internal readonly record struct LaunchCompletionDecision(
    TimeSpan? LocalPlayTime,
    TimeSpan? GogPlaytime,
    LaunchResult Result,
    string LogOutcome)
{
    private const int MinPlayTimeSeconds = 5;
    private static readonly TimeSpan EarlyFailureThreshold = TimeSpan.FromSeconds(10);

    internal static LaunchCompletionDecision Evaluate(
        ProcessObservationResult observation,
        TimeSpan elapsed,
        TimeSpan processStartedAt,
        bool isDelegatedCommand,
        bool tracksByName,
        bool wasStoppedByUser,
        bool recordStatistics,
        string? consoleOutput)
    {
        var wasSessionTracked = observation.Outcome == ProcessObservationOutcome.ObservedEnd;
        var sessionDuration = observation.Duration ?? elapsed - processStartedAt;
        TimeSpan? localPlayTime = null;
        if (recordStatistics)
        {
            if (wasSessionTracked)
            {
                // Name-based tracking has no measured duration. Local statistics use the full launch time.
                var localDuration = observation.Duration ?? elapsed;
                var seconds = localDuration.TotalSeconds;
                if (seconds > 0)
                    localPlayTime = seconds > MinPlayTimeSeconds ? localDuration : TimeSpan.Zero;
            }
            else if (isDelegatedCommand &&
                     observation.Outcome != ProcessObservationOutcome.Cancelled &&
                     observation.Exit is null or { Source: ObservedExitSource.Handoff, Code: 0 })
            {
                localPlayTime = TimeSpan.Zero;
            }
        }

        TimeSpan? gogPlaytime = recordStatistics && wasSessionTracked ? sessionDuration : null;
        var (result, logOutcome) = observation switch
        {
            { MissingWatchedProcessName: { } name } =>
                (LaunchResult.WatchedProcessNotFound(name, consoleOutput),
                    "Launcher started, but the configured game process was not found"),
            _ when wasSessionTracked && wasStoppedByUser =>
                (LaunchResult.TrackedSessionStoppedByUser, "Tracked session stopped by user"),
            { Exit: { Code: not 0 } exit } when sessionDuration <= EarlyFailureThreshold =>
                (LaunchResult.ExitedEarly(exit.Code, consoleOutput, wasSessionTracked),
                    "Process started and exited early with an error"),
            _ when wasSessionTracked =>
                (LaunchResult.TrackedSessionCompleted, "Tracked session completed"),
            { Outcome: ProcessObservationOutcome.Failed } when !isDelegatedCommand && !tracksByName =>
                (LaunchResult.Started, "Process started; session observation failed"),
            _ => (LaunchResult.Started, "Launch handed off successfully")
        };
        return new LaunchCompletionDecision(localPlayTime, gogPlaytime, result, logOutcome);
    }
}
