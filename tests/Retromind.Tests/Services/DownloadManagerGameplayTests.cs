using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed partial class DownloadManagerTests
{
    [Theory]
    [InlineData(GameplayDownloadMode.Continue, false, false)]
    [InlineData(GameplayDownloadMode.Continue, true, false)]
    [InlineData(GameplayDownloadMode.PauseForAll, false, true)]
    [InlineData(GameplayDownloadMode.PauseForAll, true, true)]
    [InlineData(GameplayDownloadMode.PauseForSelected, false, false)]
    [InlineData(GameplayDownloadMode.PauseForSelected, true, true)]
    public async Task GameplayMode_GatesNewTransfers(GameplayDownloadMode mode, bool selected, bool pauses)
    {
        using var temp = new TemporaryDirectory();
        var manager = new DownloadManagerService(temp.GetPath("downloads.json"), new RecordingErrorService(), TimeProvider.System);
        using var session = manager.BeginGameplaySession(selected);
        var started = Signal();
        manager.Start(new() { GameplayDownloads = mode }, (_, _) =>
        {
            started.TrySetResult();
            return Task.FromResult(new DownloadOutcome(DownloadState.Completed));
        });
        try
        {
            Assert.True(manager.Enqueue("installer", DownloadStore.Gog, DownloadKind.Update));
            Assert.Equal(pauses, manager.IsPausedForGameplay);
            if (pauses)
            {
                var job = Assert.Single(manager.Snapshot()).Job;
                Assert.Equal(DownloadState.Queued, job.State);
                Assert.False(manager.Change(job.Id, DownloadAction.Start));
                session.Dispose();
            }
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

    [Fact]
    public async Task GameplayMode_ChangesApplyToExistingAndOverlappingSessions()
    {
        using var temp = new TemporaryDirectory();
        var manager = new DownloadManagerService(temp.GetPath("downloads.json"), new RecordingErrorService(), TimeProvider.System);
        var settings = new DownloadSettings();
        using var first = manager.BeginGameplaySession(selected: true);
        using var second = manager.BeginGameplaySession(selected: true);
        using var unselected = manager.BeginGameplaySession(selected: false);
        Assert.False(manager.IsPausedForGameplay);
        manager.UpdateSettings(settings with { GameplayDownloads = GameplayDownloadMode.PauseForSelected });
        Assert.True(manager.IsPausedForGameplay);
        first.Dispose();
        first.Dispose();
        Assert.True(manager.IsPausedForGameplay);
        manager.UpdateSettings(settings);
        Assert.False(manager.IsPausedForGameplay);
        manager.UpdateSettings(settings with { GameplayDownloads = GameplayDownloadMode.PauseForSelected });
        Assert.True(manager.IsPausedForGameplay);
        second.Dispose();
        Assert.False(manager.IsPausedForGameplay);
        manager.UpdateSettings(settings with { GameplayDownloads = GameplayDownloadMode.PauseForAll });
        Assert.True(manager.IsPausedForGameplay);
        unselected.Dispose();
        Assert.False(manager.IsPausedForGameplay);
        await manager.StopAsync();
        manager.Release();
    }

    [Fact]
    public async Task GameplayPause_PreservesManualPausesAndIsNotRestored()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.GetPath("downloads.json");
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        var settings = new DownloadSettings { GameplayDownloads = GameplayDownloadMode.PauseForAll };
        var previouslyPaused = Job("paused-before-launch", DownloadState.Paused);
        var pauseDuringPlay = Job("paused-during-play", DownloadState.Queued);
        var prepared = PreparedGogJob("prepared");
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([previouslyPaused, pauseDuringPlay, prepared], isPaused: true);
        }

        using var continuingGame = manager.BeginGameplaySession(selected: false);
        manager.Start(settings, (_, _) => throw new InvalidOperationException("The playing session blocks the queue."));
        try
        {
            Assert.True(manager.IsQueuePaused);
            Assert.True(manager.IsPausedForGameplay);
            Assert.False(manager.RequestInstallation(prepared.Id));
            Assert.True(manager.Change(pauseDuringPlay.Id, DownloadAction.Pause));
            manager.ToggleQueuePause();
            Assert.False(manager.IsQueuePaused);
            Assert.True(manager.Enqueue("queued", DownloadStore.Gog, DownloadKind.Update));
            manager.ToggleQueuePause();
            Assert.True(manager.IsQueuePaused);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }

        var restarted = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        var resumed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        restarted.Start(settings, (work, _) =>
        {
            resumed.TrySetResult(work.Job.ItemId);
            return Task.FromResult(new DownloadOutcome(DownloadState.Completed));
        });
        try
        {
            Assert.True(restarted.IsQueuePaused);
            Assert.False(restarted.IsPausedForGameplay);
            Assert.Equal(2, restarted.Snapshot().Count(row => row.Job.State == DownloadState.Paused));
            Assert.Equal(DownloadState.InstallationPending, restarted.Snapshot().Single(row => row.Job.Id == prepared.Id).Job.State);
            restarted.ToggleQueuePause();
            Assert.Equal("queued", await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await restarted.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            restarted.Release();
        }
    }

    [Fact]
    public async Task GameplayPause_LeavingAnAllowedWindowWaitsForTheNextWindow()
    {
        using var temp = new TemporaryDirectory();
        var manager = new DownloadManagerService(temp.GetPath("downloads.json"), new RecordingErrorService(), TimeProvider.System);
        using var session = manager.BeginGameplaySession(selected: false);
        var now = TimeOnly.FromDateTime(DateTime.Now);
        var blocked = Signal();
        manager.Changed += () =>
        {
            if (manager.Snapshot().Any(row => row.Job.State == DownloadState.WaitingForWindow))
                blocked.TrySetResult();
        };
        manager.Start(new()
        {
            GameplayDownloads = GameplayDownloadMode.PauseForAll,
            LimitToTimeWindow = true,
            WindowStart = now.AddHours(1),
            WindowEnd = now.AddHours(2)
        }, (_, _) => throw new InvalidOperationException("The window is closed."));
        try
        {
            Assert.True(manager.Enqueue("later", DownloadStore.Gog, DownloadKind.Update));
            session.Dispose();
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(manager.IsPausedForGameplay);
            Assert.Equal(DownloadState.WaitingForWindow, Assert.Single(manager.Snapshot()).Job.State);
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
    public async Task GameplayPause_OnlyAnInstallationThatEnteredTheCriticalPhaseCanContinue(bool installationStartedFirst)
    {
        using var temp = new TemporaryDirectory();
        var manager = new DownloadManagerService(temp.GetPath("downloads.json"), new RecordingErrorService(), TimeProvider.System);
        var ready = Signal();
        var allowAttempt = Signal();
        var attempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishInstallation = Signal();
        var resumed = Signal();
        var next = Signal();
        var settled = Signal();
        var attempts = 0;
        manager.Changed += () =>
        {
            var state = manager.Snapshot().FirstOrDefault(row => row.Job.ItemId == "epic").Job?.State;
            if (attempt.Task.IsCompleted && state == (installationStartedFirst ? DownloadState.Completed : DownloadState.Queued))
                settled.TrySetResult();
        };
        manager.Start(new()
        {
            GameplayDownloads = GameplayDownloadMode.PauseForAll,
            AutomaticUpdates = AutomaticUpdateMode.DownloadAndInstall
        }, async (work, ct) =>
        {
            if (work.Job.ItemId == "next")
            {
                next.TrySetResult();
                return new(DownloadState.Completed);
            }
            if (Interlocked.Increment(ref attempts) > 1)
            {
                Assert.True(work.BeginInstallation());
                resumed.TrySetResult();
                return new(DownloadState.Completed);
            }
            ready.TrySetResult();
            await allowAttempt.Task;
            var allowed = work.BeginInstallation();
            attempt.TrySetResult(allowed);
            if (!allowed)
                return new(DownloadState.InstallationPending, DownloadReason.EpicCombinedUpdate);
            await finishInstallation.Task.WaitAsync(ct);
            Assert.False(ct.IsCancellationRequested);
            return new(DownloadState.Completed);
        });
        IDisposable? session = null;
        try
        {
            Assert.True(manager.Enqueue("epic", DownloadStore.Epic, DownloadKind.Update, new string('A', 64), automatic: true));
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (installationStartedFirst)
            {
                allowAttempt.SetResult();
                Assert.True(await attempt.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            }

            session = manager.BeginGameplaySession(selected: false);
            Assert.Equal(installationStartedFirst, manager.IsInstalling);
            Assert.True(manager.Enqueue("next", DownloadStore.Gog, DownloadKind.Update));
            allowAttempt.TrySetResult();
            Assert.Equal(installationStartedFirst, await attempt.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            finishInstallation.TrySetResult();
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(next.Task.IsCompleted);
            Assert.False(resumed.Task.IsCompleted);
            if (!installationStartedFirst)
                Assert.Equal(DownloadState.Queued, manager.Snapshot().Single(row => row.Job.ItemId == "epic").Job.State);
            session.Dispose();
            if (!installationStartedFirst)
                await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await next.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            allowAttempt.TrySetResult();
            finishInstallation.TrySetResult();
            session?.Dispose();
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }
}
