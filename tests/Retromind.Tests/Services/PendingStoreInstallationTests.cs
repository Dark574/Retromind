using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services;

public sealed class PendingStoreInstallationTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task RestartReconcilesOnlyItsPublishedReceipt(bool matchingRevision, bool publishedBeforeRestart)
    {
        using var root = new TemporaryDirectory();
        var path = root.GetPath("downloads.json");
        var wanted = new string('A', 64);
        var actual = matchingRevision ? wanted : new string('B', 64);
        var receipt = new StoreInstallationReceipt(Guid.NewGuid().ToString("N"), actual, new string('C', 64));
        var job = new DownloadJob(Guid.NewGuid(), "item", DownloadStore.Epic, DownloadKind.Update, wanted,
            false, false, true, DownloadState.Installing, DownloadReason.SavePending, Platform: "windows",
            RepairRequested: true, StoreGameId: "product", PendingInstallation: receipt);
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([job]);
        }

        var expected = new InstalledGameVersion("item", DownloadStore.Epic, "product", actual, "windows",
            Receipt: receipt);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        if (publishedBeforeRestart)
            manager.SetPublishedInstallations([expected]);
        else
            manager.SetPublishedInstallations([expected with
            {
                Receipt = receipt with { Token = Guid.NewGuid().ToString("N") }
            }]);

        var executions = 0;
        manager.Start(new DownloadSettings(), (_, _) =>
        {
            Interlocked.Increment(ref executions);
            throw new InvalidOperationException("The finished installer must not run again.");
        });
        try
        {
            var installed = Assert.Single(manager.Snapshot()).Job;
            Assert.Equal(matchingRevision ? DownloadState.Completed : DownloadState.Paused, installed.State);
            Assert.Equal(publishedBeforeRestart
                ? matchingRevision ? DownloadReason.None : DownloadReason.UpdatePendingAfterRepair
                : DownloadReason.SavePending, installed.Reason);

            if (!publishedBeforeRestart)
            {
                manager.SetPublishedInstallations([expected with { StoreGameId = "other" }]);
                Assert.Equal(DownloadReason.SavePending, Assert.Single(manager.Snapshot()).Job.Reason);
                manager.SetPublishedInstallations([expected with { Platform = "linux" }]);
                Assert.Equal(DownloadReason.SavePending, Assert.Single(manager.Snapshot()).Job.Reason);
                manager.SetPublishedInstallations([expected with { Receipt = receipt with { Revision = new string('D', 64) } }]);
                Assert.Equal(DownloadReason.SavePending, Assert.Single(manager.Snapshot()).Job.Reason);
            }

            manager.SetPublishedInstallations([expected]);
            manager.SetPublishedInstallations([expected]);
            Assert.Equal(matchingRevision ? DownloadReason.None : DownloadReason.UpdatePendingAfterRepair,
                Assert.Single(manager.Snapshot()).Job.Reason);
            Assert.Null(Assert.Single(manager.Snapshot()).Job.PendingInstallation);
            Assert.Equal(0, executions);
        }
        finally
        {
            await manager.StopAsync();
            manager.Release();
        }
    }

    [Fact]
    public async Task LibrarySaveConfirmsAppliedMetadataEvenWhenSettingsCannotBeWritten()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Probe.AppImage")));
        var library = new MediaDataService();
        var settings = new SettingsService();
        var tracker = new LibraryChangeTracker(library, (_, _) => { });
        var item = new MediaItem("Epic test game")
        {
            CustomFields =
            {
                [CustomFieldKeyHelper.StoreProviderId] = "epic",
                [CustomFieldKeyHelper.StoreGameId] = "product",
                [CustomFieldKeyHelper.StoreInstallPath] = "Library/Games/test",
                [CustomFieldKeyHelper.StoreInstalledVersion] = "2",
                [CustomFieldKeyHelper.StoreInstallationReceipt] = Guid.NewGuid().ToString("N")
            }
        };
        var version = StoreInstallationReceipt.Read(item)!;
        var path = root.GetPath("downloads.json");
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([new DownloadJob(Guid.NewGuid(), item.Id, DownloadStore.Epic, DownloadKind.Update,
                version.Revision, false, false, false, DownloadState.Completed, DownloadReason.SavePending,
                Platform: "windows", StoreGameId: "product", PendingInstallation: version.Receipt)]);
        }
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(new DownloadSettings(), (_, _) => throw new InvalidOperationException("Installer started twice."));
        tracker.LibraryPublished += (_, roots) => manager.SetPublishedInstallations(
            roots.Single().Items.Select(StoreInstallationReceipt.Read).OfType<InstalledGameVersion>());
        using var persistence = new DesktopPersistenceCoordinator(tracker, settings, () => false,
            () => Task.FromResult("{}"), new RecordingErrorService(), _ => Task.FromResult(true));
        root.CreateDirectory("app_settings.json.tmp");
        await UiThreadHelper.InvokeAsync(() =>
        {
            tracker.Initialize([new MediaNode("Epic") { Items = [item] }]);
            tracker.MarkDirty();
        });

        try
        {
            Assert.Equal((false, false), await persistence.SaveAsync());
            Assert.Equal((false, true), persistence.PendingFailures);
            Assert.Equal(DownloadReason.None, Assert.Single(manager.Snapshot()).Job.Reason);
            Assert.Equal(version, StoreInstallationReceipt.Read((await library.LoadAsync()).Single().Items.Single()));
        }
        finally
        {
            await manager.StopAsync();
            manager.Release();
            await UiThreadHelper.InvokeAsync(tracker.StopTracking);
        }
    }
}
