using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveF1Tests
{
    [Fact]
    public async Task CurrentOfferSurvivesPublicationPredecessorRemovalAndLaterFailedCheck()
    {
        using var root = new TemporaryDirectory();
        var checks = new GogArchiveCheckStore(root.RootPath);
        using var api = new Api(["11"], ["11"], checkStore: checks);
        api.AddProduct("11", "MENACE", [], api.Group("linux", "en", "one", "1", api.Part("old.sh", "first")));
        root.CreateFile("archive/Game/old.sh", "first");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "MENACE", "Game"));
        var old = Saved(await Adopt(api, setup));
        api.AddProduct("11", "MENACE", [], api.Group("linux", "en", "two", "2", api.Part("new.sh", "second")));
        var before = await setup.Store.LoadOverviewAsync(setup.Settings);
        var compared = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, before);
        Assert.Equal(GogArchiveUpdateStatus.UpdateAvailable, Assert.Single(compared.Variants).Status);
        var target = GogArchiveTarget.Capture(setup.Settings);
        var saved = Assert.Single(checks.ReadOffers(target, new HashSet<string> { "11" }));
        root.CreateFile("archive/Game/new.sh", "second");
        await Adopt(api, setup with { Snapshot = await setup.Store.LoadAsync(setup.Settings) });
        var current = Assert.Single((await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts, item => item.VersionLabel == "2");

        // Synthetic predecessor retirement. It must not retire the provider observation.
        File.Delete(root.GetPath("archive/Game/old.sh"));
        File.Delete(root.GetPath("archive/Game", old.FileName));
        checks.RemoveGeneration(target, "11", old.GenerationId);
        using var reopened = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), setup.Store);
        var requests = api.MetadataRequests;
        await reopened.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(GogArchiveUpdateStatus.Current, Assert.Single(Assert.Single(reopened.OverviewProducts).Variants).Status);
        Assert.Equal(current.GenerationId, reopened.SelectedOverviewGeneration?.Key);
        Assert.Equal(requests, api.MetadataRequests);

        var failed = saved with { Status = GogArchiveUpdateStatus.MetadataError, SucceededAt = null,
            AttemptedAt = DateTimeOffset.UtcNow, Offer = null, Revision = null };
        checks.RecordOffers(target, before.CheckBinding!, api.Inventory.ArchiveAccount(compared.AccountGeneration)!, [failed]);
        var restored = Assert.Single(new GogArchiveCheckStore(root.RootPath).ReadOffers(target, new HashSet<string> { "11" }));
        Assert.Equal(saved.SucceededAt, restored.SucceededAt);
        Assert.Equal(saved.Revision, restored.Revision);
        await reopened.RefreshArchiveOffersAsync();
        var variant = Assert.Single(Assert.Single(reopened.OverviewProducts).Variants);
        Assert.Equal(GogArchiveUpdateStatus.Current, variant.Status);
        Assert.True(variant.HasProviderError);
    }

    [Fact]
    public async Task LibraryCanReuseObservedArchiveOfferAndEvaluatesItsOwnInstalledRevision()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Quasimorph", [], api.Group("linux", "en", "one", "1", api.Part("old.sh", "first")));
        root.CreateFile("archive/Game/old.sh", "first");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Quasimorph", "Game"));
        var receipt = Saved(await Adopt(api, setup));
        api.AddProduct("11", "Quasimorph", [], api.Group("linux", "en", "two", "2", api.Part("new.sh", "second")));
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        var comparison = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview);
        Assert.Equal(GogArchiveUpdateStatus.UpdateAvailable, Assert.Single(comparison.Variants).Status);
        var requests = api.MetadataRequests;
        var remote = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveUpdatePackageAsync("11", GogInstallPlatform.Linux, "en", default));
        Assert.Equal(requests + 1, api.MetadataRequests);
        var installed = new GogInstalledSnapshot("item", "11", GogInstallPlatform.Linux, receipt.VersionLabel, null, [], null,
            VerifiedInstallerLanguage: "en");
        Assert.Equal(GogUpdateResult.UpdateAvailable, GogUpdateCheckService.EvaluateOffer(installed, remote, remote.OfferCheckedAt!.Value).Result);
        Assert.Equal(GogUpdateResult.UpToDate, GogUpdateCheckService.EvaluateOffer(installed with
        {
            InstalledVersion = "2", InstalledSignature = GogInstallerFingerprint.BuildSignature(remote)
        }, remote, remote.OfferCheckedAt.Value).Result);
        Assert.Equal(GogUpdateResult.NoBaseline, GogUpdateCheckService.EvaluateOffer(installed with
        {
            InstalledVersion = null
        }, remote, remote.OfferCheckedAt.Value).Result);
        Assert.All(remote.Files, part => Assert.Empty(part.Url));
    }

    [Fact]
    public async Task F28H01_CloseCombatLegacyCatalogSignatureRemainsUnverifiedWithCurrentArchive()
    {
        const string product = "2078946998";
        const string version = "2024.01.01.01";
        const string name = "setup_close_combat_modern_tactics_2024.01.01.01_(70883).exe";
        const long catalogSize = 921_698_304;
        using var root = new TemporaryDirectory();
        using var api = new Api([product], [product]);
        api.AddProduct(product, "Close Combat: Modern Tactics", [], api.Group("windows", "en", "installer_windows_en",
            version, api.Part(name, "synthetic installer", catalogSize: catalogSize)));
        root.CreateFile("archive/Game/" + name, "synthetic installer");
        var setup = await Prepare(root, api, new GogArchiveAssignment(product, "Close Combat: Modern Tactics", "Game"));
        var receipt = Saved(await Adopt(api, setup));
        GogObservedOffer? shared = null;
        api.Installer.OfferObserved += offer => shared = offer;
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        var comparison = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview);
        Assert.Equal(GogArchiveUpdateStatus.Current, Assert.Single(comparison.Variants).Status);
        var archiveObservation = Assert.IsType<GogObservedOffer>(shared);
        Assert.True(archiveObservation.FromArchive);
        var requests = api.MetadataRequests;
        var observed = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveUpdatePackageAsync(product, GogInstallPlatform.Windows, " ", default));
        Assert.Equal(requests + 1, api.MetadataRequests);
        Assert.Equal(Assert.Single(receipt.Files).ProviderSize, Assert.Single(observed.Files).Size);
        var directPackage = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveInstallerPackageAsync(product, GogInstallPlatform.Windows, default));
        var legacy = GogInstallerFingerprint.BuildLegacySignature(directPackage);
        Assert.Equal(catalogSize, Assert.Single(directPackage.Files).Size);
        var installed = new GogInstalledSnapshot("item", product, GogInstallPlatform.Windows, version, legacy, [], null);
        Assert.NotEqual(legacy, GogInstallerFingerprint.BuildLegacySignature(observed));
        Assert.Equal(GogInstallerFingerprint.BuildSignature(directPackage), GogInstallerFingerprint.BuildSignature(observed));
        foreach (var offer in new[] { directPackage, observed })
        {
            var (result, metadata) = GogUpdateCheckService.EvaluateOffer(installed, offer, DateTimeOffset.UtcNow);
            Assert.Equal(GogUpdateResult.Unverified, result);
            Assert.Equal("identity_legacy", metadata.Status);
            Assert.Equal(new GogEqualLegacyVersions(version, version), metadata.EqualLegacyVersions);
            Assert.False(metadata.UpdateAvailable);
            Assert.Null(metadata.VerifiedInstallerLanguage);
        }
        Assert.Null(GogArchiveManifestStore.FindInstalledInstallerLanguage(setup.Settings, installed, default));

        var game = new MediaItem
        {
            Title = "Close Combat: Modern Tactics",
            LauncherPath = root.GetPath("archive/Game/" + name),
            CustomFields = new()
            {
                [CustomFieldKeyHelper.StoreProviderId] = "gog", [CustomFieldKeyHelper.StoreGameId] = product,
                [CustomFieldKeyHelper.StoreInstallPath] = root.GetPath("installed"),
                [CustomFieldKeyHelper.StoreInstallPlatform] = "windows",
                [CustomFieldKeyHelper.StoreInstalledVersion] = version,
                [CustomFieldKeyHelper.StoreInstalledInstallerSignature] = legacy
            }
        };
        var node = new MediaNode { Name = "Fixture" };
        node.Items.Add(game);
        var workspace = new DesktopStoreWorkspace(new() { Downloads = setup.Settings },
            () => null, () => null, () => [node], () => false, () => false, _ => { }, _ => node, _ => null,
            () => Task.FromResult(true), () => { }, () => { }, () => { }, _ => Task.CompletedTask, (_, _) => Task.CompletedTask);
        var provider = new GogProvider(api.Auth, api.Library);
        var workflow = new DesktopGogWorkflow(workspace, provider, provider, api.Installer, new(), null!);
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(() => workflow.ApplyObservedOfferAsync(game, archiveObservation));
        Assert.Equal("identity_legacy", game.CustomFields[CustomFieldKeyHelper.StoreUpdateLastStatus]);
        GogUpdateMetadata? check = null;
        Assert.Equal(GogUpdateResult.Unverified, await workflow.CheckGogUpdatesForItemCoreAsync(game, true, default,
            observeMetadata: metadata => check = metadata));
        Assert.Equal("identity_legacy", check!.Status);
        Assert.Equal(legacy, game.CustomFields[CustomFieldKeyHelper.StoreInstalledInstallerSignature]);
        Assert.False(game.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage));
        Assert.False(GogMediaItemStateHelper.HasAnyUpdateAvailable(game));
        var format = Retromind.Resources.Strings.ResourceManager.GetString("Gog.Update.CheckLegacyEqualVersions", Retromind.Resources.Strings.Culture);
        Assert.Equal(string.Format(format!, version, version),
            DesktopGogWorkflow.GogUpdateCheckMessage(GogUpdateResult.Unverified, check.Status, false, check.EqualLegacyVersions));
        Assert.Equal(Retromind.Resources.Strings.ResourceManager.GetString("Gog.Update.CheckAvailable", Retromind.Resources.Strings.Culture),
            DesktopGogWorkflow.GogUpdateCheckMessage(GogUpdateResult.Unverified, check.Status, true, check.EqualLegacyVersions));

        workspace.Settings.Downloads = setup.Settings with { GameArchiveDisabled = true };
        Assert.Equal(GogUpdateResult.Unverified, await workflow.CheckGogUpdatesForItemCoreAsync(game, true, default,
            observeMetadata: metadata => check = metadata));
        Assert.Equal(new GogEqualLegacyVersions(version, version), check.EqualLegacyVersions);

    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F28I03_ArchiveReuseWindowKeepsTheSameVersionEvidence(bool fresh)
    {
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Fixture", [], api.Group("windows", "en", "en", "1.0", api.Part("setup.exe", "game")));
        await api.SignInAsync();
        var offer = new GogArchiveOffer(GogInstallPlatform.Windows, "en", "en", "1.0",
            [new("setup.exe", 4, Convert.ToHexString(System.Security.Cryptography.MD5.HashData("game"u8)))]);
        var catalog = await api.Installer.ReadArchiveProductAsync("11", (await api.Auth.GetValidAccessTokenAsync())!, default);
        api.Installer.PublishUpdateOffer(new(api.Auth.CatalogAccountGeneration, new("11", "Fixture", null), offer,
            DateTimeOffset.UtcNow - (fresh ? TimeSpan.Zero : TimeSpan.FromMinutes(1)),
            FromArchive: true, UnambiguousLanguageOffer: true, OnlyPlatformOffer: true,
            FileList: GogInstallService.UpdateFileListKey(Assert.Single(catalog.Groups).Parts)));
        var requests = api.MetadataRequests;
        var package = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveUpdatePackageAsync("11", GogInstallPlatform.Windows, null, default));
        Assert.Equal(fresh, requests + 1 == api.MetadataRequests);
        var snapshot = new GogInstalledSnapshot("item", "11", GogInstallPlatform.Windows, "1.0", new string('A', 64), [], null);
        var evaluated = GogUpdateCheckService.EvaluateOffer(snapshot, package, DateTimeOffset.UtcNow);
        Assert.Equal(GogUpdateResult.Unverified, evaluated.Result);
        Assert.Equal(new GogEqualLegacyVersions("1.0", "1.0"), evaluated.Metadata.EqualLegacyVersions);
    }

    [Fact]
    public async Task F28H01_ArchiveReceiptRecoversOnlyTheMatchingInstalledProviderLanguage()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Game", [], api.Group("windows", "de", "de", "1", api.Part("setup.exe", "first")));
        root.CreateFile("archive/Game/setup.exe", "first");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        var receipt = Saved(await Adopt(api, setup));
        var installed = new GogInstalledSnapshot("item", "11", GogInstallPlatform.Windows, "1",
            GogInstallerFingerprint.BuildSignature(GogArchiveManifestStore.LocalArchivePackage(receipt)), [], null);
        string? Recover(GogInstalledSnapshot state, DownloadSettings? settings = null) =>
            GogArchiveManifestStore.FindInstalledInstallerLanguage(settings ?? setup.Settings, state, default);
        Assert.Equal("de", Recover(installed));
        Assert.Null(Recover(installed with { StoreGameId = "22" }));
        Assert.Null(Recover(installed with { Platform = GogInstallPlatform.Linux }));
        Assert.Null(Recover(installed with { InstalledSignature = "gog-v2:" + new string('a', 64) }));
        Assert.Null(Recover(installed, setup.Settings with { GameArchiveDisabled = true }));
        Assert.Null(Recover(installed, setup.Settings with { GogArchiveIdentity = null }));

        api.AddProduct("11", "Game", [], api.Group("windows", "en", "en", "1", api.Part("english.exe", "english")),
            api.Group("windows", " DE ", "de", "1", api.Part("setup.exe", "new german")));
        var provider = new GogProvider(api.Auth, api.Library);
        var service = new GogUpdateCheckService(provider, api.Installer);
        GogUpdateMetadata? published = null;
        var result = await service.CheckAsync(installed, true, metadata =>
        {
            published = metadata;
            return Task.CompletedTask;
        }, _ => Task.CompletedTask, default, (state, _) => Task.FromResult(Recover(state)));
        Assert.Equal(GogUpdateResult.UpdateAvailable, result);
        Assert.Equal("de", published!.VerifiedInstallerLanguage);
        var current = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveUpdatePackageAsync("11", GogInstallPlatform.Windows, "de", default));
        Assert.Equal(GogInstallerArchive.GetRevision(current), published.AvailableRevision);
    }

    [Fact]
    public async Task LibraryObservationChangesOnlyTheAffectedArchiveProductAndRetainsOtherRows()
    {
        using var root = new TemporaryDirectory();
        var checks = new GogArchiveCheckStore(root.RootPath);
        using var api = new Api(["11", "22"], ["11", "22"], checkStore: checks);
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", "1", api.Part("old.sh", "first")));
        api.AddProduct("22", "Other", [], api.Group("linux", "en", "two", "1", api.Part("setup.sh", "second")));
        root.CreateFile("archive/Game/old.sh", "first");
        root.CreateFile("archive/Other/setup.sh", "second");
        var setup = await Prepare(root, api, new("11", "Game", "Game"), new("22", "Other", "Other"));
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var store = new GogArchiveManifestStore(checks: checks);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), store);
        await model.LoadAssignments.ExecuteAsync(null);
        var other = Assert.Single(model.OverviewProducts, row => row.Id == "22");
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "new-group", "2", api.Part("new.sh", "changed")));
        GogObservedOffer? shared = null;
        api.Installer.OfferObserved += offer => shared = offer;
        Assert.NotNull(await api.Installer.ResolveUpdatePackageAsync("11", GogInstallPlatform.Linux, "en", default));
        var observed = Assert.IsType<GogObservedOffer>(shared);
        var requests = api.MetadataRequests;
        await store.RecordObservedOffersAsync(setup.Settings, api.Inventory.ArchiveAccount(observed.Account)!, [observed]);
        await model.RefreshArchiveOffersAsync(new HashSet<string> { "11" });
        Assert.Equal(GogArchiveUpdateStatus.UpdateAvailable, Assert.Single(model.OverviewProducts.Single(row => row.Id == "11").Variants).Status);
        Assert.Same(other, model.OverviewProducts.Single(row => row.Id == "22"));
        Assert.Equal(requests, api.MetadataRequests);
    }

    [Fact]
    public async Task DesktopArchiveSearchQueuesTheSelectedFamilyAndKeepsTheGlobalQueuePaused()
    {
        using var root = new TemporaryDirectory();
        var checks = new GogArchiveCheckStore(root.RootPath);
        using var api = new Api(["11", "22", "33"], ["11", "33"], checkStore: checks);
        api.AddProduct("11", "Game", ["22"], api.Group("linux", "en", "one", "1", api.Part("base.sh", "first")));
        api.AddProduct("22", "DLC", [], api.Group("linux", "en", "two", "1", api.Part("dlc.sh", "second")));
        api.AddProduct("33", "Other", [], api.Group("linux", "en", "three", "1", api.Part("other.sh", "third")));
        root.CreateFile("archive/Game/base.sh", "first");
        root.CreateFile("archive/Game/dlc.sh", "second");
        root.CreateFile("archive/Other/other.sh", "third");
        var setup = await Prepare(root, api, new("11", "Game", "Game"), new("22", "DLC", "Game", "11"),
            new("33", "Other", "Other"));
        Assert.Equal(3, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        api.AddProduct("11", "Game", ["22"], api.Group("linux", "en", "one", "2", api.Part("base-new.sh", "new first")));
        api.AddProduct("22", "DLC", [], api.Group("linux", "en", "two", "2", api.Part("dlc-new.sh", "new second")));
        api.AddProduct("33", "Other", [], api.Group("linux", "en", "three", "2", api.Part("other-new.sh", "new third")));
        var settings = setup.Settings with { AutomaticUpdates = AutomaticUpdateMode.Disabled };
        var workspace = new DesktopStoreWorkspace(new() { Downloads = settings },
            () => null, () => null, () => [], () => false, () => false, _ => { }, _ => null, _ => null,
            () => Task.FromResult(true), () => { }, () => { }, () => { }, _ => Task.CompletedTask, (_, _) => Task.CompletedTask);
        var provider = new GogProvider(api.Auth, api.Library);
        var manager = new DownloadManagerService(root.GetPath("queue", "queue.json"), new RecordingErrorService(), TimeProvider.System);
        var workflow = new DesktopDownloadWorkflow(workspace,
            new DesktopGogWorkflow(workspace, provider, provider, api.Installer, new(), null!),
            new DesktopEpicWorkflow(workspace, null!, null!, null!, null!), manager,
            new GogQueuedDownloadService(api.Installer), new RecordingErrorService(), api.Inventory,
            new LibraryHealthService(root.RootPath, root.GetPath("Library"), checks));
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(() =>
        {
            workflow.Start();
            manager.ToggleQueuePause();
        });
        try
        {
            var start = api.ProductsRequested.Count;
            await UiThreadHelper.InvokeAsync(() => workflow.StartArchiveUpdates("11"));
            await workflow.ArchiveUpdateCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(["11", "22"], manager.Snapshot().Select(row => row.Job.StoreGameId!).Order().ToArray());
            Assert.DoesNotContain("33", api.ProductsRequested.Skip(start));
            Assert.All(manager.Snapshot(), row => Assert.False(row.Job.InstallRequested));
            await UiThreadHelper.InvokeAsync(() => workflow.StartArchiveUpdates(null));
            await workflow.ArchiveUpdateCompletion.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(["11", "22", "33"], manager.Snapshot().Select(row => row.Job.StoreGameId!).Order().ToArray());
            Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
        }
        finally
        {
            await UiThreadHelper.InvokeAsync(workflow.StopAsync);
            workflow.Release();
        }
    }

    [Fact]
    public async Task ArchivedFamilyOnlyPreparesTheSixInstalledDlcsAndPromotesTheSameQueueJob()
    {
        using var root = new TemporaryDirectory();
        var checks = new GogArchiveCheckStore(root.RootPath);
        var ids = Enumerable.Range(100, 11).Select(id => id.ToString()).ToArray();
        using var api = new Api(ids, ids, checkStore: checks);
        foreach (var id in ids)
        {
            api.AddProduct(id, "Product " + id, id == "100" ? ids[1..] : [],
                api.Group("linux", "en", id, "1", api.Part(id + ".sh", id)));
            root.CreateFile("archive/Game/" + id + ".sh", id);
        }
        var setup = await Prepare(root, api, ids.Select(id =>
            new GogArchiveAssignment(id, "Product " + id, "Game", id == "100" ? null : "100")).ToArray());
        Assert.Equal(11, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        foreach (var id in ids)
            api.AddProduct(id, "Product " + id, id == "100" ? ids[1..] : [],
                api.Group("linux", "en", id, "2", api.Part(id + "-new.sh", id + "new")));
        var store = new GogArchiveManifestStore(checks: checks);
        var overview = await store.LoadOverviewAsync(setup.Settings);
        var plans = new List<GogArchiveDownload>();
        await api.Inventory.CompareArchiveAsync(store, setup.Settings, overview, productCompared: result =>
        {
            plans.AddRange(GogArchiveDownloadPlanning.ObservedUpdates(api.Inventory, setup.Settings, overview, result));
            return Task.CompletedTask;
        });
        Assert.Equal(11, plans.Count);
        Assert.All(plans, plan => Assert.Equal(GogArchivePredecessor.From(
            Assert.Single(overview.Receipts, receipt => receipt.Assignment.ProductId == plan.Product.Id)), plan.Predecessor));
        foreach (var id in ids)
            root.CreateFile("archive/Game/" + id + "-new.sh", id + "new");
        await Adopt(api, setup with { Snapshot = await setup.Store.LoadAsync(setup.Settings) });
        var latest = await store.LoadOverviewAsync(setup.Settings);
        var receipt = Assert.Single(latest.Receipts, row => row.Assignment.ProductId == "100" && row.VersionLabel == "2");
        var installed = new MediaItem { Id = "game" };
        installed.GogDlcInstallations = ids.Skip(1).Take(6).Select(id => new GogDlcInstallationState
        {
            ProductId = id, Title = "DLC " + id, Platform = "linux", InstalledVersion = "1"
        }).ToList();
        var scope = DesktopGogWorkflow.CaptureGogInstallScope(installed);
        var order = Assert.Single(plans, plan => plan.Product.Id == "100");
        var requests = api.MetadataRequests;
        var prepared = Assert.IsType<GogPreparedInstallPlan>(await store.PrepareArchivedUpdateAsync(setup.Settings, order, "100", scope, default));
        Assert.Equal(7, prepared.Components.Count());
        Assert.Equal(ids.Skip(1).Take(6), prepared.Dlcs!.Select(dlc => dlc.Product));
        foreach (var component in prepared.Components)
            using (var source = store.OpenPreparedArchive(setup.Settings, component, default)) Assert.Equal("2", source.Package.Version);
        Assert.Equal(requests, api.MetadataRequests);

        var path = root.GetPath("queue", "downloads.json");
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(setup.Settings, (_, _) => Task.FromResult(new DownloadOutcome(DownloadState.Completed,
            PayloadReady: true, PayloadRevision: receipt.PayloadRevision, ResolvedRevision: receipt.PackageRevision,
            PublishedArchiveGeneration: receipt.GenerationId)));
        try
        {
            Assert.Equal(1, manager.EnqueueArchives([order]));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (manager.Snapshot().Single().Job.State != DownloadState.Completed)
                await Task.Delay(20, timeout.Token);
            var completed = manager.Snapshot().Single().Job;
            using (var access = manager.TryBeginExclusiveInstallAccess(null, requireIdle: true))
            {
                Assert.NotNull(access);
                Assert.False(manager.PromoteArchivedUpdate(completed, installed.Id, prepared));
                Assert.True(manager.PromoteArchivedUpdate(completed, installed.Id, prepared, access));
            }
            var pending = manager.Snapshot().Single().Job;
            Assert.Equal(completed.Id, pending.Id);
            Assert.Equal(DownloadState.InstallationPending, pending.State);
            Assert.False(pending.InstallRequested);
            Assert.False(pending.Automatic);
            Assert.True(DownloadQueueStore.IsValid(pending));
            Assert.Equal(0, manager.EnqueueArchives([order]));
        }
        finally { await manager.StopAsync(); manager.Release(); }

        var restarted = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        restarted.Start(setup.Settings, (_, _) => throw new InvalidOperationException("No installation was requested."));
        try
        {
            var pending = Assert.Single(restarted.Snapshot()).Job;
            Assert.Equal(DownloadState.InstallationPending, pending.State);
            Assert.Equal(7, pending.GogPlan!.Components.Count());
            Assert.False(pending.InstallRequested);
        }
        finally { await restarted.StopAsync(); restarted.Release(); }
    }
}

public sealed partial class GogArchiveDownloadTests
{
    [Fact]
    public async Task ArchiveUpdateReusesAnotherPreparedQueueStagingSourceWithoutReleasingIt()
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", "1", api.Part("old.sh", "old")));
        root.CreateFile("archive/Game/old.sh", "old");
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        var previous = Saved(await Adopt(api, setup));
        var settings = setup.Settings with { KeepGogInstallers = false };
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", "2", api.Part("new.sh", "new")));
        Serve(api, 2, "new.sh", "new");
        var package = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveInstallerPackageAsync("11", GogInstallPlatform.Linux));
        var owner = Guid.NewGuid();
        var staging = GogInstallerArchive.GetStagingDirectory(package, owner);
        var files = await api.Installer.DownloadInstallerPackageAsync(package, staging, null, null, null, default,
            queueJobId: owner, prepareForInstallation: true);
        var revision = GogInstallerArchive.GetRevision(package);
        var shared = Assert.IsType<GogPreparedInstallComponent>(GogPreparedInstallSource.CaptureStaging(
            package, files, files.LocalPayload?.Revision ?? revision, 0));
        Assert.Single(api.RequestPaths, path => path == "/files/2/new.sh");

        var order = Plan(api, settings, "Game", "linux", "en", "one", "2", ("new.sh", "new")) with
        {
            Reason = GogArchiveDownloadReason.UpdateVariant,
            Generations = [previous.GenerationId]
        };
        var execution = Execution(settings, order) with { SharedArchiveStaging = shared, QueueManagesGogStaging = true };
        var result = await new GogQueuedDownloadService(api.Installer).DownloadAsync(execution, "11",
            GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.Completed, result.State);
        Assert.NotNull(result.PublishedArchiveGeneration);
        Assert.Single(api.RequestPaths, path => path == "/files/2/new.sh");
        Assert.Null(result.GogStagingRelease);
        using var stillPrepared = GogPreparedInstallSource.OpenStaging(shared);
        Assert.True(File.Exists(stillPrepared.Files.EntryFilePath));
        Assert.Equal("new", File.ReadAllText(stillPrepared.Files.EntryFilePath));
    }
}
