using System.Text.Json.Nodes;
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

public sealed partial class GogArchiveDownloadTests
{
    [Theory]
    [InlineData(true, false, 2, false)]
    [InlineData(true, true, 3, false)]
    [InlineData(true, true, 4, false)]
    [InlineData(false, true, 4, false)]
    [InlineData(false, false, 4, false)]
    [InlineData(true, true, 2, true)]
    public async Task VariantUpdateFlow_PickerAndUpdateSearchSharePublicationCleanupPolicy(
        bool manual, bool automaticCleanup, int previousSchema, bool historicalPickerJob)
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        const string product = "11", title = "Emperor of the Fading Suns Enhanced", group = "installer_linux_en";
        const string oldName = "emperor_1_5_2i_p3.sh", newName = "emperor_1_5_2j_p4.sh";
        const string previousVersion = "1.5.2i-p3", newVersion = "1.5.2j-p4";
        api.AddProduct(product, title, [], api.Group("linux", "en", group, previousVersion, api.Part(oldName, "old")));
        root.CreateDirectory("archive", "Emperor");
        var context = await Prepare(root, api, new GogArchiveAssignment(product, title, "Emperor"));
        var settings = automaticCleanup ? GogArchiveVolume.Validate(context.Settings).AllowFutureCleanup(context.Settings) : context.Settings;
        var cache = new GogArchiveCheckStore(root.RootPath);
        var store = new GogArchiveManifestStore(checks: cache);
        var inventory = new GogArchiveInventory(api.Auth, api.Library, api.Installer) { CheckStore = cache };
        api.Installer.ArchiveChecks = cache;
        var downloader = new GogQueuedDownloadService(api.Installer);
        var archive = GogArchiveVolume.Validate(settings).Root;
        GogArchivePackageReceipt previous;
        if (previousSchema == 4)
        {
            Serve(api, 1, oldName, "old");
            var first = await downloader.DownloadAsync(Execution(settings,
                Plan(api, settings, "Emperor", "linux", "en", group, previousVersion, (oldName, "old"))),
                product, GogInstallPlatform.Linux, null, null, default);
            Assert.Equal(DownloadState.Completed, first.State);
            previous = Assert.Single((await store.LoadOverviewAsync(settings)).Receipts);
        }
        else
        {
            File.WriteAllText(Path.Combine(archive, "Emperor", oldName), "old");
            previous = Saved(await Adopt(api, context with { Store = store, Settings = settings }));
            var path = Path.Combine(archive, previous.Assignment.RelativePath, previous.FileName);
            var receipt = JsonNode.Parse(File.ReadAllBytes(path))!;
            receipt["schemaVersion"] = previousSchema;
            receipt["files"]![0]!["fileIdentity"]!.AsObject().Remove("mode");
            File.WriteAllText(path, receipt.ToJsonString());
        }

        await new LibraryHealthService(root.RootPath, root.GetPath("Library"), cache).CheckArchiveAsync(settings, default);
        api.AddProduct(product, title, [], api.Group("linux", "en", group, newVersion, api.Part(newName, "new Linux")),
            api.Group("windows", "en", "installer_windows_en", newVersion, api.Part("setup.exe", "Windows")));
        Serve(api, 2, newName, "new Linux");
        var baseline = await store.LoadOverviewAsync(settings);
        var comparison = await inventory.CompareArchiveAsync(store, settings, baseline);
        var update = Assert.Single(comparison.Variants, variant => variant.Platform == GogInstallPlatform.Linux);
        Assert.Equal(GogArchiveUpdateStatus.UpdateAvailable, update.Status);
        var target = GogArchiveTarget.Capture(settings);
        var checkedAt = Assert.Single(cache.ReadOffers(target, new HashSet<string> { product }),
            offer => offer.Platform == GogInstallPlatform.Linux).AttemptedAt;
        var before = new GogArchiveOfferSnapshot(settings, baseline, comparison);

