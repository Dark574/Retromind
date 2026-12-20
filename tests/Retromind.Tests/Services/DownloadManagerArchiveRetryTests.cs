using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services;

public sealed partial class DownloadManagerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GameAndArchiveUpdateCaptureConsentIndependentlyAtEnqueue(bool enabledAtEnqueue)
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("downloads.json");
        var initial = ArchiveSettings("Offline");
        var archiveId = initial.GogArchiveIdentity!.Split(':')[1];
        var current = initial.AllowFutureCleanup(archiveId, null, "fixture-volume");
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([], isPaused: true);
        }
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(enabledAtEnqueue ? current : initial, (_, _) => throw new InvalidOperationException("The queue is paused."));
        var revision = new string('A', 64);
        var plan = new GogArchiveDownload(GogArchiveTarget.Capture(current), new string('B', 64), new("11", "Game", null),
            null, "Game", GogInstallPlatform.Linux, "en", "installer", revision, [new string('C', 64)],
            GogArchiveDownloadReason.UpdateVariant, current.GogCleanupConsent);
        Guid gameJobId;
        try
        {
            Assert.True(manager.Enqueue("game", DownloadStore.Gog, DownloadKind.Update, revision, storeGameId: "11"));
            gameJobId = Assert.Single(manager.Snapshot()).Job.Id;
            manager.UpdateSettings(current);
            Assert.Equal(1, manager.EnqueueArchives([plan]));
        }
        finally { await manager.StopAsync(); manager.Release(); }

        using var saved = new DownloadQueueStore(path);
        var jobs = saved.Load().Jobs;
        var game = Assert.Single(jobs, job => job.Id == gameJobId);
        var archive = Assert.Single(jobs, job => job.ArchiveDownload != null).ArchiveDownload!;
        Assert.Equal(enabledAtEnqueue ? current.GogCleanupConsent : null, game.ArchiveInstallConsent);
        Assert.Equal(current.GogCleanupConsent, archive.CleanupConsent);
        Assert.Null(archive.CleanupInstallation);
    }

    [Fact]
    public async Task AQueueInstallationRetainsItsRealLibrarySaveCheckpointWithoutCleanupProof()
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("downloads.json");
        var initial = ArchiveSettings("Offline");
        var settings = initial.AllowFutureCleanup(initial.GogArchiveIdentity!.Split(':')[1], null, "fixture-volume");
        var revision = new string('A', 64);
        var game = FailedArchiveJob(settings, offlineInstaller: false) with
        {
            State = DownloadState.InstallationPending, Reason = DownloadReason.ManualGogInstallation,
            ArchiveInstallConsent = settings.GogCleanupConsent
        };
        var installation = new InstalledGameVersion(game.ItemId, game.Store, "11", revision, "linux",
            Receipt: new(Guid.NewGuid().ToString("N"), revision, new string('B', 64)));
        var manager = StartPausedArchiveQueue(path, settings, game);
        try
        {
            manager.CompleteInstalledUpdate(installation, librarySaved: false);
            var pending = Assert.Single(manager.Snapshot()).Job;
            Assert.Equal(DownloadReason.SavePending, pending.Reason);
            Assert.False(pending.HasArchiveInstallCompletion);
            manager.SetPublishedInstallations([installation with { Receipt = null }]);
            Assert.False(Assert.Single(manager.Snapshot()).Job.HasArchiveInstallCompletion);
            manager.SetPublishedInstallations([installation]);
            Assert.False(Assert.Single(manager.Snapshot()).Job.HasArchiveInstallCompletion);
            Assert.False(Assert.Single(manager.Snapshot()).Job.HasUnconfirmedGogInstallation);
        }
        finally { await manager.StopAsync(); manager.Release(); }
        using var saved = new DownloadQueueStore(path);
        Assert.False(Assert.Single(saved.Load().Jobs).HasArchiveInstallCompletion);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ArchiveRetryConfirmsRegularGogJobsAndPersistsTheNewTarget(bool offlineInstaller, bool accept)
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("downloads.json");
        var previous = ArchiveSettings("Offline");
        previous = previous.AllowFutureCleanup(previous.GogArchiveIdentity!.Split(':')[1], null, "fixture-volume");
        var current = ArchiveSettings("Offline");
        var failed = FailedArchiveJob(previous, offlineInstaller) with { ArchiveInstallConsent = previous.GogCleanupConsent };
        var manager = StartPausedArchiveQueue(path, current, failed);
        var prompts = new List<string>();
        try
        {
            Assert.False(manager.Change(failed.Id, DownloadAction.Retry));
            await RetryInDownloadManager(manager, message =>
            {
                prompts.Add(message);
                return Task.FromResult(accept);
            });
            Assert.Contains("Offline", Assert.Single(prompts));
            Assert.Contains(failed.ItemId, prompts[0]);
            var expected = accept ? failed.WithoutHistoricalAuthorization() with
            {
                ArchiveTarget = GogArchiveTarget.Capture(current), State = DownloadState.Queued, Reason = DownloadReason.None,
                ArchiveInstallConsent = null
            } : failed.WithoutHistoricalAuthorization();
            Assert.Equal(expected, Assert.Single(manager.Snapshot()).Job);
        }
        finally { await manager.StopAsync(); manager.Release(); }
        using var store = new DownloadQueueStore(path);
        var loaded = Assert.Single(store.Load().Jobs);
        Assert.Equal(accept ? GogArchiveTarget.Capture(current) : failed.ArchiveTarget, loaded.ArchiveTarget);
        Assert.Null(loaded.ArchiveInstallConsent);
        Assert.Equal(accept ? DownloadState.Queued : DownloadState.Failed, loaded.State);
        Assert.Equal(failed.PayloadRevision, loaded.PayloadRevision);
        Assert.Equal(failed.InstallRequested, loaded.InstallRequested);
    }

    [Fact]
    public async Task ArchiveRetryRejectsApprovalIfTheTargetChangesWhileTheDialogIsOpen()
    {
        using var root = new TemporaryDirectory();
        var previous = ArchiveSettings("Previous");
        var current = ArchiveSettings("Reviewed");
        var later = ArchiveSettings("Not reviewed");
        var failed = FailedArchiveJob(previous, offlineInstaller: false);
        var manager = StartPausedArchiveQueue(root.GetPath("downloads.json"), current, failed);
        try
        {
            await RetryInDownloadManager(manager, message =>
            {
                Assert.Contains("Reviewed", message, StringComparison.Ordinal);
                manager.UpdateSettings(later);
                return Task.FromResult(true);
            });
            Assert.Equal(failed.WithoutHistoricalAuthorization(), Assert.Single(manager.Snapshot()).Job);
            Assert.Equal(GogArchiveTarget.Capture(later), manager.CurrentGogArchiveTarget);
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Fact]
    public async Task ArchiveRetryKeepsAnExplicitOrderAndItsConsentBoundToTheOriginalArchive()
    {
        using var root = new TemporaryDirectory();
        var previous = ArchiveSettings("Previous");
        var current = ArchiveSettings("Current");
        var target = GogArchiveTarget.Capture(previous);
        var revision = new string('A', 64);
        var plan = new GogArchiveDownload(target, new string('B', 64), new("11", "Game", null), null,
            "Game", GogInstallPlatform.Linux, "en", "installer", revision, [new string('C', 64)],
            GogArchiveDownloadReason.UpdateVariant, Guid.NewGuid());
        var failed = FailedArchiveJob(previous, offlineInstaller: true) with
        {
            ItemId = "archive-11", Revision = revision, ArchiveDownload = plan
        };
        current = current with { GogCleanupConsent = Guid.NewGuid() };
        var manager = StartPausedArchiveQueue(root.GetPath("downloads.json"), current, failed);
        var confirmWasCalled = false;
        try
        {
            var original = Assert.Single(manager.Snapshot()).Job;
            Assert.False(manager.Change(failed.Id, DownloadAction.Retry));
            Assert.False(manager.Change(failed.Id, DownloadAction.Retry, (original, GogArchiveTarget.Capture(current))));
            await RetryInDownloadManager(manager, _ => { confirmWasCalled = true; return Task.FromResult(true); }, enabled: false);
            Assert.Equal(original, Assert.Single(manager.Snapshot()).Job);

            manager.UpdateSettings(previous);
            await RetryInDownloadManager(manager, _ => { confirmWasCalled = true; return Task.FromResult(true); });
            Assert.False(confirmWasCalled);
            var requeued = Assert.Single(manager.Snapshot()).Job;
            Assert.Equal(DownloadState.Queued, requeued.State);
            Assert.Equal(target, requeued.ArchiveTarget);
            Assert.Equal(plan.CleanupConsent, requeued.ArchiveDownload?.CleanupConsent);
            Assert.Equal(plan.Generations.ToArray(), requeued.ArchiveDownload?.Generations.ToArray());
            Assert.Null(requeued.PublishedArchiveGeneration);
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    private static DownloadSettings ArchiveSettings(string directory) => new()
    {
        GogArchiveDirectory = directory, GogArchiveIdentity = $"v1:{Guid.NewGuid():N}:-1", KeepGogInstallers = true
    };

    private static DownloadJob FailedArchiveJob(DownloadSettings previous, bool offlineInstaller) =>
        Job("test-game", DownloadState.Failed) with
        {
            Kind = offlineInstaller ? DownloadKind.OfflineInstaller : DownloadKind.Update,
            Automatic = !offlineInstaller,
            ArchiveTarget = GogArchiveTarget.Capture(previous), Reason = DownloadReason.ArchiveTargetChanged,
            Platform = "linux", StoreGameId = "11", Revision = new string('A', 64),
            PayloadReady = true, PayloadRevision = new string('D', 64)
        };

    private static DownloadManagerService StartPausedArchiveQueue(string path, DownloadSettings settings, DownloadJob job)
    {
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([job], isPaused: true);
        }
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(settings, (_, _) => throw new InvalidOperationException("The queue is paused."));
        return manager;
    }

    private static async Task RetryInDownloadManager(DownloadManagerService manager, Func<string, Task<bool>> confirm,
        bool enabled = true)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
        {
            using var vm = new DownloadManagerViewModel(manager, id => id, null, () => null, _ => false, (_, _) => { }, confirm);
            Assert.Equal(enabled, vm.Retry.CanExecute(null));
            if (enabled)
                await vm.Retry.ExecuteAsync(null);
        }).WaitAsync(TimeSpan.FromSeconds(5));
    }
}
