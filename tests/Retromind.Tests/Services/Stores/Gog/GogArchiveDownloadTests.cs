using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveDownloadTests
{
    [Fact]
    public async Task F28G_QueuedDlcDownloadRegistersOnlyItsOwnSetBesideScopedBase()
    {
        using var fixture = new GogArchiveCleanupTests.Fixture();
        var settings = fixture.Settings with { KeepGogInstallers = true };
        var main = await fixture.AdoptInPlace(version: "1.0", explicitBinding: true);
        using var api = new Api(["11", "22"], ["11"]);
        api.AddProduct("11", "Game 11", ["22"], api.Group("linux", "en", "fixture-group", "1.0", api.Part("setup.sh", "original")));
        api.AddProduct("22", "Expansion", [], api.Group("linux", "en", "fixture-group", "1.0", api.Part("dlc.sh", "dlc")));
        Serve(api, 2, "dlc.sh", "dlc");
        await api.SignInAsync();
        var overview = await fixture.Store.LoadOverviewAsync(settings);
        var comparison = await api.Inventory.CompareArchiveAsync(fixture.Store, settings, overview, "11", onlySelected: true, includeCurrentDownload: true);
        var family = await GogArchiveDownloadPlanning.PrepareManualFamilyAsync(api.Inventory, fixture.Store,
            new(settings, overview, comparison), Assert.Single(comparison.Variants).Plan!, true, _ => false, default);
        Assert.NotNull(family);
        Assert.True(family.Main.Present);
        var plan = Assert.Single(family.Dlcs).Download;
        var execution = Execution(settings, plan);
        execution = execution with { Job = execution.Job with { ItemId = "archive-22", StoreGameId = "22" } };
        var result = await new GogQueuedDownloadService(api.Installer).DownloadAsync(execution, "22", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.Completed, result.State);
        var final = await fixture.Store.LoadOverviewAsync(settings);
        Assert.Empty(final.Issues);
        Assert.Equal(main.Assignment, final.Manifest.Assignments.Single(assignment => assignment.ProductId == "11"));
        var dlc = Assert.Single(final.Receipts, entry => entry.Assignment.ProductId == "22");
        Assert.Equal(main.SourceDirectory, dlc.SourceDirectory);
        Assert.False(dlc.Assignment.HasDirectoryScope);
        Assert.Single(dlc.Assignment.BoundInstallers);
        Assert.Equal("original", File.ReadAllText(fixture.PartPath(main)));
        Assert.Equal("dlc", File.ReadAllText(fixture.PartPath(dlc)));
        Assert.DoesNotContain("/files/1/setup.sh", api.RequestPaths);
    }

    [Fact]
    public async Task F28F_FamilySelectionIncludesOwnedDlcRegardlessOfArchiveFilters()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var children = Enumerable.Range(100, 30).Select(id => id.ToString()).ToArray();
        using var api = new Api(["11", .. children, "999"], ["11"]);
        api.AddProduct("11", "Stellaris", [.. children, "999"], api.Group("windows", "en", "one", "1", api.Part("setup.exe", "game")));
        foreach (var child in children)
            api.AddProduct(child, "DLC " + child, [], api.Group("windows", child == children[0] ? "neutral" : "en",
                "one", "1", api.Part("dlc-" + child + ".exe", child)), api.Group("linux", "en", "two", "1", api.Part("other.sh", "other")));
        api.AddProduct("999", "Unavailable DLC", [], api.Group("windows", "en", "one", "1",
            api.Part("unknown.exe", "unknown", checksum: false)));
        await api.SignInAsync();
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        var store = new GogArchiveManifestStore();
        var overview = await store.LoadOverviewAsync(settings);
        var initial = await api.Inventory.CompareArchiveAsync(store, settings, overview, "11", onlySelected: true, includeCurrentDownload: true);
        var family = await api.Inventory.CompareArchiveAsync(store, settings, overview, "11", onlySelected: true,
            knownCatalog: initial.AccountProducts, includeCurrentDownload: true, selectedFamily: (GogInstallPlatform.Windows, "en"));
        var plans = family.Variants.Select(row => row.Plan).OfType<GogArchiveUpdatePlan>().ToArray();
        Assert.Equal(31, plans.Length);
        Assert.Equal(30, plans.Count(plan => plan.BaseProductId == "11"));
        Assert.Contains(family.Variants, row => row.ProductId == "999" && row.Plan == null && row.Problem?.IsFailure == true);
        Assert.All(plans, plan => Assert.Equal(GogInstallPlatform.Windows, plan.Offer.Platform));
        Assert.Equal("neutral", plans.Single(plan => plan.ProductId == children[0]).Offer.Language);
        var prepared = await GogArchiveDownloadPlanning.PrepareAsync(api.Inventory, store, new(settings, overview, family), plans, default);
        Assert.Equal(31, prepared.Count);
        var presence = store.ReadSelectedPresence(settings, overview, plans.Select(plan => plan.ProductId).ToHashSet(), default);
        Assert.True(presence.Available);
        var options = prepared.Select(item => GogArchiveDownloadPlanning.DescribeManualDownload(item,
            plans.Single(plan => plan.ProductId == item.Download.Product.Id), presence, false)).ToArray();
        Assert.All(options, option =>
        {
            Assert.True(option.NeedsQueue);
            Assert.True(option.DownloadBytes > 0);
            Assert.Null(option.Download.CleanupConsent);
        });
        Assert.Contains(string.Format(GogArchiveStrings.Get("Family.UnverifiedDlc", "{0} DLCs could not be verified and their download sizes are unknown."), 1),
            Retromind.Views.GogArchiveDlcChoiceDialog.Summary(options, unavailableDlc: 1));
    }

    [Fact]
    public async Task F28F_InterruptedMissingPartRepairResumesFromPendingReceipt()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        var store = new GogArchiveManifestStore();
        await api.SignInAsync();
        api.AddProduct("11", "Game", [], api.Group("windows", "en", "one", "1",
            api.Part("setup.exe", "main"), api.Part("setup-1.bin", "data")));
        Serve(api, 1, "setup.exe", "main");
        Serve(api, 2, "setup-1.bin", "data");
        var plan = Plan(api, settings, "Game", "windows", "en", "one", "1", ("setup.exe", "main"), ("setup-1.bin", "data"));
        var service = new GogQueuedDownloadService(api.Installer);
        Assert.Equal(DownloadState.Completed, (await service.DownloadAsync(Execution(settings, plan),
            "11", GogInstallPlatform.Windows, null, null, default)).State);
        var original = Assert.Single((await store.LoadOverviewAsync(settings)).Receipts);
        var main = root.GetPath("Offline", original.SourceDirectory, "setup.exe");
        var missing = root.GetPath("Offline", original.SourceDirectory, "setup-1.bin");
        File.Delete(missing);
        var execution = Execution(settings, plan);
        api.Installer.ArchivePublicationCheckpoint = (step, name) =>
        {
            if (step == GogArchivePublicationStep.PartPublished && name == "setup-1.bin")
                throw new IOException("Synthetic interruption after the missing part was published.");
        };
        var interrupted = await service.DownloadAsync(execution, "11", GogInstallPlatform.Windows, null, null, default);
        Assert.NotEqual(DownloadState.Completed, interrupted.State);
        Assert.Equal("data", File.ReadAllText(missing));
        Assert.Contains((await store.LoadOverviewAsync(settings)).Issues, issue => issue.Pending?.GenerationId == original.GenerationId);
        api.Installer.ArchivePublicationCheckpoint = null;
        var resumed = await new GogQueuedDownloadService(api.Installer).DownloadAsync(execution,
            "11", GogInstallPlatform.Windows, null, null, default);
        Assert.Equal(DownloadState.Completed, resumed.State);
        var repaired = Assert.Single((await new GogArchiveManifestStore().LoadOverviewAsync(settings)).Receipts);
        Assert.Equal(original.GenerationId, repaired.GenerationId);
        Assert.Equal("main", File.ReadAllText(main));
        Assert.Equal(original.Files.Single(file => file.RelativePath == "setup.exe").FileIdentity,
            repaired.Files.Single(file => file.RelativePath == "setup.exe").FileIdentity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F28F_RedownloadRepairsMissingPartOfPublishedInstaller(bool changed)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        var store = new GogArchiveManifestStore();
        await api.SignInAsync();
        api.AddProduct("11", "Game", [], api.Group("windows", "en", "one", "1",
            api.Part("setup.exe", "main"), api.Part("setup-1.bin", "data")));
        Serve(api, 1, "setup.exe", "main");
        Serve(api, 2, "setup-1.bin", "data");
        var plan = Plan(api, settings, "Game", "windows", "en", "one", "1", ("setup.exe", "main"), ("setup-1.bin", "data"));
        var service = new GogQueuedDownloadService(api.Installer);
        var first = await service.DownloadAsync(Execution(settings, plan), "11", GogInstallPlatform.Windows, null, null, default);
        Assert.Equal(DownloadState.Completed, first.State);
        var original = Assert.Single((await store.LoadOverviewAsync(settings)).Receipts);
        var main = root.GetPath("Offline", original.SourceDirectory, "setup.exe");
        var missing = root.GetPath("Offline", original.SourceDirectory, "setup-1.bin");
        File.Delete(missing);
        if (changed) File.WriteAllText(main, "foreign");
        var requests = api.RequestPaths.Count(path => path.StartsWith("/files/", StringComparison.Ordinal));
        var result = await service.DownloadAsync(Execution(settings, plan), "11", GogInstallPlatform.Windows, null, null, default);
        if (changed)
        {
            Assert.NotEqual(DownloadState.Completed, result.State);
            Assert.Equal("foreign", File.ReadAllText(main));
            Assert.False(File.Exists(missing));
            Assert.Equal(requests, api.RequestPaths.Count(path => path.StartsWith("/files/", StringComparison.Ordinal)));
        }
        else
        {
            Assert.Equal(DownloadState.Completed, result.State);
            Assert.Equal("data", File.ReadAllText(missing));
            Assert.Equal(requests + 1, api.RequestPaths.Count(path => path.StartsWith("/files/", StringComparison.Ordinal)));
            Assert.Equal(original.Files.Single(file => file.RelativePath == "setup.exe").FileIdentity,
                Assert.Single((await new GogArchiveManifestStore().LoadOverviewAsync(settings)).Receipts).Files.Single(file => file.RelativePath == "setup.exe").FileIdentity);
        }
        Assert.Equal(original.GenerationId, Assert.Single((await new GogArchiveManifestStore().LoadOverviewAsync(settings)).Receipts).GenerationId);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public async Task QueueUpdateDoesNotHashTheLinkedHistoricalReceipt(bool automatic, bool archiveOrder, bool cleanup)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        const string file = "setup.sh";
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true,
            AutomaticUpdates = automatic ? AutomaticUpdateMode.DownloadAndInstall : AutomaticUpdateMode.Disabled });
        if (cleanup)
            settings = GogArchiveVolume.Validate(settings).AllowFutureCleanup(settings);
        var store = new GogArchiveManifestStore();
        var service = new GogQueuedDownloadService(api.Installer);
        await api.SignInAsync();

        Offer(1, "initial");
        var baseline = await service.DownloadAsync(GameExecution(false), "11", GogInstallPlatform.Linux, null, null, default, "Game");
        Assert.Equal(DownloadState.InstallationPending, baseline.State);
        var historical = Assert.Single((await store.LoadOverviewAsync(settings)).Receipts);
        historical = GogHistoricalArchiveFixture.UseVersionsDirectory(root.GetPath("Offline"), historical);
        var path = root.GetPath("Offline", historical.Assignment.RelativePath, historical.FileName);
        var old = JsonNode.Parse(File.ReadAllBytes(path))!;
        old["schemaVersion"] = GogArchivePackageReceipt.CurrentSchema;
        old["files"]![0]!["fileIdentity"]!["mode"] = null;
        File.WriteAllText(path, old.ToJsonString());

        Offer(2, "replacement");
        var execution = archiveOrder ? Execution(settings,
            Plan(api, settings, historical.Assignment.RelativePath, "linux", "en", "one", "2", (file, "replacement")) with
            {
                Reason = GogArchiveDownloadReason.UpdateVariant,
                Generations = [historical.GenerationId]
            }) : GameExecution(automatic);
        var historicalPath = root.GetPath("Offline", historical.SourceDirectory, file);
        using var observed = new GogArchiveManifestTests.OpenMonitor([historicalPath]);
        var outcome = await service.DownloadAsync(execution, "11", GogInstallPlatform.Linux, null,
            archiveOrder ? null : baseline.ResolvedRevision, default, "Game");
        Assert.Equal(archiveOrder ? DownloadState.Completed : DownloadState.InstallationPending, outcome.State);
        Assert.False(observed.HasActivity());
        var receipts = (await store.LoadOverviewAsync(settings)).Receipts;
        var current = Assert.Single(receipts, receipt => receipt.PackageRevision == outcome.ResolvedRevision);
        var previous = Assert.Single(receipts, receipt => receipt.GenerationId == historical.GenerationId);

        Assert.Equal(historical.VerifiedUtc, previous.VerifiedUtc);
        Assert.False(Assert.Single(previous.Files).RecordedFileIdentity.HasMode);
        Assert.True(Assert.Single(current.Files).RecordedFileIdentity.HasMode);
        Assert.Single(api.RequestPaths, path => path == $"/files/1/{file}");
        Assert.Single(api.RequestPaths, path => path == $"/files/2/{file}");

        using var retryMonitor = new GogArchiveManifestTests.OpenMonitor([historicalPath]);
        var repeat = await service.DownloadAsync(execution, "11", GogInstallPlatform.Linux, null,
            archiveOrder ? null : baseline.ResolvedRevision, default, "Game");
        Assert.Equal(outcome.State, repeat.State);
        Assert.False(retryMonitor.HasActivity());
        Assert.Single(api.RequestPaths, path => path == $"/files/2/{file}");

        void Offer(int version, string contents)
        {
            api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", version.ToString(), api.Part(file, contents)));
            Serve(api, version, file, contents);
        }

        DownloadExecution GameExecution(bool auto) => new(new(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update,
            "", auto, false, false, DownloadState.Queued, Platform: "linux", StoreGameId: "11",
            ArchiveTarget: GogArchiveTarget.Capture(settings), ArchiveInstallConsent: settings.GogCleanupConsent),
            settings, false, _ => { }, () => false, QueueManagesGogStaging: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegularQueueUpdateShowsReceiptEvidenceWithoutMarkingTheOfferChecked(bool cleanup)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        const string file = "setup.sh";
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        var volume = GogArchiveVolume.Validate(settings);
        if (cleanup)
            settings = volume.AllowFutureCleanup(settings);
        var store = new GogArchiveManifestStore();
        var service = new GogQueuedDownloadService(api.Installer);
        await api.SignInAsync();

        var (_, previous) = await DownloadAsync(1, "1.0", "initial", null);
        var (job, update) = await DownloadAsync(2, "2.0", "replacement", previous.ResolvedRevision);
        var overview = await store.LoadOverviewAsync(settings);
        var current = Assert.Single(overview.Receipts, receipt => receipt.PackageRevision == update.ResolvedRevision);
        var retired = Assert.Single(overview.Receipts, receipt => receipt.PackageRevision == previous.ResolvedRevision);
        Assert.Equal(GogArchivePredecessor.From(retired), Assert.Single(current.Replaces));
        Assert.Equal(settings.GogCleanupConsent, current.CleanupConsent);
        var oldPath = root.GetPath("Offline", retired.SourceDirectory, file);
        await store.RunCleanupAsync(settings, [job with { State = update.State }], () => true);
        Assert.Equal(!cleanup, File.Exists(oldPath));

        var requests = api.RequestPaths.Count;
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true), store);
        await model.LoadAssignments.ExecuteAsync(null);
        var variant = Assert.Single(Assert.Single(model.ArchiveRows).Product.Variants);
        Assert.Equal(GogArchiveUpdateStatus.Unchecked, variant.Status);
        Assert.Contains(current.VerifiedUtc.ToLocalTime().ToString("g"), variant.Details);
        Assert.Equal(requests, api.RequestPaths.Count);
        if (cleanup)
        {
            var completed = job with { State = DownloadState.Completed, Revision = current.PackageRevision };
            await store.RunCleanupAsync(settings, [completed], () => true);
            Assert.False(File.Exists(oldPath));
            Assert.True(File.Exists(root.GetPath("Offline", current.SourceDirectory, file)));
        }

        async Task<(DownloadJob Job, DownloadOutcome Result)> DownloadAsync(int part, string version, string contents, string? installed)
        {
            api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", version, api.Part(file, contents)));
            Serve(api, part, file, contents);
            var game = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update, "", false, false, false,
                DownloadState.Queued, Platform: "linux", StoreGameId: "11", ArchiveTarget: GogArchiveTarget.Capture(settings),
                ArchiveInstallConsent: settings.GogCleanupConsent);
            var request = new DownloadExecution(game,
                settings, false, _ => { }, () => false);
            var result = await service.DownloadAsync(request, "11", GogInstallPlatform.Linux, null, installed, default, "Game");
            Assert.Equal(DownloadState.InstallationPending, result.State);
            Assert.Equal(DownloadReason.ManualGogInstallation, result.Reason);
            return (game, result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebindingARegularUpdateRevalidatesItsStagedInstaller(bool tampered)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        const string name = "setup.sh";
        const string content = "valid installer";
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", "1", api.Part(name, content)));
        Serve(api, 1, name, content);
        await api.SignInAsync();
        var old = new DownloadSettings();
        var configured = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        var target = GogArchiveTarget.Capture(configured);
        var service = new GogQueuedDownloadService(api.Installer);
        var job = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update, "", false, false, false,
            DownloadState.Queued, ArchiveTarget: GogArchiveTarget.Capture(old), Platform: "linux", StoreGameId: "11");
        var preparation = await service.DownloadAsync(Execution(job, old), "11", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.InstallationPending, preparation.State);
        Assert.True(preparation.PayloadReady);
        Assert.Single(api.RequestPaths, path => path == $"/files/1/{name}");
        var prepared = job with { Revision = preparation.ResolvedRevision!, PayloadReady = true, PayloadRevision = preparation.PayloadRevision };
        var mismatch = await service.DownloadAsync(Execution(prepared, configured), "11", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadReason.ArchiveTargetChanged, mismatch.Reason);
        if (tampered)
        {
            var package = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveInstallerPackageAsync("11", GogInstallPlatform.Linux));
            await File.WriteAllTextAsync(Path.Combine(GogInstallerArchive.GetStagingDirectory(package), name), new string('x', content.Length));
        }

        var path = root.GetPath("downloads.json");
        var failed = prepared with { State = mismatch.State, Reason = mismatch.Reason };
        using (var queueStore = new DownloadQueueStore(path))
        {
            queueStore.Load();
            queueStore.Save([failed], isPaused: false);
        }
        var finished = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Changed += () =>
        {
            if (manager.Snapshot().Single().Job is { } completed && (completed.State == DownloadState.InstallationPending ||
                completed is { State: DownloadState.Failed, Reason: DownloadReason.GogArchiveStagingProtected }))
                finished.TrySetResult(completed);
        };
        manager.Start(configured, (work, ct) => service.DownloadAsync(work, "11", GogInstallPlatform.Linux, null, null, ct));
        try
        {
            Assert.True(manager.Change(failed.Id, DownloadAction.Retry, (Assert.Single(manager.Snapshot()).Job, target)));
            var retried = await finished.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(target, retried.ArchiveTarget);
            Assert.Null(retried.PublishedArchiveGeneration);
            Assert.Single(api.RequestPaths, path => path == $"/files/1/{name}");
            var manifestStore = new GogArchiveManifestStore();
            var overview = await manifestStore.LoadOverviewAsync(configured);
            if (tampered)
            {
                Assert.Equal(DownloadReason.GogArchiveStagingProtected, retried.Reason);
                Assert.Empty(overview.Receipts);
                var package = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveInstallerPackageAsync("11", GogInstallPlatform.Linux));
                Assert.Equal(new string('x', content.Length),
                    await File.ReadAllTextAsync(Path.Combine(GogInstallerArchive.GetStagingDirectory(package), name)));
                return;
            }
            var receipt = Assert.Single(overview.Receipts);
            Assert.Empty(receipt.Replaces);
            Assert.Null(receipt.CleanupConsent);
            var archivedFile = root.GetPath("Offline", receipt.SourceDirectory, name);
            Assert.Equal(content, File.ReadAllText(archivedFile));
            using (var monitor = new GogArchiveManifestTests.OpenMonitor([archivedFile]))
            {
                var requests = api.RequestPaths.Count;
                Assert.True(await manifestStore.HasQueuedInstallerAsync(configured, "11", "Game",
                    GogInstallPlatform.Linux, retried.Revision, retried.PayloadRevision!));
                Assert.False(monitor.HasActivity());
                Assert.Equal(requests, api.RequestPaths.Count);
            }
            File.Delete(archivedFile);
            Assert.False(await manifestStore.HasQueuedInstallerAsync(configured, "11", "Game",
                GogInstallPlatform.Linux, retried.Revision, retried.PayloadRevision!));
        }
        finally { await manager.StopAsync(); manager.Release(); }

        static DownloadExecution Execution(DownloadJob entry, DownloadSettings settings) =>
            new(entry, settings, false, _ => { }, () => throw new InvalidOperationException("The update must not install."));
    }

    [Theory]
    [InlineData("Offline/Older title/setup.sh", false, false)]
    [InlineData("Offline/setup.sh", false, false)]
    [InlineData("Offline/Older title/setup.sh", true, false)]
    [InlineData("Offline/Game/setup.sh", false, true)]
    public async Task UnassignedCollectionDefersOnlyArchivingUntilTheUserChoosesADestination(string original, bool partlyAssigned, bool conflict)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var historical = root.CreateFile(original, "historical byte sequence");
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        var store = new GogArchiveManifestStore();
        if (partlyAssigned)
        {
            const string folder = "Older title";
            var other = root.CreateFile("Offline/Older title/dlc.sh", "another installer set");
            var identity = Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(other)!.Value;
            var set = new GogArchiveLocalInstallerSet(new(folder, "dlc.sh"), ["dlc.sh"], identity);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved,
                (await store.AddImportAssignmentsAsync(settings, await store.LoadAsync(settings),
                    [new(new("22", "DLC", folder), Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(Path.GetDirectoryName(other)!), set)],
                    () => true, default)).Status);
        }
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "en-2", "2", api.Part("setup.sh", "current")));
        Serve(api, 1, "setup.sh", "current");
        await api.SignInAsync();
        var service = new GogQueuedDownloadService(api.Installer);
        var target = conflict ? "Game (2)" : "Game";
        var plan = Plan(api, settings, target, "linux", "en", "en-2", "2", ("setup.sh", "current"));
        var execution = Execution(settings, plan);
        var library = execution with { Job = execution.Job with { ArchiveDownload = null } };

        var game = library with { Job = library.Job with { Kind = DownloadKind.Update } };
        if (conflict)
        {
            var blocked = await service.DownloadAsync(library, "11", GogInstallPlatform.Linux, null, null, default);
            Assert.Equal(DownloadReason.GogArchiveFolderConflict, blocked.Reason);
            Assert.DoesNotContain("/files/1/setup.sh", api.RequestPaths);
        }
        var ready = await service.DownloadAsync(game, "11", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.InstallationPending, ready.State);
        Assert.Equal(conflict ? DownloadReason.GogArchiveFolderConflict : DownloadReason.ManualGogInstallation, ready.Reason);
        Assert.True(ready.PayloadReady);
        Assert.Equal(!conflict, (await store.LoadAsync(settings)).Assignments.Any(assignment => assignment.ProductId == "11"));

        // The archive overview offers an explicit, pinned target; it may reuse the staged bytes.
        var completion = await service.DownloadAsync(execution, "11", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.Completed, completion.State);
        Assert.Single(api.RequestPaths, path => path == "/files/1/setup.sh");
        var receipt = Assert.Single((await store.LoadOverviewAsync(settings)).Receipts);
        Assert.Equal(target, receipt.Assignment.RelativePath);
        Assert.Empty(receipt.Replaces);
        await store.RunCleanupAsync(settings, [], () => true);
        Assert.Equal("historical byte sequence", File.ReadAllText(historical));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PublicationUsesNewlyConfirmedAssignmentOrPreservesTheExplicitTarget(
        bool explicitTarget, bool overlapsInstallation)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        var store = new GogArchiveManifestStore();
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "en-2", "2", api.Part("setup.sh", "current")));
        Serve(api, 1, "setup.sh", "current");
        await api.SignInAsync();
        var plan = Plan(api, settings, "Game", "linux", "en", "en-2", "2", ("setup.sh", "current"));
        var execution = Execution(settings, plan);
        if (!explicitTarget)
            execution = execution with { Job = execution.Job with { ArchiveDownload = null, Kind = DownloadKind.Update } };
        var directory = root.GetPath("Offline", "Older title");
        api.BeforeRequest = async (path, ct) =>
        {
            if (path != "/files/1/setup.sh")
                return;
            root.CreateFile("Offline/Older title/setup.sh", "historical byte sequence");
            ct.ThrowIfCancellationRequested();
            var snapshot = await store.LoadAsync(settings);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved,
                (await store.SaveAsync(settings, snapshot, new("11", "Game", "Older title"))).Status);
        };

        var outcome = await new GogQueuedDownloadService(api.Installer).DownloadAsync(execution, "11",
            GogInstallPlatform.Linux, overlapsInstallation ? directory : null, null, default);
        Assert.False(Directory.Exists(root.GetPath("Offline/Game")));
        Assert.Equal("historical byte sequence", File.ReadAllText(Path.Combine(directory, "setup.sh")));
        Assert.True(outcome.PayloadReady);
        var receipts = (await store.LoadOverviewAsync(settings)).Receipts;
        if (explicitTarget)
        {
            Assert.Equal(DownloadState.Failed, outcome.State);
            Assert.Equal(DownloadReason.ArchiveAssignmentRequired, outcome.Reason);
            Assert.Empty(receipts);
        }
        else
        {
            Assert.Equal(DownloadState.InstallationPending, outcome.State);
            if (overlapsInstallation)
            {
                Assert.Equal(DownloadReason.ArchiveAssignmentRequired, outcome.Reason);
                Assert.Empty(receipts);
            }
            else
                Assert.Equal("Older title", Assert.Single(receipts).Assignment.RelativePath);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F28D_ForeignTargetCreatedDuringTransferIsNeverAdopted(bool symbolicLink)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        var store = new GogArchiveManifestStore();
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "en-2", "2", api.Part("setup.sh", "current")));
        Serve(api, 1, "setup.sh", "current");
        await api.SignInAsync();
        var order = Plan(api, settings, "Game", "linux", "en", "en-2", "2", ("setup.sh", "current"));
        var execution = Execution(settings, order);
        execution = execution with { Job = execution.Job with { ArchiveDownload = null, Kind = DownloadKind.Update } };
        var other = root.CreateDirectory("Other");
        var foreign = Path.Combine(other, "original.sh");
        File.WriteAllText(foreign, "foreign original");
        api.BeforeRequest = (path, _) =>
        {
            if (path == "/files/1/setup.sh")
            {
                if (symbolicLink) Directory.CreateSymbolicLink(root.GetPath("Offline/Game"), other);
                else root.CreateFile("Offline/Game/original.sh", "foreign original");
            }
            return Task.CompletedTask;
        };
        var outcome = await new GogQueuedDownloadService(api.Installer).DownloadAsync(execution, "11", GogInstallPlatform.Linux,
            null, null, default);
        Assert.Equal(DownloadState.InstallationPending, outcome.State);
        Assert.Equal(DownloadReason.GogArchiveFolderConflict, outcome.Reason);
        Assert.True(outcome.PayloadReady);
        Assert.Empty((await store.LoadAsync(settings)).Assignments);
        Assert.Equal("foreign original", File.ReadAllText(root.GetPath("Offline/Game/original.sh")));
        Assert.False(File.Exists(root.GetPath("Offline/Game/setup.sh")));
        Assert.False(Directory.Exists(root.GetPath("Offline/Game (2)")));
    }

    [Fact]
    public async Task ArchiveLeaseDoesNotBlockPreparingAnIndependentGameDownload()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        var store = new GogArchiveManifestStore();
        root.CreateDirectory("Offline", "Game");
        await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings), new("11", "Game", "Game"));
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "en-2", "2", api.Part("setup.sh", "current")));
        Serve(api, 1, "setup.sh", "current");
        await api.SignInAsync();
        var execution = Execution(settings, Plan(api, settings, "Game", "linux", "en", "en-2", "2", ("setup.sh", "current")));
        execution = execution with { Job = execution.Job with { ArchiveDownload = null, Kind = DownloadKind.Update } };

        using (var lease = File.Open(root.GetPath("Offline", GogArchiveManifest.LeaseName), FileMode.Open, FileAccess.ReadWrite))
        {
            Assert.True(Retromind.Helpers.LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(lease));
            var ready = await new GogQueuedDownloadService(api.Installer).DownloadAsync(execution, "11",
                GogInstallPlatform.Linux, null, null, default);
            Assert.Equal(DownloadState.InstallationPending, ready.State);
            Assert.Equal(DownloadReason.ArchiveBusy, ready.Reason);
            Assert.True(ready.PayloadReady);
            Assert.Empty(Directory.GetFileSystemEntries(root.GetPath("Offline/Game")));
        }
        var outcome = await new GogQueuedDownloadService(api.Installer).DownloadAsync(execution, "11",
            GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.InstallationPending, outcome.State);
        Assert.Single(api.RequestPaths, path => path == "/files/1/setup.sh");
        Assert.Single((await store.LoadOverviewAsync(settings)).Receipts);
    }

    [Fact]
    public async Task ArchiveJobAndLibraryDownloadShareTheRegisteredDirectoryAndKeepPriorBytes()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var store = new GogArchiveManifestStore();
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        var archive = root.GetPath("Offline");
        root.CreateFile("Offline/My Game/MOD.exe", "mod");
        root.CreateFile("Offline/My Game/setup.exe", "old executable");
        var unassigned = root.CreateFile("Offline/Unrelated Unassigned/setup.sh", "another original");
        var snapshot = await store.LoadAsync(settings);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved,
            (await store.SaveAsync(settings, snapshot, new("11", "Game", "My Game"))).Status);
        api.AddProduct("11", "Game", [],
            api.Group("windows", "en", "en-1", "1", api.Part("setup.exe", "new executable"), api.Part("setup-1.bin", "first part")));
        Serve(api, 1, "setup.exe", "new executable");
        Serve(api, 2, "setup-1.bin", "first part");
        await api.SignInAsync();

        var service = new GogQueuedDownloadService(api.Installer);
        var plan = Plan(api, settings, "My Game", "windows", "en", "en-1", "1",
            ("setup.exe", "new executable"), ("setup-1.bin", "first part"));
        var outcome = await service.DownloadAsync(Execution(settings, plan), "11", GogInstallPlatform.Windows, null, null, default);
        Assert.Equal(DownloadState.Completed, outcome.State);
        var overview = await store.LoadOverviewAsync(settings);
        var first = Assert.Single(overview.Receipts);
        Assert.Equal(GogArchiveReceiptEvidence.Provider, first.Evidence);
        Assert.Equal("My Game", first.Assignment.RelativePath);
        Assert.Equal("new executable", File.ReadAllText(Path.Combine(archive, first.SourceDirectory, "setup.exe")));
        Assert.Equal("another original", File.ReadAllText(unassigned));
        Assert.Equal("first part", File.ReadAllText(Path.Combine(archive, first.SourceDirectory, "setup-1.bin")));
        Assert.Equal("old executable", File.ReadAllText(root.GetPath("Offline/My Game/setup.exe")));
        Assert.Equal("mod", File.ReadAllText(root.GetPath("Offline/My Game/MOD.exe")));

        var payloadRequests = api.RequestPaths.Count(path => path.StartsWith("/files/", StringComparison.Ordinal));
        var again = await service.DownloadAsync(Execution(settings, plan), "11", GogInstallPlatform.Windows, null, null, default);
        Assert.Equal(DownloadState.Completed, again.State);
        Assert.Equal(payloadRequests, api.RequestPaths.Count(path => path.StartsWith("/files/", StringComparison.Ordinal)));

        api.AddProduct("11", "Game", [],
            api.Group("linux", "de", "de-2", "2", api.Part("setup.sh", "native Linux")));
        Serve(api, 3, "setup.sh", "native Linux");
        var library = new DownloadExecution(new DownloadJob(Guid.NewGuid(), "library-game", DownloadStore.Gog,
            DownloadKind.OfflineInstaller, "", false, false, false, DownloadState.Queued,
            Platform: "linux", ArchiveTarget: GogArchiveTarget.Capture(settings)),
            settings, false, _ => { }, () => throw new InvalidOperationException("The job must not install."));
        var second = await service.DownloadAsync(library, "11", GogInstallPlatform.Linux, null, null, default, "Renamed local title");
        Assert.Equal(DownloadState.Completed, second.State);
        var after = await store.LoadOverviewAsync(settings);
        Assert.Equal(2, after.Receipts.Count);
        Assert.All(after.Receipts, item => Assert.Equal("My Game", item.Assignment.RelativePath));
        Assert.Equal("de", Assert.Single(after.Receipts, item => item.Platform == GogInstallPlatform.Linux).Language);
        Assert.Equal("new executable", File.ReadAllText(Path.Combine(archive, first.SourceDirectory, "setup.exe")));

        var package = await api.Installer.ResolveInstallerPackageAsync("11", GogInstallPlatform.Linux);
        Assert.NotNull(package);
        var volume = GogArchiveVolume.Validate(settings);
        var destination = await api.Installer.ResolveArchiveDestinationAsync(settings, volume, package, null, default);
        var reused = await api.Installer.FindVerifiedArchiveAsync(package, destination.FullPath, null, default,
            archiveVolume: volume, registeredArchive: destination);
        Assert.NotNull(reused);
        Assert.Equal("native Linux", File.ReadAllText(Path.Combine(reused.Value.Directory, "setup.sh")));
        var backup = await store.CaptureBackupAsync(settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Status);
        Assert.Equal(2, backup.Data!.Info.PackageReceipts);
        Assert.DoesNotContain(backup.Data.Files, file => Path.GetExtension(file.Path) is ".sh" or ".exe" or ".bin");
    }

    [Fact]
    public async Task ChangedAccountOfferAndArchiveBlockBeforeInstallerTransfer()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "current", "2", api.Part("setup.sh", "new")));
        await api.SignInAsync();
        var service = new GogQueuedDownloadService(api.Installer);
        var plan = Plan(api, settings, "Game", "linux", "en", "current", "1", ("setup.sh", "old"));

        var changed = await service.DownloadAsync(Execution(settings, plan), "11", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadReason.GogOfferChanged, changed.Reason);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
        var relocated = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Other" });
        var swap = await service.DownloadAsync(Execution(relocated, plan), "11", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadReason.ArchiveTargetChanged, swap.Reason);
        await api.Auth.SignOutAsync(forgetPersistentToken: true);
        await api.SignInAsync("other");
        var account = await service.DownloadAsync(Execution(settings, plan), "11", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadReason.SignIn, account.Reason);
        Assert.Empty(Directory.GetDirectories(root.GetPath("Offline")));
        Assert.Empty(Directory.GetDirectories(root.GetPath("Other")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiptPublicationCanBeRetriedWithoutReplacingTheCompleteGeneration(bool afterRename)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        var volume = GogArchiveVolume.Validate(settings);
        var package = new GogInstallerPackage("11", GogInstallPlatform.Linux, "Game", "1",
            [new GogInstallerDownloadFile("", "setup.sh", 3) { Checksum = new(3, Md5("abc")) }])
            { Language = "en", GroupId = "group" };
        var file = root.CreateFile("staging/setup.sh", "abc");
        var download = new GogDownloadedInstallerPackage(root.GetPath("staging"), file, [file]);
        var destination = new GogArchiveDestination(settings, volume, new("11", "Game", null), null, "Game");
        var ready = false;
        var interrupted = new GogArchiveManifestStore((step, name) =>
        {
            var failure = afterRename ? GogArchiveManifestCheckpoint.BeforeDirectorySync : GogArchiveManifestCheckpoint.BeforeRename;
            if (ready && step == failure && name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal))
                throw new IOException("Synthetic interruption during receipt publication.");
        });

        await Assert.ThrowsAsync<IOException>(() => interrupted.PublishDownloadAsync(destination, package, download, null, null, default,
            checkpoint: (step, _) => ready |= step == GogArchivePublicationStep.PartPublished));
        Assert.Equal(afterRename ? 1 : 0, (await interrupted.LoadOverviewAsync(settings)).Receipts.Count);
        var completedFile = Assert.Single(Directory.GetFiles(root.GetPath("Offline/Game"), "setup.sh", SearchOption.AllDirectories));
        var stamp = Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(completedFile);
        var store = new GogArchiveManifestStore();
        var directory = await store.PublishDownloadAsync(destination, package, download, null, null, default);
        Assert.Equal(completedFile, Path.Combine(directory, "setup.sh"));
        Assert.Equal(stamp, Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(completedFile));
        Assert.Single((await store.LoadOverviewAsync(settings)).Receipts);
    }

    [Fact]
    public async Task QueuePersistsDistinctVariantsAndNeverOffersInstallationForArchives()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        await api.SignInAsync();
        var en = Plan(api, settings, "Game", "linux", "en", "en", "1", ("setup.sh", "abc"));
        var de = Plan(api, settings, "Game", "linux", "de", "de", "1", ("setup.sh", "abc"));
        var windows = Plan(api, settings, "Game", "windows", "en", "win", "1", ("setup.exe", "abc"));
        var path = root.GetPath("downloads.json");
        using (var state = new DownloadQueueStore(path))
        {
            state.Load();
            state.Save([], isPaused: true);
        }
        var queue = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        queue.Start(settings, (_, _) => throw new InvalidOperationException("The queue is paused."));
        try
        {
            Assert.Equal(3, queue.EnqueueArchives([en, en, de, windows]));
            Assert.Equal(0, queue.EnqueueArchives([en]));
            Assert.All(queue.Snapshot(), row => Assert.False(queue.Change(row.Job.Id, DownloadAction.Install)));
        }
        finally
        {
            await queue.StopAsync();
            queue.Release();
        }

        using var reopened = new DownloadQueueStore(path);
        var persisted = reopened.Load();
        Assert.True(persisted.IsPaused);
        Assert.Equal(3, persisted.Jobs.Count);
        Assert.Contains(persisted.Jobs, job => job.ArchiveDownload?.Language == "de");
        Assert.Contains(persisted.Jobs, job => job.ArchiveDownload?.Platform == GogInstallPlatform.Windows);
        Assert.All(persisted.Jobs, job =>
        {
            Assert.Equal(GogArchiveTarget.Capture(settings), job.ArchiveTarget);
            Assert.Equal(en.Account, job.ArchiveDownload?.Account);
        });
    }

    [Fact]
    public async Task DlcUsesTheBaseDirectoryAndKeepsLocalOnlyEvidenceRestricted()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        var volume = GogArchiveVolume.Validate(settings);
        var store = new GogArchiveManifestStore();
        var parent = new GogArchiveProduct("11", "Base Game", null);
        var dlc = new GogArchiveProduct("22", "Expansion", parent.Id);
        root.CreateFile("Offline/Base_Game/notes.txt", "user files");
        var target = await store.ResolveDestinationAsync(settings, volume, dlc, parent, default);
        Assert.Equal("Base_Game (2)", target.RelativePath);
        var package = new GogInstallerPackage("22", GogInstallPlatform.Linux, dlc.Title, "1",
            [new GogInstallerDownloadFile("", "setup.sh", 3)]) { Language = "en" };
        var source = root.CreateFile("staging/setup.sh", "abc");
        var payload = await GogInstallerPayload.CaptureAsync(package, root.GetPath("staging"), default);
        var download = new GogDownloadedInstallerPackage(root.GetPath("staging"), source, [source]) { LocalPayload = payload };
        var published = await store.PublishDownloadAsync(target, package, download, null, null, default);
        var overview = await store.LoadOverviewAsync(settings);
        Assert.Equal(2, overview.Manifest.Assignments.Length);
        Assert.All(overview.Manifest.Assignments, entry => Assert.Equal(target.RelativePath, entry.RelativePath));
        var receipt = Assert.Single(overview.Receipts);
        Assert.Equal(dlc.Id, receipt.Assignment.ProductId);
        Assert.Equal(parent.Id, receipt.Assignment.BaseProductId);
        Assert.Equal(GogArchiveReceiptEvidence.LocalDownload, receipt.Evidence);
        Assert.Equal(GogArchiveManagement.HistoricalRestricted, receipt.Management);
        Assert.Null(Assert.Single(receipt.Files).ProviderMd5);
        Assert.Equal(payload.Revision, (await GogInstallerPayload.VerifyAsync(package, published, payload.Revision, default))?.Revision);
        var backup = await store.CaptureBackupAsync(settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Status);
        Assert.Equal(1, backup.Data!.Info.PackageReceipts);
        Assert.Equal(1, backup.Data.Info.HistoricalFiles);
        Assert.Equal("user files", File.ReadAllText(root.GetPath("Offline/Base_Game/notes.txt")));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task InstalledAndArchiveUpdatesTransferTheSameInstallerOnlyOnce(bool archiveFirst, bool keepInstallers)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings
            { GogArchiveDirectory = "Offline", KeepGogInstallers = keepInstallers });
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "group", "1", api.Part("setup.sh", "old")));
        Serve(api, 1, "setup.sh", "old");
        await api.SignInAsync();
        var service = new GogQueuedDownloadService(api.Installer);
        var initial = Plan(api, settings, "Game", "linux", "en", "group", "1", ("setup.sh", "old"));
        Assert.Equal(DownloadState.Completed, (await service.DownloadAsync(Execution(settings, initial), "11",
            GogInstallPlatform.Linux, null, null, default)).State);
        var store = new GogArchiveManifestStore();
        var previous = Assert.Single((await store.LoadOverviewAsync(settings)).Receipts);

        api.AddProduct("11", "Game", [], api.Group("linux", "en", "group", "2", api.Part("setup.sh", "new")));
        Serve(api, 2, "setup.sh", "new");
        var plan = Plan(api, settings, "Game", "linux", "en", "group", "2", ("setup.sh", "new")) with
        {
            Reason = GogArchiveDownloadReason.UpdateVariant,
            Generations = [previous.GenerationId]
        };
        var installed = new DownloadExecution(new DownloadJob(Guid.NewGuid(), "installed-11", DownloadStore.Gog,
            DownloadKind.Update, plan.ProviderRevision, false, false, false, DownloadState.Queued, StoreGameId: "11",
            Platform: "linux", ArchiveTarget: plan.Target), settings, false, _ => { }, () => throw new InvalidOperationException());
        var requests = archiveFirst ? new[] { Execution(settings, plan), installed } : [installed, Execution(settings, plan)];
        foreach (var request in requests)
        {
            var outcome = await service.DownloadAsync(request, "11", GogInstallPlatform.Linux, null,
                previous.PackageRevision, default);
            Assert.Equal(request.Job.Kind == DownloadKind.Update ? DownloadState.InstallationPending : DownloadState.Completed,
                outcome.State);
            Assert.True(outcome.PayloadReady);
            Assert.Equal(plan.ProviderRevision, outcome.PayloadRevision);
        }
        Assert.Single(api.RequestPaths, path => path == "/files/2/setup.sh");
        Assert.Equal(2, (await store.LoadOverviewAsync(settings)).Receipts.Count);
        if (!archiveFirst && !keepInstallers)
        {
            var package = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveInstallerPackageAsync("11", GogInstallPlatform.Linux));
            var staging = GogInstallerArchive.GetStagingDirectory(package);
            Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(staging, "setup.sh")));
            Assert.Equal(GogStagingCleanupStatus.Protected, (await api.Installer.DeleteInstalledQueuedStagingAsync(package)).Status);
            Assert.Equal(GogStagingCleanupStatus.Removed,
                (await api.Installer.DeleteInstalledQueuedStagingAsync(package, queueJobId: installed.Job.Id)).Status);
        }
    }

    [Fact]
    public async Task BulkEligibleUpdateRequiresAnIntactDocumentedBaselineAndRetainsItAfterPublication()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "group", "1", api.Part("setup.sh", "old")));
        Serve(api, 1, "setup.sh", "old");
        await api.SignInAsync();
        var service = new GogQueuedDownloadService(api.Installer);
        var initial = Plan(api, settings, "Game", "linux", "en", "group", "1", ("setup.sh", "old"));
        Assert.Equal(DownloadState.Completed, (await service.DownloadAsync(Execution(settings, initial), "11",
            GogInstallPlatform.Linux, null, null, default)).State);
        var store = new GogArchiveManifestStore();
        var old = Assert.Single((await store.LoadOverviewAsync(settings)).Receipts);

        api.AddProduct("11", "Game", [], api.Group("linux", "en", "group", "2", api.Part("setup.sh", "new")));
        Serve(api, 2, "setup.sh", "new");
        var update = Plan(api, settings, "Game", "linux", "en", "group", "2", ("setup.sh", "new")) with
        {
            Reason = GogArchiveDownloadReason.UpdateVariant,
            Generations = [new string('A', 64)]
        };
        var withoutBaseline = await service.DownloadAsync(Execution(settings, update), "11", GogInstallPlatform.Linux,
            null, null, default);
        Assert.Equal(DownloadReason.GogOfferChanged, withoutBaseline.Reason);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/2/", StringComparison.Ordinal));
        var updated = await service.DownloadAsync(Execution(settings, update with { Generations = [old.GenerationId] }),
            "11", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.Completed, updated.State);
        var receipts = (await store.LoadOverviewAsync(settings)).Receipts;
        Assert.Equal(2, receipts.Count);
        Assert.Equal("old", File.ReadAllText(root.GetPath("Offline", old.SourceDirectory, "setup.sh")));
        var current = Assert.Single(receipts, receipt => receipt.GenerationId != old.GenerationId);
        Assert.Equal("new", File.ReadAllText(root.GetPath("Offline", current.SourceDirectory, "setup.sh")));
    }

    [Fact]
    public async Task RateLimitRetainsRetryAfterWithoutRetryingOrStartingTransfer()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var api = new Api(["11"], ["11"]);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = "Offline" });
        await api.SignInAsync();
        api.Responses["/products/11"] = () => new(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(15)) }
        };
        var result = await new GogQueuedDownloadService(api.Installer).DownloadAsync(
            Execution(settings, Plan(api, settings, "Game", "linux", "en", "group", "1", ("setup.sh", "abc"))),
            "11", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadReason.GogRateLimited, result.Reason);
        Assert.True(result.RetryAt > DateTimeOffset.UtcNow.AddMinutes(14));
        Assert.Single(api.RequestPaths, path => path == "/products/11");
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PrivateMount_DownloadPublicationLeavesAReplacementMediumUntouchedAndCanResume()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;

        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var target = root.CreateDirectory("mountpoint");
        var original = root.CreateDirectory("original");
        var other = root.CreateDirectory("replacement");
        root.CreateFile("original/Game/MOD.sh", "keep mod");
        root.CreateFile("replacement/user.txt", "keep user data");
        var package = new GogInstallerPackage("11", GogInstallPlatform.Linux, "Game", "1",
            [new GogInstallerDownloadFile("", "setup.sh", 3) { Checksum = new(3, Md5("abc")) }])
            { Language = "en", GroupId = "group" };
        var file = root.CreateFile("staging/setup.sh", "abc");
        var download = new GogDownloadedInstallerPackage(root.GetPath("staging"), file, [file]);
        var empty = new GogArchiveManifestStore();
        var swapped = false;
        GogArchiveManifestTests.MountCommand("mount", "--bind", original, target);
        try
        {
            var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = target });
            Assert.Equal(GogArchiveManifestWriteStatus.Saved,
                (await empty.SaveAsync(settings, await empty.LoadAsync(settings), new("11", "Game", "Game"))).Status);
            var destination = new GogArchiveDestination(settings, GogArchiveVolume.Validate(settings), new("11", "Game", null),
                null, "Game");
            var interrupted = new GogArchiveManifestStore((step, name) =>
            {
                if (step != GogArchiveManifestCheckpoint.BeforeRename ||
                    !name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal))
                    return;
                GogArchiveManifestTests.MountCommand("mount", "--bind", other, target);
                swapped = true;
            });
            await Assert.ThrowsAsync<GogArchiveVolumeException>(() =>
                interrupted.PublishDownloadAsync(destination, package, download, null, null, default));
            Assert.Equal(["user.txt"], Directory.GetFileSystemEntries(other).Select(Path.GetFileName));
            Assert.Equal("keep user data", File.ReadAllText(Path.Combine(other, "user.txt")));
            GogArchiveManifestTests.MountCommand("umount", target);
            swapped = false;
            Assert.Empty((await empty.LoadOverviewAsync(settings)).Receipts);
            await empty.PublishDownloadAsync(destination, package, download, null, null, default);
            Assert.Single((await empty.LoadOverviewAsync(settings)).Receipts);
            Assert.Equal("keep mod", File.ReadAllText(Path.Combine(original, "Game", "MOD.sh")));
            Assert.Equal("abc", File.ReadAllText(file));
        }
        finally
        {
            if (swapped)
                GogArchiveManifestTests.MountCommand("umount", target);
            GogArchiveManifestTests.MountCommand("umount", target);
        }
    }

    [Fact]
    public async Task ReadOnlyReceiptRenameFailureResumesManagedMultipartPublication()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var target = root.CreateDirectory("backing");
        root.CreateFile("backing/Game/user.txt", "keep");
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = target });
        var store = new GogArchiveManifestStore();
        Assert.Equal(GogArchiveManifestWriteStatus.Saved,
            (await store.SaveAsync(settings, await store.LoadAsync(settings), new("11", "Game", "Game"))).Status);
        var destination = new GogArchiveDestination(settings, GogArchiveVolume.Validate(settings), new("11", "Game", null), null, "Game");
        var files = new[] { root.CreateFile("staging/setup.exe", "exe"), root.CreateFile("staging/setup-1.bin", "bin") };
        var package = new GogInstallerPackage("11", GogInstallPlatform.Windows, "Game", "1",
            files.Select(file => new GogInstallerDownloadFile("", Path.GetFileName(file), 3)
            {
                Checksum = new(3, Md5(File.ReadAllText(file)))
            }).ToArray()) { Language = "en", GroupId = "group" };
        var download = new GogDownloadedInstallerPackage(root.GetPath("staging"), files[0], files);
        var failed = false;
        var partsVisible = 0;
        var interrupted = new GogArchiveManifestStore((step, name) =>
        {
            if (partsVisible != files.Length || step != GogArchiveManifestCheckpoint.BeforeRename ||
                !name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal))
                return;
            failed = true;
            throw new IOException("Simulated EROFS at the receipt rename boundary.", 30);
        });
        var error = await Assert.ThrowsAnyAsync<IOException>(() =>
            interrupted.PublishDownloadAsync(destination, package, download, null, null, default,
                checkpoint: (step, _) => partsVisible += step == GogArchivePublicationStep.PartPublished ? 1 : 0));
        Assert.True(failed);
        Assert.Equal(DownloadReason.GogArchiveReadOnly, GogArchivePublication.StorageFailure(error));
        Assert.Empty((await store.LoadOverviewAsync(settings)).Receipts);
        Assert.All(files, file => Assert.True(File.Exists(file)));
        var alreadyPublished = Directory.GetFiles(root.GetPath("backing", "Game"), "setup*")
            .ToDictionary(file => file, LinuxFileSystemHelper.ReadEntryIdentity);
        Assert.Equal(files.Length, alreadyPublished.Count);

        await store.PublishDownloadAsync(destination, package, download, null, null, default);
        Assert.Single((await store.LoadOverviewAsync(settings)).Receipts);
        Assert.All(alreadyPublished, entry => Assert.Equal(entry.Value, LinuxFileSystemHelper.ReadEntryIdentity(entry.Key)));
        Assert.Equal("keep", File.ReadAllText(root.GetPath("backing", "Game", "user.txt")));
    }

    private static GogArchiveDownload Plan(Api api, DownloadSettings settings, string directory, string platform,
        string language, string group, string version, params (string Name, string Data)[] parts)
    {
        var os = platform == "windows" ? GogInstallPlatform.Windows : GogInstallPlatform.Linux;
        var variant = new GogArchiveVariant(os, language, group, version, parts.Select(part =>
            new GogArchiveFileMetadata(null, part.Name, Encoding.UTF8.GetByteCount(part.Data), Md5(part.Data))).ToArray());
        return new(GogArchiveTarget.Capture(settings),
            api.Installer.ArchiveAccount(api.Auth.CatalogAccountGeneration)!, new("11", "Game", null), null,
            directory, os, language, group, GogArchivePackageReceipt.CurrentRevision("11", variant), ImmutableArray<string>.Empty,
            GogArchiveDownloadReason.FirstArchive);
    }

    private static DownloadExecution Execution(DownloadSettings settings, GogArchiveDownload plan) =>
        new(new(Guid.NewGuid(), "archive-11", DownloadStore.Gog, DownloadKind.OfflineInstaller,
                plan.ProviderRevision, false, false, false, DownloadState.Queued, ArchiveDownload: plan,
                ArchiveTarget: plan.Target, StoreGameId: "11", Platform: GogInstallerArchive.GetPlatformName(plan.Platform)),
            settings, false, _ => { }, () => throw new InvalidOperationException("The archive job must not install."));

    private static void Serve(Api api, int part, string name, string content) =>
        api.Responses[$"/files/{part}/{name}"] = () => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(content))
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") }
            }
        };

    private static string Md5(string value) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value)));
}
