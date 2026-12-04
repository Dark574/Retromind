using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services;

public sealed partial class DownloadManagerTests
{
    [Theory]
    [InlineData("pause", false, (int)DownloadState.Paused)]
    [InlineData("pause", true, (int)DownloadState.Paused)]
    [InlineData("cancel", false, (int)DownloadState.Cancelled)]
    [InlineData("window", false, (int)DownloadState.WaitingForWindow)]
    [InlineData("shutdown", false, (int)DownloadState.Queued)]
    public async Task ProviderPayloadIsMergedAtomicallyWhenTheJobIsInterrupted(
        string interruption, bool verifiedReplacement, int expectedState)
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("queue.json");
        var oldRevision = new string('A', 64);
        var newRevision = new string('B', 64);
        var job = Job("payload", DownloadState.Queued) with
        {
            Automatic = false, Revision = oldRevision, PayloadRevision = oldRevision, PayloadReady = true
        };
        Seed(path, job);
        var clock = new JumpClock(19);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), clock);
        var providerResult = Signal();
        var finish = Signal();
        var cancellationRequested = Signal();
        manager.Start(WindowSettings, async (_, token) =>
        {
            using var registration = token.Register(() => cancellationRequested.TrySetResult());
            var outcome = verifiedReplacement
                ? new DownloadOutcome(DownloadState.InstallationPending, DownloadReason.ManualGogInstallation,
                    PayloadReady: true, PayloadRevision: newRevision, ResolvedRevision: newRevision)
                : new DownloadOutcome(DownloadState.Failed, DownloadReason.ArchiveVolumeMissing,
                    RedownloadRequired: true, ResolvedRevision: newRevision);
            providerResult.TrySetResult();
            await finish.Task;
            return outcome;
        });

        try
        {
            await providerResult.Task.WaitAsync(TimeSpan.FromSeconds(5));
            switch (interruption)
            {
                case "pause":
                    Assert.True(manager.Change(job.Id, DownloadAction.Pause));
                    break;
                case "cancel":
                    Assert.True(manager.Change(job.Id, DownloadAction.Cancel));
                    break;
                case "window":
                    clock.SetHour(17);
                    manager.UpdateSettings(WindowSettings);
                    break;
                case "shutdown":
                    _ = manager.StopAsync();
                    break;
            }
            await cancellationRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            finish.TrySetResult();
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }

        using var restored = new DownloadQueueStore(path);
        var stored = Assert.Single(restored.Load().Jobs);
        Assert.Equal((DownloadState)expectedState, stored.State);
        Assert.Equal(newRevision, stored.Revision);
        Assert.Equal(verifiedReplacement, stored.PayloadReady);
        Assert.Equal(verifiedReplacement ? newRevision : null, stored.PayloadRevision);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ExplicitRepairReconcilesTheInstallationSeparatelyFromItsPendingUpdate(bool matchingRevision, bool saved)
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("queue.json");
        var revision = new string('A', 64);
        var job = Job("repair", DownloadState.RepairRequired) with
        {
            Store = DownloadStore.Epic, StoreGameId = "fixture", Platform = "windows",
            Revision = revision, Reason = DownloadReason.InstallInterrupted
        };
        Seed(path, job);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(new(), (_, _) => throw new InvalidOperationException("The update must stay pending."));
        try
        {
            var installed = new InstalledGameVersion(job.ItemId, job.Store, job.StoreGameId!, "unused", "windows");
            installed = installed with { Revision = matchingRevision ? revision : new string('B', 64) };
            manager.CompleteInstalledUpdate(installed, saved);
            Assert.True(manager.GetQueueStatus().NeedsRepair);
            manager.CompleteInstalledUpdate(installed with { ConfirmsRepair = true, StoreGameId = "different" }, saved);
            manager.CompleteInstalledUpdate(installed with { ConfirmsRepair = true, Platform = "linux" }, saved);
            Assert.True(manager.GetQueueStatus().NeedsRepair);
            manager.CompleteInstalledUpdate(installed with { ConfirmsRepair = true }, saved);

            var result = Assert.Single(manager.Snapshot()).Job;
            Assert.False(manager.GetQueueStatus().NeedsRepair);
            Assert.Equal(matchingRevision ? DownloadState.Completed : DownloadState.Paused, result.State);
            Assert.Equal(revision, result.Revision);
            Assert.Equal(!saved ? DownloadReason.SavePending : matchingRevision
                ? DownloadReason.None : DownloadReason.UpdatePendingAfterRepair, result.Reason);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RepairPauseCommandsFollowWorkerReleaseAndRespectQueuePause(bool globalPause, bool cancel)
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("queue.json");
        var job = Job("repair", DownloadState.RepairRequired);
        Seed(path, job);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        var started = Signal();
        var draining = Signal();
        var allowExit = Signal();
        var finished = Signal();
        var attempts = 0;
        var expected = cancel ? DownloadState.RepairRequired : DownloadState.Paused;
        manager.Changed += () =>
        {
            if (allowExit.Task.IsCompleted && manager.GetFinishingInterruption(job.Id) == null &&
                manager.Snapshot().Single().Job.State == expected)
                finished.TrySetResult();
        };
        manager.Start(new(), async (work, ct) =>
        {
            if (Interlocked.Increment(ref attempts) > 1)
            {
                Assert.True(work.BeginInstallation());
                return new DownloadOutcome(DownloadState.Completed);
            }
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally
            {
                draining.TrySetResult();
                await allowExit.Task;
            }
            return new DownloadOutcome(DownloadState.Completed);
        });

        AvaloniaTestDispatcher.EnsureStarted();
        DownloadManagerViewModel? view = null;
        try
        {
            Assert.True(manager.Change(job.Id, DownloadAction.Repair));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(manager.Change(job.Id, DownloadAction.Pause));
            await draining.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (globalPause)
                manager.ToggleQueuePause();

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                view = new DownloadManagerViewModel(manager, _ => null, null, () => null,
                    _ => false, (_, _) => { }, _ => Task.FromResult(false));
                view.Selected = Assert.Single(view.Entries);
                Assert.False(view.Resume.CanExecute(null));
                Assert.False(view.Start.CanExecute(null));
                Assert.NotNull(view.InterruptionCompletionHint);
                Assert.True(view.Cancel.CanExecute(null));
            });

            if (cancel)
                Assert.True(manager.Change(job.Id, DownloadAction.Cancel));
            allowExit.TrySetResult();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expected, manager.Snapshot().Single().Job.State);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                Assert.Null(view!.InterruptionCompletionHint);
                Assert.Equal(!cancel, view.Resume.CanExecute(null));
                if (!cancel)
                    view.Resume.Execute(null);
            });
            if (cancel)
            {
                Assert.Equal(1, attempts);
                Assert.True(manager.GetQueueStatus().NeedsRepair);
            }
            else
            {
                Assert.False(manager.Change(job.Id, DownloadAction.Resume));
                if (globalPause)
                {
                    Assert.Equal(1, attempts);
                    manager.ToggleQueuePause();
                }
                await ObserveJobAsync(manager, job.Id, row => row.State == DownloadState.Completed);
                Assert.Equal(2, attempts);
            }
        }
        finally
        {
            allowExit.TrySetResult();
            if (view != null)
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(view.Dispose);
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }
    [Fact]
    public async Task Restart_PausedRepairRemainsExplicitAndCanBeResumed()
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("queue.json");
        var job = Job("repair", DownloadState.Paused) with
        {
            Automatic = false, RepairRequested = true, InstallRequested = true, Reason = DownloadReason.InstallInterrupted
        };
        Seed(path, job);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        var executed = Signal();
        manager.Start(new(), (work, _) =>
        {
            Assert.True(work.Job.RepairRequested);
            Assert.True(work.BeginInstallation());
            executed.TrySetResult();
            return Task.FromResult(new DownloadOutcome(DownloadState.Completed));
        });
        try
        {
            Assert.True(manager.GetQueueStatus().NeedsRepair);
            Assert.Equal(DownloadState.Paused, Assert.Single(manager.Snapshot()).Job.State);
            Assert.False(executed.Task.IsCompleted);
            Assert.True(manager.Change(job.Id, DownloadAction.Resume));
            await executed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ObserveJobAsync(manager, job.Id, row => row.State == DownloadState.Completed);
            Assert.False(manager.GetQueueStatus().NeedsRepair);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

}