        GogArchiveDownload planned;
        if (manual)
        {
            var sent = new List<GogArchiveDownload>();
            using var picker = new GogInstallerPickerViewModel(
                (catalog, id, ct) => DesktopDownloadWorkflow.ReadInstallerPickerAsync(inventory, store, () => settings,
                    catalog, id, ct),
                async (snapshot, plan, ct) =>
                {
                    var jobs = await GogArchiveDownloadPlanning.PrepareAsync(inventory, store, snapshot, [plan], ct);
                    sent.AddRange(jobs.Select(job => job.Download));
                    return jobs.Count;
                }, (snapshot, ct) => GogArchiveDownloadPlanning.IsCurrentAsync(inventory, store, snapshot, settings, ct));
            picker.OpenForProduct(product, before);
            await picker.LoadingTask;
            Assert.Equal(2, picker.Variants.Count);
            picker.SelectedVariant = Assert.Single(picker.Variants, option => option.Plan?.Offer.Platform == GogInstallPlatform.Linux);
            await picker.Queue.ExecuteAsync(null);
            planned = Assert.Single(sent);
            Assert.Equal(GogArchiveDownloadReason.UpdateVariant, planned.Reason);
        }
        else
        {
            planned = Assert.Single(await GogArchiveDownloadPlanning.PrepareAsync(inventory, store, before,
                [update.Plan!], default, updateOnly: true)).Download;
            Assert.Equal(GogArchiveDownloadReason.UpdateVariant, planned.Reason);
        }
        Assert.Equal(previous.GenerationId, Assert.Single(planned.Generations));
        Assert.True(planned.PublicationBased);
        Assert.Equal(settings.GogCleanupConsent, planned.CleanupConsent);
        if (historicalPickerJob)
            planned = planned with { Reason = GogArchiveDownloadReason.ArchiveOffer, PublicationBased = false, CleanupConsent = null };

        var execution = Execution(settings, planned);
        var result = await downloader.DownloadAsync(execution, product, GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.Completed, result.State);
        var overview = await store.LoadOverviewAsync(settings);
        var current = Assert.Single(overview.Receipts, receipt => receipt.VersionLabel == newVersion);
        if (historicalPickerJob)
            Assert.Empty(current.Replaces);
        else
            Assert.Equal(previous.GenerationId, Assert.Single(current.Replaces).GenerationId);
        Assert.Equal(historicalPickerJob ? GogArchivePackageReceipt.PublicationSchema : GogArchivePackageReceipt.ArchiveLifecycleSchema, current.SchemaVersion);
        Assert.Null(current.InstallCleanup);
        Assert.Equal(!historicalPickerJob && previousSchema == 4 ? settings.GogCleanupConsent : null, current.CleanupConsent);
        var currentPath = Path.Combine(archive, current.SourceDirectory, newName);
        var oldPath = Path.Combine(archive, previous.SourceDirectory, oldName);
        var requests = api.RequestPaths.Count;

        var completed = execution.Job with
        {
            State = DownloadState.Completed, PublishedArchiveGeneration = current.GenerationId
        };
        await store.RunCleanupAsync(settings, historicalPickerJob ? [completed] : [], () => true);
        Assert.Equal(!historicalPickerJob && automaticCleanup && previousSchema == 4, !File.Exists(oldPath));

