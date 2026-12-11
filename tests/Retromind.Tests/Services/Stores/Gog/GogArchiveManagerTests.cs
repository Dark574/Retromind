using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveManagerTests
{
    [Fact]
    public async Task CentralUpdateListUsesExistingPlansWithoutMediaItemsAndQueuesEachPackageOnce()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "22"], ["11"]);
        api.AddProduct("11", "Orbit", ["22"], api.Group("linux", "en", "base", "1", api.Part("setup.sh", "base")));
        api.AddProduct("22", "Expansion", [], api.Group("windows", "de", "dlc", "1", api.Part("setup_dlc.exe", "previous")));
        root.CreateFile("archive/Orbit/setup.sh", "base");
        root.CreateFile("archive/Orbit/setup_dlc.exe", "previous");
        var context = await Prepare(root, api, new("11", "Orbit", "Orbit"), new("22", "Expansion", "Orbit", "11"));
        Assert.Equal(2, (await Adopt(api, context)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        api.AddProduct("22", "Expansion", [], api.Group("windows", "de", "dlc-next", "2", api.Part("setup_dlc.exe", "replacement")));
        var overview = await context.Store.LoadOverviewAsync(context.Settings);
        var comparison = await api.Inventory.CompareArchiveAsync(context.Store, context.Settings, overview);
        var snapshot = new GogArchiveOfferSnapshot(context.Settings, overview, comparison);
        var manager = new DownloadManagerService(root.GetPath("queue", "downloads.json"), new RecordingErrorService(), TimeProvider.System);
        // Open a paused queue to inspect the normal persisted archive jobs without starting transfers.
        manager.Start(context.Settings, (_, _) => Task.FromResult(new DownloadOutcome(DownloadState.Failed, DownloadReason.NetworkFailure)));
        manager.ToggleQueuePause();
        try
        {
            var games = new InstalledUpdateOffer[] {
                new(new MediaItem(), "Orbit", DownloadStore.Gog, "11", "new"),
                new(new MediaItem(), "Another game", DownloadStore.Epic, "33", "latest")
            };
            var vm = new DownloadUpdatesViewModel(_ => Task.FromResult(new DownloadUpdateCheck(games, snapshot)),
                async (_, rows, ct) =>
                {
                    var jobs = await GogArchiveDownloadPlanning.PrepareAsync(api.Inventory, context.Store, snapshot,
                        rows.Select(row => row.Plan).OfType<GogArchiveUpdatePlan>(), ct, updateOnly: true);
                    return manager.EnqueueArchives(jobs.Select(item => item.Download));
                });
            await vm.Check.ExecuteAsync(null);
            Assert.Equal(0, vm.SelectedCount);
            Assert.False(vm.QueueSelected.CanExecute(null));
            vm.GameRows[0].Marked = true;
            Assert.Null(vm.AllGamesMarked);
            Assert.False(vm.AllArchiveMarked);
            vm.AllArchiveMarked = true;
            Assert.Equal(2, vm.SelectedCount);
            vm.SelectAll.Execute(null);
            Assert.True(vm.AllGamesMarked);
            Assert.True(vm.AllArchiveMarked);
            Assert.Equal(3, vm.SelectedCount);
            vm.AllGamesMarked = false;
            Assert.Equal(1, vm.SelectedCount);
            var row = Assert.Single(vm.ArchiveRows);
            Assert.Equal("Expansion", row.Title);
            Assert.Contains("Windows · de · 2", row.Details);
            await vm.QueueSelected.ExecuteAsync(null);
            await vm.QueueSelected.ExecuteAsync(null);
            var item = Assert.Single(manager.Snapshot()).Job;
            Assert.Equal(DownloadKind.OfflineInstaller, item.Kind);
            Assert.False(item.InstallRequested);
            Assert.False(item.Automatic);
            Assert.Equal("22", item.StoreGameId);
            Assert.Equal(0, manager.EnqueueArchives([item.ArchiveDownload! with { GroupId = "renamed group" }]));
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Fact]
    public async Task PickerReadsOnlyTheSelectedFamilyAndKeepsLocalFindingsSeparate()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "22", "33"], ["11", "33"]);
        const string title = "Orbit";
        api.AddProduct("11", title, ["22"], api.Group("linux", "en", "base", "1", api.Part("setup.sh", "base")));
        api.AddProduct("22", "Expansion", [], api.Group("windows", "de", "dlc", "1", api.Part("setup_dlc.exe", "extra")));
        api.AddProduct("33", "Separate", [], api.Group("linux", "en", "other", "1", api.Part("setup_other.sh", "other")));
        root.CreateDirectory("archive", "Orbit");
        var context = await Prepare(root, api, new("11", title, "Orbit"), new("22", "Expansion", "Orbit", "11"));
        await api.SignInAsync();
        var overview = await context.Store.LoadOverviewAsync(context.Settings);
        var catalog = await api.Inventory.CompareArchiveAsync(context.Store, context.Settings, overview, onlySelected: true);
        Assert.Empty(catalog.Variants);
        Assert.Equal(0, catalog.Metrics.ProductRequests);
        var chosen = await api.Inventory.CompareArchiveAsync(context.Store, context.Settings, overview, "11",
            onlySelected: true, knownCatalog: catalog.AccountProducts);
        Assert.Equal(0, chosen.Metrics.LibraryRequests);
        Assert.Equal("Expansion", Assert.Single(chosen.AccountProducts, product => product.Id == "22").Title);
        Assert.DoesNotContain("33", api.ProductsRequested);
        Assert.All(chosen.Variants, variant => Assert.Equal("11", variant.ProductId));

        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => context.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true));
        var requestCount = api.RequestPaths.Count;
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(requestCount, api.RequestPaths.Count);
        var baseRow = Assert.Single(model.ArchiveRows);
        Assert.True(baseRow.HasChildren);
        model.ToggleDlcGroup.Execute(baseRow);
        var dlc = Assert.Single(model.ArchiveRows, row => row.Product.Id == "22");
        model.SetLocalArchiveCheck(new(GogArchiveTarget.Capture(context.Settings), GogArchiveLocalStatus.Complete, DateTimeOffset.Now,
            [new(GogArchiveLocalFindingKind.InstallerCandidate, "Orbit/setup_dlc.exe", new("22", "Expansion", "Orbit", "11"))]));
        model.SelectedArchiveRow = model.ArchiveRows.Single(row => row.Product.Id == dlc.Product.Id);
        Assert.Contains("setup_dlc.exe", Assert.Single(model.SelectedLocalFindings).Label);
        Assert.True(model.SelectedCanVerify);
        Assert.Equal(0, model.KnownArchiveUpdates);
        Assert.Equal(1, model.ArchiveAttentionCount);
    }

    [Fact]
    public async Task PackageReceiptsProtectAnArchiveWithALostManifestFromAutomaticRegistration()
    {
        using var root = new TemporaryDirectory();
        using var api = SingleProduct("game");
        root.CreateFile("archive/Game/setup.sh", "game");
        var context = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        Assert.Equal(GogArchiveAdoptionStatus.Saved, Assert.Single((await Adopt(api, context)).Items).Status);
        File.Delete(root.GetPath("archive", GogArchiveManifest.FileName));
        File.Delete(root.GetPath("archive", GogArchiveManifest.BackupName));

        var overview = await context.Store.LoadOverviewAsync(context.Settings);
        Assert.True(overview.RequiresRecovery);
        Assert.False(overview.CanCompare);
        var destination = await context.Store.PlanDirectoryAsync(context.Settings, new("123", "Game", null));
        Assert.Null(destination.RelativePath);
        var result = await context.Store.SaveAsync(context.Settings, overview.Manifest, new("123", "Game", "Game"));
        Assert.Equal(GogArchiveManifestWriteStatus.Blocked, result.Status);
        Assert.False(File.Exists(root.GetPath("archive", GogArchiveManifest.FileName)));
    }
}
