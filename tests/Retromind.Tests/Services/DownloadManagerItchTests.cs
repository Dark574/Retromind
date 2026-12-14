using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed partial class DownloadManagerTests
{
    [Fact]
    public async Task ItchFirstInstallSharesPauseAndProtectsTheCriticalPhase()
    {
        using var temp = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var manager = new DownloadManagerService(temp.GetPath("downloads.json"), new RecordingErrorService(), TimeProvider.System);
        var firstStart = Signal();
        var transferStopped = Signal();
        var installation = Signal();
        var complete = Signal();
        var calls = 0;
        manager.Start(new() { GameplayDownloads = GameplayDownloadMode.PauseForAll }, async (execution, ct) =>
        {
            Assert.True(execution.MayInstall);
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstStart.SetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { transferStopped.TrySetResult(); }
            }

            Assert.True(execution.BeginInstallation());
            installation.SetResult();
            await complete.Task.WaitAsync(timeout.Token);
            Assert.False(ct.IsCancellationRequested);
            return new DownloadOutcome(DownloadState.Completed);
        });

        try
        {
            var plan = new ItchDownloadPlan(42, Guid.NewGuid(), 201, null, Guid.NewGuid(), 1, 0, 0, null);
            Assert.True(manager.Enqueue("item", DownloadStore.Itch, DownloadKind.Installation,
                platform: "linux", storeGameId: "101", itch: plan));
            await firstStart.Task.WaitAsync(timeout.Token);
            var job = Assert.Single(manager.Snapshot()).Job;
            Assert.True(manager.Change(job.Id, DownloadAction.Pause));
            await transferStopped.Task.WaitAsync(timeout.Token);
            while (Assert.Single(manager.Snapshot()).Job.State != DownloadState.Paused || manager.GetFinishingInterruption(job.Id) != null)
                await Task.Delay(10, timeout.Token);

            using (manager.BeginGameplaySession(selected: false))
            {
                Assert.True(manager.Change(job.Id, DownloadAction.Resume));
                Assert.Equal(DownloadState.Queued, Assert.Single(manager.Snapshot()).Job.State);
                Assert.Equal(1, calls);
            }
            await installation.Task.WaitAsync(timeout.Token);
            Assert.False(manager.Change(job.Id, DownloadAction.Cancel));
            manager.ToggleQueuePause();
            Assert.Equal(DownloadState.Installing, Assert.Single(manager.Snapshot()).Job.State);
            complete.SetResult();
            while (Assert.Single(manager.Snapshot()).Job.State != DownloadState.Completed)
                await Task.Delay(10, timeout.Token);
        }
        finally
        {
            complete.TrySetResult();
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }
}