        if (historicalPickerJob)
        {
            var preview = await store.PreviewReviewedCleanupAsync(settings, default);
            var row = Assert.Single(preview.Rows, item => item.Previous.GenerationId == previous.GenerationId);
            Assert.True(row.ProposedReplacementLink);
            using var previewReads = new GogArchiveManifestTests.OpenMonitor([oldPath, currentPath]);
            var prepared = await store.PrepareCleanupAsync(settings, preview, row, default);
            using var proof = Assert.IsType<GogArchiveManualCleanupProof>(prepared.ManualProof);
            Assert.False(previewReads.HasActivity());
            var failed = false;
            var faulty = new GogArchiveManifestStore((step, file) =>
            {
                if (step == GogArchiveManifestCheckpoint.BeforeRename && Path.GetFileName(file) == current.FileName)
                {
                    failed = true;
                    throw new IOException("Synthetic failure while documenting the replacement.");
                }
            }, cache);
            var rejected = await faulty.RemoveCheckedGenerationAsync(settings, preview, proof, () => true, default);
            Assert.True(failed);
            Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, rejected.Status);
            Assert.Empty(rejected.Removed);
            Assert.True(File.Exists(oldPath));
            Assert.True(File.Exists(currentPath));
            Assert.Empty((await store.LoadOverviewAsync(settings)).Receipts.Single(receipt => receipt.GenerationId == current.GenerationId).Replaces);
        }

        await using var removalQueue = new RemovalQueue(root.RootPath, settings);
        var manuallyRemoved = File.Exists(oldPath);
        using (var view = Open(store, inventory))
        {
            await view.LoadAssignments.ExecuteAsync(null);
            AssertCurrent(view);
            if (File.Exists(oldPath))
            {
                var previousRow = Assert.Single(view.SelectedInstallerSets, row => row.Key == previous.GenerationId);
                view.SelectedOverviewGeneration = previousRow;
                await view.RemovalReady;
                Assert.True(view.RemoveReviewedInstaller.CanExecute(null), view.RemovalHint);
                using var monitor = new GogArchiveManifestTests.OpenMonitor([oldPath, currentPath]);
                await view.RemoveReviewedInstaller.ExecuteAsync(null);
                Assert.False(File.Exists(oldPath));
                Assert.All(monitor.CountOpens(), file => Assert.Equal(0, file.Value));
            }
        }

        var restartedCache = new GogArchiveCheckStore(root.RootPath);
        var restartedStore = new GogArchiveManifestStore(checks: restartedCache);
        using var reopened = Open(restartedStore, new GogArchiveInventory(api.Auth, api.Library, api.Installer) { CheckStore = restartedCache });
        await reopened.LoadAssignments.ExecuteAsync(null);
        AssertCurrent(reopened);
        var final = await restartedStore.LoadOverviewAsync(settings);
        var replacement = Assert.Single(final.Receipts, receipt => receipt.GenerationId == current.GenerationId);
        if (manuallyRemoved || !final.Receipts.Any(receipt => receipt.GenerationId == previous.GenerationId))
        {
            Assert.Empty(replacement.Replaces);
            Assert.Null(replacement.CleanupConsent);
            Assert.Null(replacement.DownloadCompletion);
        }
        else Assert.Equal(previous.GenerationId, Assert.Single(replacement.Replaces).GenerationId);
        Assert.True(File.Exists(currentPath));
        Assert.Equal(requests, api.RequestPaths.Count);

        GogArchiveInventoryViewModel Open(GogArchiveManifestStore manifest, GogArchiveInventory catalog) =>
            new(catalog, () => settings, () => Task.FromResult<string?>(null), _ => Task.FromResult(true), manifest, removalQueue: removalQueue.Manager);

        void AssertCurrent(GogArchiveInventoryViewModel viewModel)
        {
            var entry = Assert.Single(viewModel.ArchiveRows);
            var variant = Assert.Single(entry.Product.Variants);
            Assert.Equal(GogArchiveUpdateStatus.Current, variant.Status);
            var persisted = Assert.Single(cache.ReadOffers(target, new HashSet<string> { product }),
                offer => offer.Platform == GogInstallPlatform.Linux);
            Assert.Equal(checkedAt, persisted.AttemptedAt);
            Assert.Contains(persisted.AttemptedAt.ToLocalTime().ToString("g"), variant.Details);
            Assert.Equal("Linux", entry.Platform);
            Assert.Equal(newVersion, entry.Version);
            Assert.False(entry.Product.HasMultipleArchiveVariants);
            Assert.Contains(GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed"),
                entry.Product.InstallerSets.Single(set => set.Key == current.GenerationId).ContentCheck);
        }
    }

    [Theory]
    [InlineData("changed-group")]
    [InlineData("renamed-same-bytes")]
    [InlineData("two-unlinked-candidates")]
    [InlineData("local-only")]
    [InlineData("unrelated-saved-offer")]
    public async Task VariantUpdateFlow_DoesNotLinkUnprovenOrAmbiguousPredecessors(string scenario)
    {
        using var root = new TemporaryDirectory();
        using var profile = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        const string product = "11", group = "one";
        root.CreateDirectory("archive", "Game");
        var oldText = "old";
        var newText = scenario == "renamed-same-bytes" ? oldText : "new";
        var newGroup = scenario == "changed-group" ? "second" : group;
        const string oldName = "game-old.sh", newestName = "game-new.sh";
        api.AddProduct(product, "Game", [], api.Group("linux", "en", group, "1.1", api.Part(oldName, oldText)));
        var context = await Prepare(root, api, new GogArchiveAssignment(product, "Game", "Game"));
        var cache = new GogArchiveCheckStore(root.RootPath);
        var store = new GogArchiveManifestStore(checks: cache);
        var inventory = new GogArchiveInventory(api.Auth, api.Library, api.Installer) { CheckStore = cache };
        var downloader = new GogQueuedDownloadService(api.Installer);
        var settings = context.Settings;

        if (scenario == "local-only")
            root.CreateFile("archive/Game/" + oldName, oldText);
        else
        {
            Serve(api, 1, oldName, oldText);
            Assert.Equal(DownloadState.Completed, (await downloader.DownloadAsync(Execution(settings,
                Plan(api, settings, "Game", "linux", "en", group, "1.1", (oldName, oldText))), product,
                GogInstallPlatform.Linux, null, null, default)).State);
        }

        var id = 2;
        if (scenario == "two-unlinked-candidates")
        {
            const string secondName = "second.sh";
            api.AddProduct(product, "Game", [], api.Group("linux", "en", group, "1.2", api.Part(secondName, "also archived")));
            Serve(api, id++, secondName, "also archived");
            Assert.Equal(DownloadState.Completed, (await downloader.DownloadAsync(Execution(settings,
                Plan(api, settings, "Game", "linux", "en", group, "1.2", (secondName, "also archived"))), product,
                GogInstallPlatform.Linux, null, null, default)).State);
        }
        api.AddProduct(product, "Game", [], api.Group("linux", "en", newGroup, "2", api.Part(newestName, newText)));
        Serve(api, id, newestName, newText);
        var offers = await DesktopDownloadWorkflow.ReadInstallerPickerAsync(inventory, store, () => settings,
            null, product, default);
        var proposed = Assert.Single(offers!.Comparison.Variants).Plan!;
        var plan = Assert.Single(await GogArchiveDownloadPlanning.PrepareAsync(inventory, store, offers, [proposed], default)).Download;
        if (scenario == "unrelated-saved-offer")
        {
            var oldOffer = Assert.Single(cache.ReadOffers(GogArchiveTarget.Capture(settings), new HashSet<string> { product }));
            cache.RecordOffers(GogArchiveTarget.Capture(settings), offers.Overview.CheckBinding!,
                api.Inventory.ArchiveAccount(offers.Comparison.AccountGeneration)!,
                [oldOffer with { Revision = new string('A', 64) }]);
            plan = plan with { Reason = GogArchiveDownloadReason.ArchiveOffer };
        }
        var result = await downloader.DownloadAsync(Execution(settings, plan), product, GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.Completed, result.State);
        var overview = await store.PreviewReviewedCleanupAsync(settings, default);
        Assert.Empty(Assert.Single(overview.Overview.Receipts, receipt => receipt.VersionLabel == "2").Replaces);
        Assert.DoesNotContain(overview.Rows, row => row.RemovalReplacement != null);
    }

    [Fact]
    public async Task VariantUpdateFlow_OverviewKeepsLocallyDocumentedVariantsIncludingAMissingInstaller()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11"], ["11"]);
        string linux = root.CreateFile("archive/Game/setup_en.sh", "Linux EN");
        string windows = root.CreateFile("archive/Game/setup_de.exe", "Windows DE");
        api.AddProduct("11", "Game", [],
            api.Group("linux", "en", "one", "2", api.Part("setup_en.sh", "Linux EN")),
            api.Group("windows", "de", "two", "3", api.Part("setup_de.exe", "Windows DE")),
            api.Group("linux", "fr", "three", "4", api.Part("setup_fr.sh", "Linux FR")));
        var context = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        Assert.Equal(2, (await Adopt(api, context)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var cache = new GogArchiveCheckStore(root.RootPath);
        var inventory = new GogArchiveInventory(api.Auth, api.Library, api.Installer) { CheckStore = cache };
        var offer = await DesktopDownloadWorkflow.ReadInstallerPickerAsync(inventory, context.Store, () => context.Settings,
            null, "11", default);
        Assert.Equal(3, offer!.Comparison.Variants.Count);
        File.Delete(windows);
        using var model = new GogArchiveInventoryViewModel(inventory, () => context.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), context.Store);
        await model.LoadAssignments.ExecuteAsync(null);

        var row = Assert.Single(model.ArchiveRows);
        Assert.True(row.Product.HasMultipleArchiveVariants);
        Assert.Equal(new (GogInstallPlatform, string?)[] { (GogInstallPlatform.Linux, "en"), (GogInstallPlatform.Windows, "de") },
            row.Product.Variants.Select(variant => (variant.Platform!.Value, variant.Language)));
        Assert.Contains(row.Product.InstallerSets, set => set.Receipt?.Platform == GogInstallPlatform.Windows &&
            set.Presence?.State == GogArchivePresenceState.Missing);
        Assert.True(File.Exists(linux));
    }
}
