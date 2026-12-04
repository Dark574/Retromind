using System.Threading.Channels;
using System.Diagnostics;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services;

public sealed partial class DownloadManagerTests
{
    [Theory]
    [InlineData(true, "sign-in")]
    [InlineData(true, "network")]
    [InlineData(true, "unsafe")]
    [InlineData(true, "space")]
    [InlineData(false, "archive")]
    [InlineData(false, "network")]
    public async Task RepairFailureKeepsTheCauseAcrossRestartAndAllowsFollowingTransfers(bool epic, string failure)
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("queue.json");
        var job = Job("repair", DownloadState.RepairRequired) with
        {
            Store = epic ? DownloadStore.Epic : DownloadStore.Gog,
            Reason = DownloadReason.InstallInterrupted
        };
        Seed(path, job);
        var follower = Signal();
        var attempts = 0;
        var errors = new RecordingErrorService();
        var first = new DownloadManagerService(path, errors, TimeProvider.System);
        first.Start(new(), (work, _) =>
        {
            if (work.Job.Id != job.Id)
            {
                follower.TrySetResult();
                return Task.FromResult(new DownloadOutcome(DownloadState.Completed));
            }

            Assert.True(work.Job.RepairRequested);
            Interlocked.Increment(ref attempts);
            return failure switch
            {
                "sign-in" => Task.FromResult(new DownloadOutcome(DownloadState.Failed, DownloadReason.SignIn)),
                "network" => throw new HttpRequestException("Fixture network unavailable."),
                "unsafe" => Task.FromResult(new DownloadOutcome(DownloadState.Failed, DownloadReason.UnsafeDirectory)),
                "space" => Task.FromResult(new DownloadOutcome(DownloadState.WaitingForSpace, DownloadReason.InstallationSpace)),
                _ => Task.FromResult(new DownloadOutcome(DownloadState.Failed, DownloadReason.ArchiveVolumeMissing))
            };
        });
        DownloadReason expected = failure switch
        {
            "sign-in" => DownloadReason.SignIn,
            "network" => DownloadReason.NetworkFailure,
            "unsafe" => DownloadReason.UnsafeDirectory,
            "space" => DownloadReason.InstallationSpace,
            _ => DownloadReason.ArchiveVolumeMissing
        };
        try
        {
            Assert.True(first.Change(job.Id, DownloadAction.Repair));
            Assert.True(first.Enqueue("follower", DownloadStore.Gog, DownloadKind.Update));
            await follower.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, attempts);
            Assert.True(first.GetQueueStatus().NeedsRepair);
            Assert.Equal(expected, first.Snapshot().Single(row => row.Job.Id == job.Id).Job.Reason);
        }
        finally
        {
            await first.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            first.Release();
        }

        var restarted = new DownloadManagerService(path, errors, TimeProvider.System);
        var repaired = Signal();
        restarted.Start(new(), (work, _) =>
        {
            Assert.True(work.Job.RepairRequested);
            Assert.True(work.BeginInstallation());
            repaired.TrySetResult();
            return Task.FromResult(new DownloadOutcome(DownloadState.Completed, DownloadReason.SavePending));
        });
        try
        {
            var restored = restarted.Snapshot().Single(row => row.Job.Id == job.Id).Job;
            Assert.Equal(DownloadState.RepairRequired, restored.State);
            Assert.Equal(expected, restored.Reason);
            Assert.True(restarted.Change(job.Id, DownloadAction.Repair));
            await repaired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var complete = await ObserveJobAsync(restarted, job.Id, row => row.State == DownloadState.Completed);
            Assert.Equal(DownloadReason.SavePending, complete.Reason);
            Assert.False(complete.RepairRequested);
            Assert.False(restarted.GetQueueStatus().NeedsRepair);
        }
        finally
        {
            await restarted.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            restarted.Release();
        }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("pause")]
    [InlineData("global-pause")]
    [InlineData("shutdown")]
    public async Task InterruptingARepairPreflightKeepsTheRepairNotice(string interruption)
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("queue.json");
        var revision = new string('A', 64);
        var job = Job("repair", DownloadState.RepairRequired) with
        {
            Revision = revision, PayloadReady = true, PayloadRevision = revision
        };
        Seed(path, job);
        var firstAttempt = Signal();
        var left = Signal();
        var releaseWorker = Signal();
        var settled = Signal();
        var repairAvailable = Signal();
        var attempts = 0;
        var expected = interruption == "pause" ? DownloadState.Paused : DownloadState.RepairRequired;
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Changed += () =>
        {
            if (releaseWorker.Task.IsCompleted && manager.GetFinishingInterruption(job.Id) == null &&
                manager.Snapshot().Single().Job.State == expected)
                settled.TrySetResult();
        };
        manager.Start(new(), async (work, ct) =>
        {
            if (Interlocked.Increment(ref attempts) > 1)
            {
                Assert.True(work.BeginInstallation());
                return new DownloadOutcome(DownloadState.Completed);
            }
            firstAttempt.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally
            {
                left.TrySetResult();
                await releaseWorker.Task;
            }
            return new DownloadOutcome(DownloadState.Completed);
        });

        DownloadManagerViewModel? view = null;
        try
        {
            Assert.True(manager.Change(job.Id, DownloadAction.Repair));
            await firstAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(manager.GetQueueStatus().NeedsRepair);

            Task? stopping = null;
            switch (interruption)
            {
                case "pause":
                    Assert.True(manager.Change(job.Id, DownloadAction.Pause));
                    break;
                case "cancel":
                    Assert.True(manager.Change(job.Id, DownloadAction.Cancel));
                    break;
                case "global-pause":
                    manager.ToggleQueuePause();
                    Assert.True(manager.IsQueuePaused);
                    break;
                case "shutdown":
                    stopping = manager.StopAsync();
                    break;
            }

            await left.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (interruption == "pause")
            {
                Assert.Equal(DownloadState.Paused, manager.GetFinishingInterruption(job.Id));
                Assert.False(manager.Change(job.Id, DownloadAction.Resume));
            }
            if (interruption == "cancel")
            {
                Assert.Equal(DownloadState.RepairRequired, manager.Snapshot().Single().Job.State);
                Assert.False(manager.Change(job.Id, DownloadAction.Repair));
                Assert.False(manager.Change(job.Id, DownloadAction.DiscardRepair));
                await AvaloniaTestDispatcher.InvokeAsync(_ =>
                {
                    view = new DownloadManagerViewModel(manager, id => id, null, () => null,
                        _ => false, (_, _) => { }, _ => Task.FromResult(true));
                    Assert.False(view.Repair.CanExecute(null));
                    Assert.False(view.Remove.CanExecute(null));
                    Assert.NotNull(view.InterruptionCompletionHint);
                    var repair = view.Repair;
                    repair.CanExecuteChanged += (_, _) =>
                    {
                        if (repair.CanExecute(null))
                            repairAvailable.TrySetResult();
                    };
                });
            }
            Assert.Equal(1, attempts);
            releaseWorker.TrySetResult();
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (stopping != null)
                await stopping.WaitAsync(TimeSpan.FromSeconds(5));
            var restored = await ObserveJobAsync(manager, job.Id, row => row.State == expected);
            Assert.True(manager.GetQueueStatus().NeedsRepair);
            Assert.Equal(DownloadReason.InstallInterrupted, restored.Reason);
            Assert.True(restored.PayloadReady);
            Assert.Equal(revision, restored.PayloadRevision);
            if (interruption == "shutdown")
                return;

            if (interruption == "global-pause")
            {
                manager.ToggleQueuePause();
                Assert.False(manager.IsQueuePaused);
            }
            Assert.Equal(1, attempts);
            if (view != null)
            {
                await repairAvailable.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await AvaloniaTestDispatcher.InvokeAsync(_ =>
                {
                    Assert.Null(view.InterruptionCompletionHint);
                    Assert.True(view.Remove.CanExecute(null));
                    view.Repair.Execute(null);
                });
            }
            else
                Assert.True(manager.Change(job.Id, interruption == "pause" ? DownloadAction.Resume : DownloadAction.Repair));
            await ObserveJobAsync(manager, job.Id, row => row.State == DownloadState.Completed);
            Assert.False(manager.GetQueueStatus().NeedsRepair);
            Assert.Equal(2, attempts);
        }
        finally
        {
            releaseWorker.TrySetResult();
            if (view != null)
                await AvaloniaTestDispatcher.InvokeAsync(_ => view.Dispose());
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitingWindowNoticesForwardClockJumpOrZoneChangeWithoutExternalWake(bool changeZone)
    {
        using var root = new TemporaryDirectory();
        var clock = new JumpClock(17);
        var manager = new DownloadManagerService(root.GetPath("queue.json"), new RecordingErrorService(), clock);
        var launched = Signal();
        manager.Start(WindowSettings, (_, _) =>
        {
            launched.TrySetResult();
            return Task.FromResult(new DownloadOutcome(DownloadState.Completed));
        });
        try
        {
            Assert.True(manager.Enqueue("game", DownloadStore.Gog, DownloadKind.Update));
            var waiting = Assert.Single(manager.Snapshot()).Job.Id;
            await ObserveJobAsync(manager, waiting, row => row.State == DownloadState.WaitingForWindow);
            var timer = await clock.TakeWindowTimerAfterQueueWakeAsync();
            Assert.Equal(DownloadManagerService.WindowRecheckInterval, timer.Delay);
            if (changeZone)
                clock.Zone = TimeZoneInfo.CreateCustomTimeZone("Fixture+2", TimeSpan.FromHours(2), "Fixture+2", "Fixture+2");
            else
                clock.SetHour(19);
            Assert.False(launched.Task.IsCompleted);
            Assert.True(timer.TryFire());
            await launched.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ObserveJobAsync(manager, waiting, row => row.State == DownloadState.Completed);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackwardClockJumpInterruptsOnlyNoncriticalWork(bool installing)
    {
        using var root = new TemporaryDirectory();
        var clock = new JumpClock(19);
        var manager = new DownloadManagerService(root.GetPath("queue.json"), new RecordingErrorService(), clock);
        var job = Job("game", DownloadState.Queued) with
        {
            Store = installing ? DownloadStore.Epic : DownloadStore.Gog,
            Automatic = false,
            InstallRequested = installing
        };
        Seed(root.GetPath("queue.json"), job);
        var running = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = Signal();
        manager.Start(WindowSettings, async (work, ct) =>
        {
            if (installing)
                Assert.True(work.BeginInstallation());
            running.TrySetResult(ct);
            await finish.Task.WaitAsync(ct);
            return new DownloadOutcome(DownloadState.Completed);
        });
        try
        {
            var token = await running.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.SetHour(17);
            if (installing)
            {
                manager.UpdateSettings(WindowSettings);
                Assert.False(token.IsCancellationRequested);
                Assert.Equal(DownloadState.Installing, Assert.Single(manager.Snapshot()).Job.State);
                finish.TrySetResult();
                await ObserveJobAsync(manager, job.Id, row => row.State == DownloadState.Completed);
            }
            else
            {
                Assert.True((await clock.TakeTimerAsync()).TryFire());
                await ObserveJobAsync(manager, job.Id, row => row.State == DownloadState.WaitingForWindow);
            }
        }
        finally
        {
            finish.TrySetResult();
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

    [Fact]
    public async Task ManualPauseSurvivesAClockJumpAndManualStartOverridesTheWindow()
    {
        using var root = new TemporaryDirectory();
        var clock = new JumpClock(17);
        var path = root.GetPath("queue.json");
        var paused = Job("manually-paused", DownloadState.Paused) with { Automatic = false };
        Seed(path, paused);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), clock);
        var executions = new System.Collections.Concurrent.ConcurrentQueue<string>();
        manager.Start(WindowSettings, (work, _) =>
        {
            executions.Enqueue(work.Job.ItemId);
            return Task.FromResult(new DownloadOutcome(DownloadState.Completed));
        });
        try
        {
            Assert.True(manager.Enqueue("waiting", DownloadStore.Gog, DownloadKind.Update));
            var waiting = manager.Snapshot().Single(row => row.Job.ItemId == "waiting").Job.Id;
            await ObserveJobAsync(manager, waiting, row => row.State == DownloadState.WaitingForWindow);
            var timer = await clock.TakeWindowTimerAfterQueueWakeAsync();
            clock.SetHour(19);
            Assert.True(timer.TryFire());
            await ObserveJobAsync(manager, waiting, row => row.State == DownloadState.Completed);
            Assert.Equal(DownloadState.Paused, manager.Snapshot().Single(row => row.Job.Id == paused.Id).Job.State);
            clock.SetHour(17);
            Assert.True(manager.Change(paused.Id, DownloadAction.Start));
            await ObserveJobAsync(manager, paused.Id, row => row.State == DownloadState.Completed);
            Assert.Equal(["waiting", "manually-paused"], executions);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

    [Fact]
    public async Task LegacyFailedRepairIsRecoveredAndOnlyAConfirmedRepairClearsIt()
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("queue.json");
        var revision = new string('A', 64);
        var job = Job("repair", DownloadState.Failed) with
        {
            Store = DownloadStore.Epic, RepairRequested = true, InstallRequested = true,
            StoreGameId = "epic-id", Platform = "windows", Revision = revision, Reason = DownloadReason.SignIn
        };
        Seed(path, job);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(new(), (_, _) => throw new InvalidOperationException("Repairs are explicit."));
        try
        {
            var installed = new InstalledGameVersion("repair", DownloadStore.Epic, "epic-id", revision, "windows");
            manager.CompleteInstalledUpdate(installed, true);
            Assert.True(manager.GetQueueStatus().NeedsRepair);
            Assert.Equal(DownloadState.RepairRequired, Assert.Single(manager.Snapshot()).Job.State);
            Assert.Equal(DownloadReason.SignIn, Assert.Single(manager.Snapshot()).Job.Reason);

            manager.CompleteInstalledUpdate(installed with { ConfirmsRepair = true }, true);
            Assert.Equal(DownloadState.Completed, Assert.Single(manager.Snapshot()).Job.State);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

    [Fact]
    public void Clock_HandlesSkippedAndRepeatedLocalHours()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var spring = new DateTimeOffset(2026, 3, 29, 0, 45, 0, TimeSpan.Zero);
        var autumn = new DateTimeOffset(2026, 10, 25, 0, 45, 0, TimeSpan.Zero);
        var settings = WindowSettings with { WindowStart = new TimeOnly(2, 30), WindowEnd = new TimeOnly(4, 0) };
        Assert.Equal(TimeSpan.FromMinutes(15), DownloadSchedule.UntilTransition(settings, spring, zone));
        Assert.Equal(TimeSpan.FromMinutes(15), DownloadSchedule.UntilTransition(settings, autumn, zone));
        Assert.True(DownloadSchedule.IsAllowed(settings, TimeZoneInfo.ConvertTime(autumn, zone)));
        Assert.False(DownloadSchedule.IsAllowed(settings, TimeZoneInfo.ConvertTime(autumn.AddMinutes(15), zone)));
    }

    private static DownloadSettings WindowSettings => new()
    {
        LimitToTimeWindow = true, WindowStart = new TimeOnly(18, 0), WindowEnd = new TimeOnly(20, 0)
    };

    private static void Seed(string path, DownloadJob job)
    {
        using var store = new DownloadQueueStore(path);
        store.Load();
        store.Save([job]);
    }

    private static async Task<DownloadJob> ObserveJobAsync(DownloadManagerService manager, Guid id, Func<DownloadJob, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var job = manager.Snapshot().Single(row => row.Job.Id == id).Job;
            if (predicate(job))
                return job;
            await Task.Delay(15, timeout.Token);
        }
    }

    private sealed class JumpClock(int hour) : TimeProvider
    {
        private long _ticks = AtHour(hour).Ticks;
        private readonly Channel<ManualTimer> _timers = Channel.CreateUnbounded<ManualTimer>();
        internal TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Utc;
        public override TimeZoneInfo LocalTimeZone => Zone;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        internal void SetHour(int value) => Interlocked.Exchange(ref _ticks, AtHour(value).Ticks);
        private static DateTimeOffset AtHour(int value) => new(2026, 12, 3, value, 0, 0, TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime);
            _timers.Writer.TryWrite(timer);
            return timer;
        }

        internal async Task<ManualTimer> TakeTimerAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await TakeTimerAsync(timeout.Token);
        }

        internal async Task<ManualTimer> TakeWindowTimerAfterQueueWakeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            // Publishing WaitingForWindow signals the queue. Its first timer is
            // discarded by that wake even if it is still live when we read it.
            var queueWakeTimer = await _timers.Reader.ReadAsync(timeout.Token);
            await queueWakeTimer.Disposal.WaitAsync(timeout.Token);
            return await TakeTimerAsync(timeout.Token);
        }

        private async Task<ManualTimer> TakeTimerAsync(CancellationToken ct)
        {
            while (await _timers.Reader.ReadAsync(ct) is { } timer)
                if (!timer.Disposed)
                    return timer;
            throw new UnreachableException();
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan delay) : ITimer
    {
        private const int Pending = 0;
        private const int Fired = 1;
        private const int DisposedState = 2;
        private int _state;
        private readonly TaskCompletionSource _disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TimeSpan Delay { get; } = delay;
        internal bool Disposed => Volatile.Read(ref _state) == DisposedState;
        internal Task Disposal => _disposal.Task;
        internal bool TryFire()
        {
            if (Interlocked.CompareExchange(ref _state, Fired, Pending) != Pending)
                return false;
            callback(state);
            return true;
        }
        public void Dispose()
        {
            Interlocked.Exchange(ref _state, DisposedState);
            _disposal.TrySetResult();
        }
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
    }
}
