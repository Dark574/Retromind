using System.Globalization;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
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
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F28G_CurrentBaseCanOpenItsOwnedDlcFamily(bool hasDlc)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(hasDlc ? ["11", "22"] : ["11"], ["11"]);
        api.AddProduct("11", "Game", hasDlc ? ["22"] : [], api.Group("linux", "en", "base", "1.0", api.Part("setup.sh", "base")));
        if (hasDlc)
            api.AddProduct("22", "Expansion", [], api.Group("linux", "en", "dlc", "1.0", api.Part("expansion.sh", "expansion")));
        root.CreateFile("archive/Game/setup.sh", "base");
        var context = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        Assert.Equal(GogArchiveAdoptionStatus.Saved, Assert.Single((await Adopt(api, context)).Items).Status);
        var presence = (await context.Store.PreviewReviewedCleanupAsync(context.Settings, default)).InstallerPresence;
        GogArchiveUpdatePlan? chosen = null;
        bool dlcOnly = false;
        using var picker = new GogInstallerPickerViewModel(
            (catalog, id, ct) => DesktopDownloadWorkflow.ReadInstallerPickerAsync(api.Inventory, context.Store,
                () => context.Settings, catalog, id, ct), (_, plan, onlyDlc, _) =>
            {
                chosen = plan;
                dlcOnly = onlyDlc;
                return Task.FromResult(new GogInstallerPickerViewModel.QueueResult(0));
            }, (_, _) => Task.FromResult(true));
        picker.SetInstallerPresence(presence);
        picker.HideArchivedGames = hasDlc;
        picker.OpenForProduct("11", null);
        await picker.LoadingTask;
        picker.SelectedVariant = Assert.Single(picker.Variants);
        Assert.True(presence.HasCompleteOffer(picker.SelectedVariant.Plan!));
        Assert.Equal(hasDlc, picker.Queue.CanExecute(null));
        if (hasDlc)
        {
            await picker.Queue.ExecuteAsync(null);
            Assert.Equal("11", chosen?.ProductId);
            Assert.True(dlcOnly);
        }
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("missing", false, 0)]
    [InlineData("ready", true, 1)]
    [InlineData("empty", true, 0)]
    [InlineData("offline", false, 0)]
    public async Task InitialOverviewOnlyOffersSetupForAMissingManifest(string archiveState, bool showTable, int products)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api([], [], signedIn: false);
        root.CreateDirectory("archive", "Game");
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveManifestStore();
        if (archiveState is "ready" or "empty")
        {
            var manifest = await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings), new("11", "Game", "Game"));
            if (archiveState == "empty")
                Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await store.RemoveAsync(settings, manifest, "11")).Status);
        }
        if (archiveState == "offline")
            Directory.Move(root.GetPath("archive"), root.GetPath("disconnected"));

        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), store);
        Assert.True(model.ShowInitialArchiveLoading);
        Assert.False(model.ShowArchiveStatus);
        Assert.False(model.ShowArchiveTable);

        await model.LoadAssignments.ExecuteAsync(null);

        Assert.False(model.ShowInitialArchiveLoading);
        Assert.Equal(showTable, model.ShowArchiveTable);
        Assert.Equal(!showTable, model.ShowArchiveStatus);
        Assert.Equal(products, model.RegisteredArchiveProducts);
        Assert.Equal(archiveState == "missing" ? GogArchiveStrings.SetupTitle : DownloadStrings.Archive, model.ArchiveStatusTitle);
        if (archiveState == "offline")
        {
            Assert.NotEmpty(model.ArchiveSetupError);
            Assert.True(model.CanReloadUnavailableArchive);
        }
        Assert.Empty(api.RequestPaths);
    }

    [Theory]
    [InlineData("Capsized", "gog_capsized_2.0.0.2.sh", "", "2.0.0.2")]
    [InlineData("Airline Tycoon Deluxe", "gog_airline_tycoon_deluxe_2.0.0.9.sh", "", "2.0.0.9")]
    [InlineData("Another World - 20th Anniversary Edition", "gog_another_world_20th_anniversary_edition_2.0.0.2.sh", "", "2.0.0.2")]
    [InlineData("Capsized", "gog_capsized_2.0.0.2.sh", "2024 edition", null)]
    [InlineData("Capsized", "setup_capsized_v3_(12345).exe", "", "v3")]
    [InlineData("Capsized", "setup_capsized_(12345).exe", "", null)]
    [InlineData("Capsized", "setup_capsized_1.2_2.0_(12345).exe", "", null)]
    [InlineData("Capsized", "gog_capsized_2_0_0_2_12345.sh", "", "2.0.0.2")]
    [InlineData("Capsized", "gog_capsized_2_0_0_2.sh", "", null)]
    [InlineData("Foundation", "setup_foundation_alpha_1.12.0.19_(64bit)_(95897).exe", "Official Alpha", null)]
    [InlineData("Foundation", "setup_foundation_alpha_1.12.0.19_(64bit)_(95897).exe", "", "alpha 1.12.0.19")]
    [InlineData("Game 2.0", "gog_game_2.0.sh", "", null)]
    public async Task OverviewUsesAFileNameVersionOnlyWhenTheReceiptHasNoVersionAndTheNameIsClear(
        string title, string installer, string providerVersion, string? inferredVersion)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        var windows = installer.EndsWith(".exe", StringComparison.Ordinal);
        root.CreateFile("archive/Game/" + installer, "installer contents");
        api.AddProduct("11", title, [], api.Group(windows ? "windows" : "linux", "en", "one", providerVersion,
            api.Part(installer, "installer contents")));
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", title, "Game"));
        var receipt = Saved(await Adopt(api, setup));
        Assert.Equal(providerVersion, receipt.VersionLabel);
        var receiptPath = Assert.Single(ReceiptPaths(root));
        var before = File.ReadAllBytes(receiptPath);
        var requests = api.RequestPaths.Count;

        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        await model.LoadAssignments.ExecuteAsync(null);

        var display = providerVersion.Length != 0 ? providerVersion : inferredVersion == null
            ? GogArchiveStrings.Get("OverviewUnknownVersion", "Not specified")
            : string.Format(CultureInfo.CurrentCulture, GogArchiveStrings.Get("OverviewInstallerVersion", "{0} (Installer)"), inferredVersion);
        Assert.Equal(display, Assert.Single(model.ArchiveRows).Version);
        Assert.Equal(display, model.SelectedOverviewGeneration?.Version);
        Assert.Equal(requests, api.RequestPaths.Count);
        Assert.Equal(before, File.ReadAllBytes(receiptPath));
    }

    [Theory]
    [InlineData("en-US", "1.5 KiB (1,536 B)", "5.5 KiB (5,632 B)")]
    [InlineData("de-DE", "1,5 KiB (1.536 B)", "5,5 KiB (5.632 B)")]
    public async Task OverviewShowsEachMultipartInstallerFileAndItsTotalSize(string culture, string firstSize, string totalSize)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        const string executable = "setup_orbit_complete_edition_1.2_(12345).exe";
        const string bin = "setup_orbit_complete_edition_1.2_(12345)-1.bin";
        var executableBytes = new string('a', 1536);
        var binBytes = new string('b', 4096);
        root.CreateFile("archive/Orbit/" + executable, executableBytes);
        root.CreateFile("archive/Orbit/" + bin, binBytes);
        api.AddProduct("11", "Orbit", [], api.Group("windows", "en", "one", "1.2",
            api.Part(executable, executableBytes), api.Part(bin, binBytes)));
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Orbit", "Orbit"));
        var receipt = Saved(await Adopt(api, setup));
        var requests = api.RequestPaths.Count;

        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
                () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
            await model.LoadAssignments.ExecuteAsync(null);

            var generation = Assert.IsType<GogArchiveInventoryViewModel.OverviewGenerationRow>(model.SelectedOverviewGeneration);
            Assert.Equal(new[] { bin, executable }, generation.Files.Select(file => file.Name).Order(StringComparer.Ordinal));
            Assert.Equal(firstSize, Assert.Single(generation.Files, file => file.Name == executable).Size);
            Assert.EndsWith(totalSize, generation.TotalSize);
            Assert.All(generation.Files, file =>
            {
                var part = Assert.Single(receipt.Files, part => part.RelativePath == file.Name);
                Assert.Equal(part.Size, file.Bytes);
                Assert.Equal(part.Sha256, file.Sha256);
            });
            Assert.Equal(requests, api.RequestPaths.Count);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public async Task ArchiveSearchQueuesOnlyExistingVariantsWithIndependentPublicationPolicy()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "22"], ["11"]);
        api.AddProduct("11", "Orbit", ["22"], api.Group("linux", "en", "base", "1", api.Part("setup.sh", "base")));
        api.AddProduct("22", "Expansion", [], api.Group("windows", "de", "dlc", "1", api.Part("setup_dlc.exe", "previous")));
        root.CreateFile("archive/Orbit/setup.sh", "base");
        root.CreateFile("archive/Orbit/setup_dlc.exe", "previous");
        var context = await Prepare(root, api, new("11", "Orbit", "Orbit"), new("22", "Expansion", "Orbit", "11"));
        Assert.Equal(2, (await Adopt(api, context)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        api.AddProduct("11", "Orbit", ["22"],
            api.Group("linux", "en", "base", "2", api.Part("setup.sh", "base update")),
            api.Group("windows", "en", "extra", "2", api.Part("setup.exe", "additional variant")));
        api.AddProduct("22", "Expansion", [], api.Group("windows", "de", "dlc-next", "2", api.Part("setup_dlc.exe", "replacement")));
        var manager = new DownloadManagerService(root.GetPath("queue", "downloads.json"), new RecordingErrorService(), TimeProvider.System);
        // Open a paused queue to inspect the normal persisted archive jobs without starting transfers.
        manager.Start(context.Settings, (_, _) => Task.FromResult(new DownloadOutcome(DownloadState.Failed, DownloadReason.NetworkFailure)));
        manager.ToggleQueuePause();
        try
        {
            var overview = await context.Store.LoadOverviewAsync(context.Settings);
            var compared = new List<string>();
            var result = await api.Inventory.CompareArchiveAsync(context.Store, context.Settings, overview,
                updateScope: new HashSet<string> { "11", "22" }, productCompared: product =>
                {
                    var updates = GogArchiveDownloadPlanning.ObservedUpdates(api.Inventory, context.Settings, overview, product).ToArray();
                    Assert.Single(updates);
                    Assert.Equal(1, manager.EnqueueArchives(updates));
                    Assert.Equal(0, manager.EnqueueArchives(updates));
                    compared.Add(updates[0].Product.Id);
                    return Task.CompletedTask;
                });
            Assert.Equal(GogArchiveComparisonStatus.Complete, result.Status);
            Assert.Equal(["11", "22"], compared);
            var jobs = manager.Snapshot().Select(entry => entry.Job).ToArray();
            Assert.Equal(2, jobs.Length);
            Assert.All(jobs, job =>
            {
                Assert.Equal(DownloadKind.OfflineInstaller, job.Kind);
                Assert.False(job.InstallRequested);
                Assert.False(job.Automatic);
            });
            var dlc = Assert.Single(jobs, job => job.StoreGameId == "22");
            Assert.Equal(0, manager.EnqueueArchives([dlc.ArchiveDownload! with { GroupId = "renamed group" }]));
            Assert.Equal("de", dlc.ArchiveDownload!.Language);

            Assert.All(jobs.Where(job => job.Kind == DownloadKind.OfflineInstaller), job =>
                Assert.Equal(GogArchiveDownloadReason.UpdateVariant, job.ArchiveDownload!.Reason));
            Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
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
        Assert.Empty(model.OverviewStatus);
        Assert.Empty(model.ArchiveSetupError);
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
        Assert.Equal(1, model.AffectedArchiveProducts);
    }

    [Theory]
    [InlineData("11")]
    [InlineData("22")]
    [InlineData(null)]
    public async Task ArchivePickerOpensWithTheSelectedProductAndNeverSelectsAnInstaller(string? productId)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "22", "33"], ["11", "33"]);
        api.AddProduct("11", "Orbit", ["22", "44"],
            api.Group("linux", "en", "base", "1", api.Part("setup.sh", "base")),
            api.Group("windows", "en", "base-win", "1", api.Part("setup.exe", "windows")));
        api.AddProduct("22", "Expansion", [], api.Group("windows", "de", "dlc", "1", api.Part("setup_dlc.exe", "extra")));
        api.AddProduct("33", "Separate", [], api.Group("linux", "en", "other", "1", api.Part("setup_other.sh", "other")));
        api.AddProduct("44", "Unowned Expansion", []);
        root.CreateFile("archive/Orbit/setup.sh", "base");
        root.CreateFile("archive/Orbit/setup_dlc.exe", "extra");
        var context = await Prepare(root, api, new("11", "Orbit", "Orbit"), new("22", "Expansion", "Orbit", "11"));
        Assert.Equal(2, (await Adopt(api, context)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var known = await DesktopDownloadWorkflow.ReadInstallerPickerAsync(api.Inventory, context.Store, () => context.Settings,
            null, "11", CancellationToken.None);
        Assert.NotNull(known);
        var queued = new List<GogArchiveDownload>();
        GogArchiveOfferSnapshot? loaded = null;
        using var picker = new GogInstallerPickerViewModel(async (catalog, id, ct) =>
        {
            loaded = await DesktopDownloadWorkflow.ReadInstallerPickerAsync(api.Inventory, context.Store, () => context.Settings, catalog, id, ct);
            return loaded;
        }, async (snapshot, plan, ct) =>
        {
            var jobs = await GogArchiveDownloadPlanning.PrepareAsync(api.Inventory, context.Store, snapshot, [plan], ct);
            queued.AddRange(jobs.Select(job => job.Download));
            return jobs.Count;
        },
            (snapshot, ct) => GogArchiveDownloadPlanning.IsCurrentAsync(api.Inventory, context.Store, snapshot, context.Settings, ct));
        using var archive = new GogArchiveInventoryViewModel(api.Inventory, () => context.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), context.Store,
            downloadInstaller: picker.OpenForProduct);
        await archive.LoadAssignments.ExecuteAsync(null);
        archive.SetKnownArchiveUpdates(known);
        archive.ToggleDlcGroup.Execute(Assert.Single(archive.ArchiveRows));
        archive.SelectedArchiveRow = productId == null ? null : Assert.Single(archive.ArchiveRows, row => row.Product.Id == productId);

        Assert.True(archive.DownloadInstaller.CanExecute(null));
        archive.DownloadInstaller.Execute(null);
        await picker.LoadingTask;

        Assert.NotNull(loaded);
        Assert.Equal(productId, picker.SelectedProduct?.Product.Id);
        Assert.Null(picker.SelectedVariant);
        Assert.False(picker.Queue.CanExecute(null));
        Assert.DoesNotContain(picker.Products, item => item.Product.Id == "44");
        if (productId == null)
        {
            Assert.Empty(picker.Variants);
            Assert.Equal(0, loaded.Comparison.Metrics.ProductRequests);
        }
        else
        {
            Assert.Equal(0, loaded.Comparison.Metrics.LibraryRequests);
            Assert.Equal(0, loaded.Comparison.Metrics.OwnershipRequests);
            Assert.All(loaded.Comparison.Variants, variant => Assert.Equal(productId, variant.ProductId));
            Assert.Contains(picker.Variants, variant => variant.ProviderStatus == GogArchiveUpdateStatus.Current);
            Assert.Equal(productId == "11" ? 2 : 1, picker.Variants.Count);
            if (productId == "11")
                Assert.Equal(1, loaded.Comparison.Metrics.ProductRequests); // Known DLC title reused.
            Assert.Equal("Expansion", Assert.Single(picker.Products, item => item.Product.Id == "22").Product.Title);
        }

        Assert.Empty(queued);
        if (productId == "11")
        {
            picker.SelectedVariant = Assert.Single(picker.Variants, variant => variant.Plan?.Offer.Platform == GogInstallPlatform.Windows);
            Assert.True(picker.Queue.CanExecute(null));
            await picker.Queue.ExecuteAsync(null);
            var job = Assert.Single(queued);
            Assert.Equal("11", job.Product.Id);
            Assert.Equal(GogArchiveDownloadReason.AdditionalVariant, job.Reason);
            Assert.Empty(job.Generations);
            Assert.Null(job.CleanupConsent);
            Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
            queued.Clear();
        }

        picker.Search = "Separate";
        picker.SelectedProduct = Assert.Single(picker.Products);
        await picker.LoadingTask;
        Assert.Equal("33", picker.SelectedProduct?.Product.Id);
        Assert.Single(picker.Variants);
        Assert.Null(picker.SelectedVariant);
        Assert.False(picker.Queue.CanExecute(null));
        Assert.Empty(queued);
    }

    [Fact]
    public async Task CurrentProviderOfferCanBeQueuedExplicitlyWhenTheArchivedLastPartIsAbsent()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Orbit", [], api.Group("windows", "en", "orbit", "1.0",
            api.Part("setup.exe", "exe"), api.Part("setup-1.bin", "first"),
            api.Part("setup-2.bin", "middle"), api.Part("setup-3.bin", "last")));
        foreach (var (name, content) in new[] { ("setup.exe", "exe"), ("setup-1.bin", "first"),
            ("setup-2.bin", "middle"), ("setup-3.bin", "last") })
            root.CreateFile("archive/Orbit/" + name, content);
        var context = await Prepare(root, api, new GogArchiveAssignment("11", "Orbit", "Orbit"));
        Assert.Equal(GogArchiveAdoptionStatus.Saved, Assert.Single((await Adopt(api, context)).Items).Status);
        File.Delete(root.GetPath("archive/Orbit/setup-3.bin"));
        var preview = await context.Store.PreviewReviewedCleanupAsync(context.Settings, default);
        Assert.Equal(GogArchivePresenceState.Incomplete, Assert.Single(preview.InstallerPresence["11"]).State);
        Assert.Contains(context.Store.CheckLocalInventory(context.Settings, default).Findings,
            item => item.Kind == GogArchiveLocalFindingKind.MissingInstaller && item.Path.EndsWith("setup-3.bin"));

        var queued = new List<GogArchiveDownload>();
        using var picker = new GogInstallerPickerViewModel(
            (catalog, id, ct) => DesktopDownloadWorkflow.ReadInstallerPickerAsync(api.Inventory, context.Store, () => context.Settings,
                catalog, id, ct), async (snapshot, plan, ct) =>
            {
                var prepared = await GogArchiveDownloadPlanning.PrepareAsync(api.Inventory, context.Store, snapshot, [plan], ct);
                queued.AddRange(prepared.Select(job => job.Download));
                return prepared.Count;
            }, (_, _) => Task.FromResult(true));
        picker.SetInstallerPresence(preview.InstallerPresence);
        picker.HideArchivedGames = true;
        picker.OpenForProduct(null, null);
        await picker.LoadingTask;
        picker.SelectedProduct = Assert.Single(picker.Products);
        await picker.LoadingTask;
        Assert.Contains("setup-3.bin", Assert.Single(picker.LocalInstallers));
        Assert.Null(picker.SelectedVariant);
        Assert.Empty(queued);
        var variant = Assert.Single(picker.Variants);
        Assert.Equal(GogArchiveUpdateStatus.Current, variant.ProviderStatus);
        Assert.False(picker.Queue.CanExecute(null));
        picker.SelectedVariant = variant;
        Assert.True(picker.Queue.CanExecute(null));
        await picker.Queue.ExecuteAsync(null);
        var job = Assert.Single(queued);
        Assert.Equal("11", job.Product.Id);
        Assert.Empty(job.Generations);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
        var index = 0;
        foreach (var (name, content) in new[] { ("setup.exe", "exe"), ("setup-1.bin", "first"),
            ("setup-2.bin", "middle"), ("setup-3.bin", "last") })
        {
            api.Responses[$"/files/{++index}/{name}"] = () => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(content)
                { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream") } }
            };
        }
        var execution = new DownloadExecution(new(Guid.NewGuid(), "archive-11", DownloadStore.Gog, DownloadKind.OfflineInstaller,
            job.ProviderRevision, false, false, false, DownloadState.Queued, ArchiveDownload: job, ArchiveTarget: job.Target,
            StoreGameId: "11", Platform: "windows"), context.Settings, false, _ => { },
            () => throw new InvalidOperationException("Archive download must not install."));
        var outcome = await new GogQueuedDownloadService(api.Installer).DownloadAsync(execution, "11", GogInstallPlatform.Windows,
            null, null, default);
        Assert.Equal(DownloadState.Completed, outcome.State);
        Assert.Equal("last", File.ReadAllText(root.GetPath("archive/Orbit/setup-3.bin")));
        var reopened = new GogArchiveManifestStore();
        Assert.Single((await reopened.LoadOverviewAsync(context.Settings)).Receipts);
        Assert.Equal(GogArchivePresenceState.Complete,
            Assert.Single((await reopened.PreviewReviewedCleanupAsync(context.Settings, default)).InstallerPresence["11"]).State);
    }

    [Fact]
    public async Task VerificationRefreshesArchiveStatusAndShowsSpecificFailuresWithoutAnotherProviderCheck()
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        string[] ids = ["11", "12", "13", "14", "15", "16"];
        using var api = new Api(ids, ids);
        root.CreateFile("archive/Current/setup.sh", "current");
        root.CreateFile("archive/Incomplete/setup.exe", "main");
        root.CreateFile("archive/Size/setup.sh", "size");
        root.CreateFile("archive/Checksum/setup.sh", "changed");
        root.CreateFile("archive/Metadata/setup.sh", "exists");
        root.CreateFile("archive/Renamed/setup-old.sh", "same");
        api.AddProduct("11", "Current", [], api.Group("linux", "en", "one", "1", api.Part("setup.sh", "current")));
        api.AddProduct("12", "Incomplete", [], api.Group("windows", "en", "two", "1",
            api.Part("setup.exe", "main"), api.Part("setup-1.bin", "data")));
        api.AddProduct("13", "Size", [], api.Group("linux", "en", "three", "1", api.Part("setup.sh", "longer")));
        api.AddProduct("14", "Checksum", [], api.Group("linux", "en", "four", "1", api.Part("setup.sh", "another")));
        api.AddProduct("15", "Metadata", [], api.Group("linux", "en", "five", "1", api.Part("setup.sh", "exists", checksum: false)));
        api.AddProduct("16", "Renamed", [], api.Group("linux", "en", "six", "1", api.Part("setup-new.sh", "same")));
        var setup = await Prepare(root, api, new("11", "Current", "Current"), new("12", "Incomplete", "Incomplete"),
            new("13", "Size", "Size"), new("14", "Checksum", "Checksum"), new("15", "Metadata", "Metadata"),
            new("16", "Renamed", "Renamed"));
        using var model = CreateModel();
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.All(model.OverviewProducts, row => Assert.Equal(GogArchiveUpdateStatus.Unchecked, Assert.Single(row.Variants).Status));
        Assert.All(model.ArchiveRows, row => Assert.Equal(GogArchiveStrings.Get("OverviewUnknownVersion", "Not specified"), row.Version));
        model.OpenLocalImport.Execute(null);
        await model.ResumeImport.ExecuteAsync(null);
        var receipt = Assert.Single((await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts);
        Assert.Equal("11", receipt.Assignment.ProductId);
        Assert.Equal(GogArchiveUpdateStatus.Unchecked, Assert.Single(Product(model, "11").Variants).Status);
        Assert.Contains(receipt.VerifiedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            Assert.Single(model.ArchiveRows, row => row.Product.Id == "11").StatusDetails);

        var requests = api.RequestPaths.Count;
        using var reopened = CreateModel();
        await reopened.LoadAssignments.ExecuteAsync(null);
        Assert.Equal(requests, api.RequestPaths.Count);
        Assert.Equal(GogArchiveUpdateStatus.Unchecked, Assert.Single(Product(reopened, "11").Variants).Status);
        var missing = Product(reopened, "12").VerificationFindings;
        Assert.Contains("setup-1.bin", missing);
        Assert.Contains(GogArchiveStrings.Get("Part.Missing", "Missing"), missing);
        Assert.Contains(string.Format(GogArchiveStrings.Get("Part.SizeMismatch", "Size differs (expected {0:N0} bytes, found {1:N0})"), 6, 4),
            Product(reopened, "13").VerificationFindings);
        Assert.Contains(GogArchiveStrings.Get("Part.Different", "Checksum differs"), Product(reopened, "14").VerificationFindings);
        Assert.Contains(GogArchiveStrings.Get("AdoptionIssue.ProviderMetadataUnavailable", "GOG installer metadata is missing or incomplete."),
            Product(reopened, "15").VerificationFindings);
        Assert.Contains(GogArchiveStrings.Get("AdoptionIssue.NoMatchingOffer", "No installer set in the current GOG offer matches this assignment."),
            Product(reopened, "16").VerificationFindings);
        Assert.Equal(5, reopened.AffectedArchiveProducts);

        api.AddProduct("11", "Current", [], api.Group("linux", "en", "one", "2", api.Part("setup.sh", "replacement")));
        await reopened.CompareProductInstallers.ExecuteAsync(Assert.Single(reopened.ArchiveRows, row => row.Product.Id == "11"));
        Assert.Equal(GogArchiveUpdateStatus.UpdateAvailable, Assert.Single(Product(reopened, "11").Variants).Status);

        GogArchiveInventoryViewModel CreateModel() => new(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), setup.Store);
        static GogArchiveInventoryViewModel.OverviewProductRow Product(GogArchiveInventoryViewModel view, string id) =>
            Assert.Single(view.OverviewProducts, row => row.Id == id);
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
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => context.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), context.Store,
            libraryHealth: new(root.RootPath, root.GetPath("Library")));
        await model.LoadAssignments.ExecuteAsync(null);
        Assert.True(model.ShowArchiveStatus);
        Assert.Empty(model.GameArchiveRows);
        Assert.Equal("GOG · " + GameArchiveStrings.Get("ManifestMissing", "Archive manifest missing"), model.GogArchiveConnection);
        Assert.True(model.RunLocalArchiveCheck.CanExecute(null));
        await model.RunLocalArchiveCheck.ExecuteAsync(null);
        Assert.Equal(DownloadStrings.Archive, model.ArchiveStatusTitle);
        Assert.Equal(GogArchiveStrings.Get("Manager.PreviousArchive",
            "Package receipts exist without a manifest. Restore the archive metadata to continue."), model.ArchiveSetupNotice);
        var destination = await context.Store.PlanDirectoryAsync(context.Settings, new("123", "Game", null));
        Assert.Null(destination.RelativePath);
        var result = await context.Store.SaveAsync(context.Settings, overview.Manifest, new("123", "Game", "Game"));
        Assert.Equal(GogArchiveManifestWriteStatus.Blocked, result.Status);
        Assert.False(File.Exists(root.GetPath("archive", GogArchiveManifest.FileName)));
    }
}
