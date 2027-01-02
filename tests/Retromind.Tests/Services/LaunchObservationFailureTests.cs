using System.Diagnostics;
using System.Globalization;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog.Comet;
using Retromind.Services.Stores.Gog.Playtime;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class LaunchObservationFailureTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private const string FaultMessage = "synthetic direct observation failure";

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public async Task GameplayAndCometLifetimesAreIndependentOfStatistics(bool recordStatistics, bool cancel, bool stop)
    {
        using var fixture = new GameFixture();
        using var deadline = new CancellationTokenSource(Deadline);
        using var tracking = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var item = fixture.Item;
        item.PauseDownloadsWhilePlaying = true;
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(Path.Combine(item.WorkingDirectory!, "queue.json"), errors, TimeProvider.System);
        manager.UpdateSettings(new() { GameplayDownloads = GameplayDownloadMode.PauseForSelected });
        var comet = new RecordingComet();
        var playtime = new RecordingPlaytime();
        var processes = new LaunchProcessService();
        var registrations = new List<(string Id, bool Pause)>();
        var ended = 0;
        var launcher = fixture.CreateLauncher(processes, errors, playtime, comet, (id, pause) =>
        {
            registrations.Add((id, pause));
            return new CountedSession(manager.BeginGameplaySession(id, pause), () => ended++);
        });
        var launch = launcher.LaunchAsync(item, recordStatistics: recordStatistics, cancellationToken: tracking.Token);
        Process? game = null;
        try
        {
            game = await fixture.GetLiveGameAsync(deadline.Token);
            await fixture.ReadStartLogAsync(deadline.Token);
            Assert.Equal(1, comet.StartCalls);
            Assert.Equal((item.Id, true), Assert.Single(registrations));
            Assert.True(manager.IsPlaying(item.Id));
            Assert.True(manager.IsPausedForGameplay);
            Assert.Null(manager.TryBeginExclusiveInstallAccess(item.Id));
            Assert.Equal(0, ended);
            Assert.Empty(playtime.Durations);

            if (cancel)
                await tracking.CancelAsync();
            else if (stop)
            {
                var window = TimeSpan.FromSeconds(5);
                Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                    await processes.RequestActiveSessionStopAsync(TimeSpan.Zero, window, deadline.Token));
                Assert.False(game.HasExited);
                Assert.Equal(LaunchSessionStopRequestResult.ForceStopRequested,
                    await processes.RequestActiveSessionStopAsync(TimeSpan.Zero, window, deadline.Token));
            }
            else
                fixture.ReleaseGame();

            var result = await launch.WaitAsync(deadline.Token);
            Assert.Equal(LaunchOutcome.Started, result.Outcome);
            Assert.Equal(!cancel, result.WasSessionTracked);
            Assert.Equal(stop, result.WasStoppedByUser);
            Assert.Equal(cancel, !game.HasExited);
            Assert.Equal(LaunchSessionStopRequestResult.NotAvailable, await launcher.RequestActiveSessionStopAsync());
            Assert.Single(registrations);
            Assert.Equal(1, ended);
            Assert.False(manager.IsPlaying(item.Id));
            Assert.False(manager.IsPausedForGameplay);
            using var access = manager.TryBeginExclusiveInstallAccess(item.Id);
            Assert.NotNull(access);
            Assert.Equal(cancel ? 1 : 0, comet.ImmediateDisposals);
            Assert.Equal(cancel ? 0 : 1, comet.CompleteCalls);
            var reports = recordStatistics && !cancel ? 1 : 0;
            Assert.Equal(reports, item.PlayCount);
            Assert.Equal(reports, playtime.Durations.Count);
            Assert.Equal(reports, playtime.SyncRequests);
            Assert.Empty(errors.Reports);
        }
        finally
        {
            fixture.ReleaseGame();
            using (game)
            {
                if (game != null) await game.WaitForExitAsync().WaitAsync(Deadline);
            }
            await launch.WaitAsync(Deadline);
            manager.Release();
        }
    }

    private sealed class CountedSession(IDisposable session, Action ended) : IDisposable
    {
        public void Dispose()
        {
            session.Dispose();
            ended();
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ObservedEarlyExitPublishesStatisticsBeforeGogAndWritesTheFinalLogLast(
        bool confirmUserStop, bool recordStatistics)
    {
        if (!OperatingSystem.IsLinux())
            return;

        AvaloniaTestDispatcher.EnsureStarted();
        using var fixture = new GameFixture(exitCode: 23);
        using var deadline = new CancellationTokenSource(Deadline);
        var gogEnqueue = new TaskCompletionSource<(DateTimeOffset StartedAtUtc, TimeSpan Duration)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var finishEnqueue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playtime = new RecordingPlaytime
        {
            BeforeEnqueueCompletes = (startedAtUtc, duration) =>
            {
                gogEnqueue.SetResult((startedAtUtc, duration));
                return finishEnqueue.Task.WaitAsync(deadline.Token);
            }
        };
        var processes = new LaunchProcessService();
        var errors = new RecordingErrorService();
        var launcher = fixture.CreateLauncher(processes, errors, playtime, new RecordingComet());
        var statistics = new List<(MediaItem Item, int Count, TimeSpan PlayTime, DateTime? LastPlayed)>();
        launcher.StatisticsUpdated += item => statistics.Add((item, item.PlayCount, item.TotalPlayTime, item.LastPlayed));
        var beforeLaunch = DateTimeOffset.UtcNow;
        var launch = launcher.LaunchAsync(fixture.Item, recordStatistics: recordStatistics, cancellationToken: deadline.Token);

        try
        {
            using var runningGame = await fixture.GetLiveGameAsync(deadline.Token);
            var initial = await fixture.ReadStartLogAsync(deadline.Token);
            var afterStart = DateTimeOffset.UtcNow;
            Assert.False(runningGame.HasExited);
            Assert.Empty(statistics);
            Assert.Empty(playtime.Durations);

            if (confirmUserStop)
            {
                var grace = TimeSpan.FromSeconds(30);
                Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                    await processes.RequestActiveSessionStopAsync(grace, grace, deadline.Token));
                using var stopCancellation = new CancellationTokenSource();
                var confirmation = processes.RequestActiveSessionStopAsync(grace, grace, stopCancellation.Token);
                Assert.False(confirmation.IsCompleted);
                await stopCancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => confirmation);
                Assert.False(runningGame.HasExited);
            }

            fixture.ReleaseGame();
            if (recordStatistics)
            {
                var request = await gogEnqueue.Task.WaitAsync(deadline.Token);
                Assert.Equal(TimeSpan.Zero, request.StartedAtUtc.Offset);
                Assert.InRange(request.StartedAtUtc, beforeLaunch, afterStart);
                Assert.InRange(request.Duration, TimeSpan.FromTicks(1), TimeSpan.FromSeconds(10));
                var publication = Assert.Single(statistics);
                Assert.Same(fixture.Item, publication.Item);
                Assert.Equal(1, publication.Count);
                Assert.Equal(request.Duration > TimeSpan.FromSeconds(5) ? request.Duration : TimeSpan.Zero,
                    publication.PlayTime);
                Assert.NotNull(publication.LastPlayed);
                Assert.Equal(LaunchSessionStopRequestResult.NotAvailable, await launcher.RequestActiveSessionStopAsync());
                Assert.Equal(0, playtime.SyncRequests);
                Assert.False(launch.IsCompleted);
                Assert.Equal(initial, await fixture.Logs.TryReadAsync(fixture.Item.Id));
                finishEnqueue.SetResult();
            }

            var result = await launch.WaitAsync(deadline.Token);
            Assert.True(result.IsStarted);
            Assert.True(result.WasSessionTracked);
            Assert.Equal(confirmUserStop, result.WasStoppedByUser);
            Assert.Equal(confirmUserStop ? LaunchOutcome.Started : LaunchOutcome.ExitedEarly, result.Outcome);
            Assert.Equal(confirmUserStop ? null : 23, result.ExitCode);
            Assert.Equal(recordStatistics ? 1 : 0, fixture.Item.PlayCount);
            Assert.Equal(recordStatistics ? 1 : 0, statistics.Count);
            Assert.Equal(recordStatistics ? 1 : 0, playtime.Durations.Count);
            Assert.Equal(recordStatistics ? 1 : 0, playtime.SyncRequests);
            Assert.Equal(recordStatistics, fixture.Item.LastPlayed.HasValue);
            if (!recordStatistics)
                Assert.Equal(TimeSpan.Zero, fixture.Item.TotalPlayTime);
            Assert.Empty(errors.Reports);

            var final = await fixture.Logs.TryReadAsync(fixture.Item.Id);
            Assert.Contains(confirmUserStop ? "Outcome: Tracked session stopped by user"
                : "Outcome: Process started and exited early with an error", final);
            Assert.Contains("Exit code: 23", final);
            Assert.Contains("fixture exit error", final);
        }
        finally
        {
            fixture.ReleaseGame();
            finishEnqueue.TrySetResult();
            await launch.WaitAsync(Deadline);
            await fixture.WaitForGameFileAsync("done", CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task TrackingFailureKeepsTheStartAndTheLiveProcessWithoutPublishingASession(
        bool afterRootExit, bool stopRequested)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new GameFixture(afterRootExit);
        using var deadline = new CancellationTokenSource(Deadline);
        var reachedObservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseObservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<TimeSpan?> FailObservationAsync(CancellationToken ct)
        {
            reachedObservation.SetResult();
            await releaseObservation.Task.WaitAsync(ct);
            throw new InvalidOperationException(FaultMessage);
        }

        var processes = new LaunchProcessService(
            waitForProcessExit: afterRootExit ? null : (_, ct) => FailObservationAsync(ct),
            waitForSuccessors: afterRootExit ? (_, _, ct) => FailObservationAsync(ct) : null);
        var errors = new RecordingErrorService();
        var playtime = new RecordingPlaytime();
        var comet = new RecordingComet();
        var launcher = fixture.CreateLauncher(processes, errors, playtime, comet);
        var statistics = 0;
        launcher.StatisticsUpdated += _ => statistics++;
        var launch = launcher.LaunchAsync(fixture.Item, cancellationToken: deadline.Token);

        try
        {
            await reachedObservation.Task.WaitAsync(deadline.Token);
            using var runningGame = await fixture.GetLiveGameAsync(deadline.Token);
            var initial = await fixture.ReadStartLogAsync(deadline.Token);
            Assert.Contains("Statistics: enabled", initial);
            Assert.False(launch.IsCompleted);
            Assert.False(runningGame.HasExited);
            Assert.Equal(0, statistics);

            if (!afterRootExit)
            {
                var grace = TimeSpan.FromSeconds(30);
                Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                    await processes.RequestActiveSessionStopAsync(grace, grace, deadline.Token));
                if (stopRequested)
                {
                    using var stopCancellation = new CancellationTokenSource();
                    var confirmation = processes.RequestActiveSessionStopAsync(grace, grace, stopCancellation.Token);
                    Assert.False(confirmation.IsCompleted);
                    await stopCancellation.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => confirmation);
                }
                else
                {
                    // Establish that the aborted session would qualify for local playtime under the old fallback.
                    await Task.Delay(TimeSpan.FromSeconds(5.1), deadline.Token);
                }
            }

            releaseObservation.SetResult();
            var result = await launch.WaitAsync(deadline.Token);

            Assert.True(result.IsStarted);
            Assert.Equal(afterRootExit ? LaunchOutcome.ExitedEarly : LaunchOutcome.Started, result.Outcome);
            Assert.Equal(afterRootExit ? 23 : null, result.ExitCode);
            Assert.False(result.WasSessionTracked);
            Assert.False(result.WasStoppedByUser);
            Assert.Equal(0, fixture.Item.PlayCount);
            Assert.Null(fixture.Item.LastPlayed);
            Assert.Equal(TimeSpan.Zero, fixture.Item.TotalPlayTime);
            Assert.Equal(0, statistics);
            Assert.Empty(playtime.Durations);
            Assert.Equal(0, playtime.SyncRequests);
            Assert.False(runningGame.HasExited);
            Assert.Equal(LaunchSessionStopRequestResult.NotAvailable, await launcher.RequestActiveSessionStopAsync());
            await comet.Completed.Task.WaitAsync(deadline.Token);
            Assert.Equal(0, comet.ImmediateDisposals);

            var diagnostic = Assert.Single(errors.Reports);
            Assert.Equal("Launcher.SessionTrackingFailed", diagnostic.Code);
            Assert.Equal(ErrorSeverity.Warning, diagnostic.Severity);
            Assert.Equal("DirectProcess", diagnostic.Context!["TrackingMode"]);
            Assert.Equal(afterRootExit ? "ObserveSuccessor" : "WaitForExit", diagnostic.Context["Phase"]);
            Assert.Equal(nameof(InvalidOperationException), diagnostic.Context["ExceptionType"]);
            Assert.Equal(fixture.Item.Id, diagnostic.Context["ItemId"]);
            Assert.Null(diagnostic.Exception);
            Assert.Null(Assert.Single(errors.Notifications));

            var final = await fixture.Logs.TryReadAsync(fixture.Item.Id);
            Assert.NotNull(final);
            Assert.DoesNotContain("Process started; session still running", final);
            Assert.Contains(afterRootExit ? "Outcome: Process started and exited early with an error"
                : "Outcome: Process started; session observation failed", final);
            Assert.DoesNotContain("Tracked session", final);
            if (afterRootExit)
            {
                Assert.Contains("Exit code: 23", final);
                Assert.Contains("fixture root error", final);
                Assert.Contains("fixture root error", result.ConsoleOutput);
            }
        }
        finally
        {
            fixture.ReleaseGame();
            releaseObservation.TrySetResult();
            await launch.WaitAsync(Deadline);
            await fixture.WaitForGameFileAsync("done", CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(23, false, false)]
    [InlineData(0, true, false)]
    [InlineData(0, false, true)]
    public async Task LaunchLogFailurePreservesTheOutcomeOfTheActualObservation(int exitCode, bool cancel, bool repeatFault)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new GameFixture(exitCode: exitCode);
        using var deadline = new CancellationTokenSource(Deadline);
        using var observationCancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var errors = new RecordingErrorService();
        var comet = new RecordingComet();
        var playtime = new RecordingPlaytime();
        var launcher = fixture.CreateLauncher(new LaunchProcessService(), errors, playtime, comet);
        var statistics = 0;
        launcher.StatisticsUpdated += _ => statistics++;
        var formattingFault = new LaunchLogFormattingFailure(repeatFault);
        var launch = LaunchWithLogFormattingFailure(launcher, fixture.Item, formattingFault, observationCancellation.Token);

        try
        {
            using var runningGame = await fixture.GetLiveGameAsync(deadline.Token);
            Assert.Equal(1, formattingFault.Injections);
            Assert.False(runningGame.HasExited);
            Assert.False(launch.IsCompleted);
            Assert.False(fixture.Logs.HasLog(fixture.Item.Id));
            Assert.Equal(0, statistics);
            Assert.Empty(playtime.Durations);
            Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed, await launcher.RequestActiveSessionStopAsync());

            if (cancel)
                await observationCancellation.CancelAsync();
            else
                fixture.ReleaseGame();

            var result = await launch.WaitAsync(deadline.Token);
            Assert.True(result.IsStarted);
            Assert.Equal(exitCode == 0 ? LaunchOutcome.Started : LaunchOutcome.ExitedEarly, result.Outcome);
            Assert.Equal(exitCode == 0 ? null : exitCode, result.ExitCode);
            Assert.Equal(!cancel, result.WasSessionTracked);
            Assert.False(result.WasStoppedByUser);
            Assert.Equal(LaunchSessionStopRequestResult.NotAvailable, await launcher.RequestActiveSessionStopAsync());

            if (cancel)
            {
                Assert.False(runningGame.HasExited);
                Assert.Equal(0, fixture.Item.PlayCount);
                Assert.Null(fixture.Item.LastPlayed);
                Assert.Equal(TimeSpan.Zero, fixture.Item.TotalPlayTime);
                Assert.Equal(0, statistics);
                Assert.Empty(playtime.Durations);
                Assert.Equal(0, playtime.SyncRequests);
                Assert.Equal(1, comet.ImmediateDisposals);
                Assert.False(comet.Completed.Task.IsCompleted);
            }
            else
            {
                await comet.Completed.Task.WaitAsync(deadline.Token);
                Assert.Equal(0, comet.ImmediateDisposals);
                Assert.Equal(1, fixture.Item.PlayCount);
                Assert.Equal(1, statistics);
                Assert.True(Assert.Single(playtime.Durations) > TimeSpan.Zero);
                Assert.Equal(1, playtime.SyncRequests);
            }

            var phases = repeatFault ? new[] { "InitialLog", "FinalLog" } : ["InitialLog"];
            Assert.Equal(phases.Length, formattingFault.Injections);
            Assert.Equal(phases, errors.Reports.Select(report => report.Context!["Phase"]));
            Assert.All(errors.Reports, report =>
            {
                Assert.Equal("Launcher.LaunchLogFailed", report.Code);
                Assert.Equal(ErrorSeverity.Warning, report.Severity);
                Assert.Equal(fixture.Item.Id, report.Context!["ItemId"]);
                Assert.Equal(nameof(InvalidOperationException), report.Context["ExceptionType"]);
                Assert.Null(report.Exception);
            });
            var log = await fixture.Logs.TryReadAsync(fixture.Item.Id);
            if (repeatFault)
                Assert.Null(log);
            else
            {
                Assert.NotNull(log);
                Assert.DoesNotContain("Outcome: StartFailed", log);
                if (exitCode != 0)
                {
                    Assert.Contains("Outcome: Process started and exited early with an error", log);
                    Assert.Contains($"Exit code: {exitCode}", log);
                    Assert.Contains("fixture exit error", log);
                    Assert.Contains("fixture exit error", result.ConsoleOutput);
                }
                else if (!cancel)
                    Assert.Contains("Outcome: Tracked session completed", log);
            }
        }
        finally
        {
            fixture.ReleaseGame();
            await launch.WaitAsync(Deadline);
            await fixture.WaitForGameFileAsync("done", CancellationToken.None);
        }
    }

    [Fact]
    public async Task FailureToLogAnActualStartFailurePreservesTheOriginalStartError()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new GameFixture();
        var missingExecutable = Path.Combine(fixture.Item.WorkingDirectory!, "missing-program");
        fixture.Item.Files[0].Path = missingExecutable;
        var errors = new RecordingErrorService();
        var comet = new RecordingComet();
        var playtime = new RecordingPlaytime();
        var launcher = fixture.CreateLauncher(new LaunchProcessService(), errors, playtime, comet);
        var formattingFault = new LaunchLogFormattingFailure();

        var result = await LaunchWithLogFormattingFailure(launcher, fixture.Item, formattingFault, CancellationToken.None)
            .WaitAsync(Deadline);

        Assert.Equal(LaunchOutcome.StartFailed, result.Outcome);
        Assert.False(result.IsStarted);
        Assert.False(result.WasSessionTracked);
        Assert.Contains(missingExecutable, result.ErrorMessage);
        Assert.DoesNotContain(LaunchLogFormattingFailure.Message, result.ErrorMessage);
        Assert.Equal(1, formattingFault.Injections);
        Assert.Equal(1, comet.ImmediateDisposals);
        Assert.False(comet.Completed.Task.IsCompleted);
        Assert.Empty(playtime.Durations);
        Assert.Equal(0, fixture.Item.PlayCount);
        Assert.Equal(LaunchSessionStopRequestResult.NotAvailable, await launcher.RequestActiveSessionStopAsync());

        var diagnostic = Assert.Single(errors.Reports);
        Assert.Equal("Launcher.LaunchLogFailed", diagnostic.Code);
        Assert.Equal("StartFailureLog", diagnostic.Context!["Phase"]);
    }

    private static Task<LaunchResult> LaunchWithLogFormattingFailure(LauncherService launcher, MediaItem item,
        LaunchLogFormattingFailure formattingFault, CancellationToken ct)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = formattingFault;
            return launcher.LaunchAsync(item, cancellationToken: ct);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    // LaunchLogBuilder formats the date independently for the initial and final records.
    private sealed class LaunchLogFormattingFailure(bool repeatFault = false) : CultureInfo("en-US")
    {
        internal const string Message = "synthetic launch log formatting failure";
        internal int Injections { get; private set; }

        public override object? GetFormat(Type? formatType)
        {
            if (formatType == typeof(DateTimeFormatInfo) && (repeatFault || Injections == 0))
            {
                Injections++;
                throw new InvalidOperationException(Message);
            }
            return base.GetFormat(formatType);
        }
    }

    private sealed class GameFixture : IDisposable
    {
        private readonly TemporaryDirectory _temp = new();

        internal GameFixture(bool launchSuccessor = false, int exitCode = 0)
        {
            var script = _temp.CreateFile("game.sh", """
                #!/bin/sh
                if [ "$1" = "bootstrap" ]; then
                    "$0" game 0 </dev/null >/dev/null 2>&1 &
                    printf 'fixture root error\n' >&2
                    exit 23
                fi
                printf '%s\n' "$$" > starting
                mv starting ready
                for attempt in $(seq 1 800); do
                    if [ -f release ]; then
                        if [ "$2" != "0" ]; then
                            printf 'fixture exit error\n' >&2
                        fi
                        touch done
                        exit "$2"
                    fi
                    sleep 0.05
                done
                exit 94
                """);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Item = new MediaItem("GOG tracking fixture")
            {
                MediaType = MediaType.Native,
                Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = script }],
                LauncherArgs = launchSuccessor ? "bootstrap" : $"game {exitCode.ToString(CultureInfo.InvariantCulture)}",
                WorkingDirectory = _temp.RootPath,
                CustomFields =
                {
                    [CustomFieldKeyHelper.StoreProviderId] = "gog",
                    [CustomFieldKeyHelper.StoreGameId] = "123"
                }
            };
            Logs = new LaunchLogService(_temp.GetPath("logs"));
        }

        internal MediaItem Item { get; }
        internal LaunchLogService Logs { get; }

        internal LauncherService CreateLauncher(LaunchProcessService processes, RecordingErrorService errors,
            RecordingPlaytime playtime, RecordingComet comet, Func<string, bool, IDisposable>? beginSession = null)
        {
            var settings = new AppSettings { EnableGogGalaxyIntegration = true };
            return new LauncherService(_temp.RootPath, settings, Logs,
                new LaunchPlaylistService(_temp.RootPath, errors), new LaunchEnvironmentService(),
                new WinePrefixService(_temp.RootPath, settings), processes,
                new ProtonPrefixRelocationService(_temp.RootPath, settings), new SteamProcessTrackingService(),
                comet, playtime, errors, beginItemGameplaySession: beginSession);
        }

        internal async Task<Process> GetLiveGameAsync(CancellationToken ct)
        {
            await WaitForGameFileAsync("ready", ct);
            var pid = int.Parse(await File.ReadAllTextAsync(_temp.GetPath("ready"), ct), CultureInfo.InvariantCulture);
            return Process.GetProcessById(pid);
        }

        internal async Task<string> ReadStartLogAsync(CancellationToken ct)
        {
            while (true)
            {
                var log = await Logs.TryReadAsync(Item.Id);
                if (log?.Contains("Outcome: Process started; session still running", StringComparison.Ordinal) == true)
                    return log;
                await Task.Delay(20, ct);
            }
        }

        internal async Task WaitForGameFileAsync(string name, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Deadline);
            while (!File.Exists(_temp.GetPath(name)))
                await Task.Delay(20, timeout.Token);
        }

        internal void ReleaseGame() => _temp.CreateFile("release");
        public void Dispose() => _temp.Dispose();
    }

    private sealed class RecordingComet : IGogCometSessionService, IGogCometGameSession
    {
        internal TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int StartCalls { get; private set; }
        internal int CompleteCalls { get; private set; }
        internal int ImmediateDisposals { get; private set; }

        public Task<IGogCometGameSession?> TryStartAsync(
            MediaItem item, Action<CometProcessLifetime> startProcess, CancellationToken ct = default)
        {
            StartCalls++;
            return Task.FromResult<IGogCometGameSession?>(this);
        }

        public Task CompleteAsync(CancellationToken ct = default)
        {
            CompleteCalls++;
            Completed.TrySetResult();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            ImmediateDisposals++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingPlaytime : IGogPlaytimeSyncService
    {
        internal List<TimeSpan> Durations { get; } = [];
        internal int SyncRequests { get; private set; }
        internal Func<DateTimeOffset, TimeSpan, Task>? BeforeEnqueueCompletes { get; init; }

        public Task EnqueueSessionAsync(MediaItem item, DateTimeOffset startedAtUtc, TimeSpan duration,
            CancellationToken cancellationToken = default)
        {
            Durations.Add(duration);
            return BeforeEnqueueCompletes?.Invoke(startedAtUtc, duration) ?? Task.CompletedTask;
        }

        public void RequestPendingSync() => SyncRequests++;
        public Task TrySyncPendingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
