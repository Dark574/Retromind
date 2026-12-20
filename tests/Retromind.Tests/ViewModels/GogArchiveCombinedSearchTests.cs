using System.Collections.Concurrent;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.ViewModels;

public sealed class GogArchiveCombinedSearchTests
{
    [Fact]
    public async Task LibrarySearchDoesNotScanArchiveAndSeparateChecksRetainUnchangedContentEvidence()
    {
        using var root = new TemporaryDirectory();
        var savedChecks = new GogArchiveCheckStore(root.RootPath);
        using var api = new Api(["11", "22", "33"], ["11", "22", "33"], checkStore: savedChecks);
        api.AddProduct("11", "Game", ["22"], api.Group("linux", "en", "linux", "1", api.Part("old.sh", "first")),
            api.Group("windows", "en", "windows", "2", api.Part("setup.exe", "game"), api.Part("setup-1.bin", "data")));
        api.AddProduct("22", "DLC", [], api.Group("linux", "en", "addon", "1", api.Part("dlc.sh", "addon")));
        api.AddProduct("33", "Unknown", []);
        var old = root.CreateFile("archive/Game/old.sh", "first");
        var exe = root.CreateFile("archive/Game/setup.exe", "game");
        var bin = root.CreateFile("archive/Game/setup-1.bin", "data");
        var dlc = root.CreateFile("archive/Game/dlc.sh", "addon");
        var unknown = root.CreateFile("archive/Unknown/setup_unverified.sh", "unknown");
        var setup = await Prepare(root, api, new("11", "Game", "Game"), new("22", "DLC", "Game", "11"),
            new("33", "Unknown", "Unknown", InstallerSets: [new("Unknown", "setup_unverified.sh")]));
        Assert.Equal(3, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        api.AddProduct("11", "Game", ["22"], api.Group("linux", "en", "linux", "2", api.Part("new.sh", "second")),
            api.Group("windows", "en", "windows", "2", api.Part("setup.exe", "game"), api.Part("setup-1.bin", "data")));
        var fresh = root.CreateFile("archive/Game/new.sh", "second");
        await Adopt(api, setup with { Snapshot = await setup.Store.LoadAsync(setup.Settings) });
        var receipts = (await setup.Store.LoadOverviewAsync(setup.Settings)).Receipts;
        var native = Assert.Single(receipts, receipt => receipt.Files.Any(part => part.RelativePath == "new.sh"));
        Assert.Equal(4, receipts.Count);
        var target = GogArchiveTarget.Capture(setup.Settings);
        var verified = await setup.Store.CheckGenerationIntegrityAsync(setup.Settings, native, null, default);
        await savedChecks.RecordContentAsync(target, verified.CheckBinding!, verified.Observations);
        var health = new LibraryHealthService(root.RootPath, root.GetPath("Library"), savedChecks);
        var workflow = Workflow(api, setup.Settings, health);
        var phases = new ConcurrentQueue<DownloadUpdateProgress>();
        await OnUi(async () =>
        {
            using var model = ArchiveModel(api, setup.Settings, setup.Store, health);
            await model.LoadAssignments.ExecuteAsync(null);
            using var installerOpens = new GogArchiveManifestTests.OpenMonitor([old, exe, bin, dlc, unknown, fresh]);
            var first = await workflow.CheckUpdatesAsync(new InlineProgress<DownloadUpdateProgress>(phases.Enqueue), default);
            Assert.Empty(phases);
            Assert.Empty(first.Games);
            var (metadata, offers) = await CheckArchiveSeparately();
            Assert.Same(metadata.Overview, offers.Overview);
            Assert.Equal(3, metadata.ProductCount);
            Assert.Equal(GogArchiveLocalStatus.Complete, metadata.Status);
            Assert.Contains(metadata.Findings, finding => finding.Path == "Unknown/setup_unverified.sh");
            await model.ApplyUpdateSearchAsync(setup.Settings, offers.Overview, offers, health.ArchiveChecks, default);
            Assert.Contains(model.InstallerPresence["33"], set => set.State == GogArchivePresenceState.Unknown);
            Assert.Equal(GogArchiveStrings.Get("Manager.LocalComplete", ""), model.LocalArchiveSummary);
            Assert.Contains(GogArchiveStrings.Get("Integrity.Confirmed", ""), NativeContent(model));
            Assert.False(installerOpens.HasActivity());

            var preceding = await savedChecks.ReadAsync(target, default);
            var content = Assert.Single(preceding.Shards.SelectMany(shard => shard.Content));
            // Change the data after the first result and keep the original overview window open.
            File.WriteAllText(old, "edited original");
            File.Delete(bin);
            using var afterOpens = new GogArchiveManifestTests.OpenMonitor([old, exe, dlc, unknown, fresh]);
            var current = model.InstallerPresence;
            Assert.Contains(current["11"], set => set.Platform == GogInstallPlatform.Windows && set.State == GogArchivePresenceState.Complete);
            var second = await workflow.CheckUpdatesAsync(new InlineProgress<DownloadUpdateProgress>(phases.Enqueue), default);
            Assert.Empty(second.Games);
            var (secondLocal, currentOffers) = await CheckArchiveSeparately();
            Assert.Contains(secondLocal.Findings, item => item.Kind == GogArchiveLocalFindingKind.MissingInstaller && item.Path == "Game/setup-1.bin");
            Assert.Contains(secondLocal.Findings, item => item.Kind == GogArchiveLocalFindingKind.ChangedInstaller && item.Path == "Game/old.sh");
            await model.ApplyUpdateSearchAsync(setup.Settings, currentOffers.Overview, currentOffers, health.ArchiveChecks, default);
            Assert.Contains(model.InstallerPresence["11"], set => set.Platform == GogInstallPlatform.Windows && set.State == GogArchivePresenceState.Incomplete);
            Assert.Contains(GogArchiveStrings.Get("Integrity.Confirmed", ""), NativeContent(model));

            var loaded = await new GogArchiveCheckStore(root.RootPath).ReadAsync(target, default);
            Assert.Equal(content.AttemptedAt, Assert.Single(loaded.Shards.SelectMany(shard => shard.Content)).AttemptedAt);
            Assert.Equal(secondLocal.CheckedAt, loaded.Local!.CompletedAt);
            Assert.True(loaded.Shards.SelectMany(shard => shard.Offers).Any());
            using var restarted = ArchiveModel(api, setup.Settings, new(), null);
            await restarted.LoadAssignments.ExecuteAsync(null);
            Assert.Equal(model.LocalArchiveSummary, restarted.LocalArchiveSummary);
            Assert.Equal(model.LocalArchiveDetails, restarted.LocalArchiveDetails);
            Assert.Equal(NativeContent(model), NativeContent(restarted));
            Assert.False(afterOpens.HasActivity());
        });

        async Task<(GogArchiveLocalCheck Local, GogArchiveOfferSnapshot Offers)> CheckArchiveSeparately()
        {
            var local = await health.CheckArchiveAsync(setup.Settings, default);
            var overview = local.Overview!;
            var comparison = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview);
            return (local, new(setup.Settings, overview, comparison));
        }

        string NativeContent(GogArchiveInventoryViewModel model) =>
            model.OverviewProducts.Single(row => row.Id == "11").InstallerSets
                .Single(set => set.Receipt?.GenerationId == native.GenerationId).ContentCheck;
    }

    [Fact]
    public async Task ASecondWaiterSharesTheLocalScanAndKeepsItRunningWhenTheFirstCancels()
    {
        using var root = new TemporaryDirectory();
        var settings = GogArchiveManifestTests.Confirm(root);
        var store = new GogArchiveCheckStore(root.RootPath);
        var health = new LibraryHealthService(root.RootPath, root.GetPath("Library"), store);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var events = new ConcurrentQueue<GogArchiveLocalStatus>();
        health.ArchiveChecked += () => events.Enqueue(health.LastArchiveCheck!.Status);
        var first = health.CheckArchiveAsync(settings, cancel.Token, new InlineProgress<GogArchiveLocalProgress>(value =>
        {
            if (!value.CheckingFiles || value.Directories != 0)
                return;
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = health.CheckArchiveAsync(settings, default);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            Assert.False(second.IsCompleted);
            release.Set();
            Assert.Equal(GogArchiveLocalStatus.Complete, (await second.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            Assert.Equal([GogArchiveLocalStatus.Running, GogArchiveLocalStatus.Complete], events.ToArray());
            Assert.Equal(GogArchiveLocalStatus.Complete, (await store.ReadAsync(GogArchiveTarget.Capture(settings), default)).Local!.Status);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task ALocalReadProblemDoesNotDiscardSuccessfulGogOffers()
    {
        using var root = new TemporaryDirectory();
        var checks = new GogArchiveCheckStore(root.RootPath);
        using var api = new Api(["11"], ["11"], checkStore: checks);
        api.AddProduct("11", "Game", []);
        root.CreateDirectory("archive", "Game");
        root.CreateDirectory("archive", "Unassigned");
        var external = root.CreateFile("outside.sh", "keep");
        File.CreateSymbolicLink(root.GetPath("archive/Unassigned/setup.sh"), external);
        var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
        var health = new LibraryHealthService(root.RootPath, root.GetPath("Library"), checks);
        var workflow = Workflow(api, setup.Settings, health);
        using var opened = new GogArchiveManifestTests.OpenMonitor([external]);
        await OnUi(async () =>
        {
            var result = await workflow.CheckUpdatesAsync(new InlineProgress<DownloadUpdateProgress>(_ => { }), default);
            Assert.Empty(result.Games);
            var report = await health.CheckArchiveAsync(setup.Settings, default);
            var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
            var comparison = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview);
            Assert.Equal(GogArchiveLocalStatus.Partial, report.Status);
            Assert.Contains(report.Findings, finding => finding.Path == "Unassigned/setup.sh" &&
                finding.Kind == GogArchiveLocalFindingKind.Unreadable);
            Assert.Equal(GogArchiveComparisonStatus.Complete, comparison.Status);
            var stored = await checks.ReadAsync(GogArchiveTarget.Capture(setup.Settings), default);
            Assert.Equal(GogArchiveLocalStatus.Partial, stored.Local!.Status);
            Assert.Contains(stored.Shards.SelectMany(shard => shard.Offers), offer => offer.ProductId == "11");
            Assert.False(opened.HasActivity());
        });
    }

    [Fact]
    public async Task CancellingArchiveSearchKeepsCompletedProductAndUnexaminedProductsAreNotRecorded()
    {
        using var root = new TemporaryDirectory();
        var checks = new GogArchiveCheckStore(root.RootPath);
        using var api = new Api(["11", "22"], ["11", "22"], checkStore: checks);
        api.AddProduct("11", "Game", [], api.Group("linux", "en", "one", "1", api.Part("setup.sh", "first")));
        api.AddProduct("22", "Other", [], api.Group("linux", "en", "two", "1", api.Part("setup.sh", "second")));
        root.CreateFile("archive/Game/setup.sh", "first");
        root.CreateFile("archive/Other/setup.sh", "second");
        var setup = await Prepare(root, api, new("11", "Game", "Game"), new("22", "Other", "Other"));
        Assert.Equal(2, (await Adopt(api, setup)).Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.Inventory.CompareArchiveAsync(
            setup.Store, setup.Settings, overview, ct: cancellation.Token,
            updateScope: new HashSet<string> { "11", "22" }, productCompared: _ =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            }));
        var saved = await checks.ReadAsync(GogArchiveTarget.Capture(setup.Settings), default);
        Assert.Equal("11", Assert.Single(saved.Shards.SelectMany(shard => shard.Offers)).ProductId);
        var restarted = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview);
        Assert.Equal(GogArchiveComparisonStatus.Complete, restarted.Status);
    }

    [Fact]
    public async Task PrivateMount_ChangedArchiveDuringLocalStageDoesNotPublishFreshResultsForTheReplacement()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        var mount = root.CreateDirectory("archive");
        var original = root.CreateDirectory("disk");
        var foreign = root.CreateDirectory("foreign");
        GogArchiveManifestTests.MountCommand("mount", "--bind", original, mount);
        try
        {
            var checks = new GogArchiveCheckStore(root.RootPath);
            using var api = new Api(["11"], ["11"], checkStore: checks);
            api.AddProduct("11", "Game", []);
            root.CreateFile("archive/Game/setup.sh", "first");
            var setup = await Prepare(root, api, new GogArchiveAssignment("11", "Game", "Game"));
            var health = new LibraryHealthService(root.RootPath, root.GetPath("Library"), checks);
            var workflow = Workflow(api, setup.Settings, health);
            var requests = api.MetadataRequests;
            using var installerOpens = new GogArchiveManifestTests.OpenMonitor([root.GetPath("archive/Game/setup.sh")]);
            var remounted = false;
            await OnUi(async () =>
            {
                var result = await health.CheckArchiveAsync(setup.Settings, default, new InlineProgress<GogArchiveLocalProgress>(value =>
                {
                    if (!value.CheckingFiles || remounted)
                        return;
                    GogArchiveManifestTests.MountCommand("umount", "-l", mount);
                    GogArchiveManifestTests.MountCommand("mount", "--bind", foreign, mount);
                    remounted = true;
                }));
                Assert.True(remounted);
                Assert.Contains(result.Status, new[] { GogArchiveLocalStatus.Changed, GogArchiveLocalStatus.Unavailable });
                Assert.Equal(requests, api.MetadataRequests);
                Assert.False(installerOpens.HasActivity());
                Assert.Null((await checks.ReadAsync(GogArchiveTarget.Capture(setup.Settings), default)).Local!.Observation);
                Assert.Empty(Directory.GetFileSystemEntries(foreign));
            });
        }
        finally { GogArchiveManifestTests.MountCommand("umount", mount); }
    }

    private static GogArchiveInventoryViewModel ArchiveModel(Api api, DownloadSettings settings, GogArchiveManifestStore store,
        LibraryHealthService? health) =>
        new(api.Inventory, () => settings, () => Task.FromResult<string?>(null), _ => Task.FromResult(false), store, libraryHealth: health);

    private static DesktopDownloadWorkflow Workflow(Api api, DownloadSettings settings, LibraryHealthService health)
    {
        var workspace = new DesktopStoreWorkspace(new() { Downloads = settings },
            () => null, () => null, () => [], () => false, () => false, _ => { }, _ => null, _ => null,
            () => Task.FromResult(true), () => { }, () => { }, () => { }, _ => Task.CompletedTask, (_, _) => Task.CompletedTask);
        return new(workspace, null!, null!, null!, null!, new RecordingErrorService(), api.Inventory, health);
    }

    private static Task OnUi(Func<Task> action)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        return UiThreadHelper.InvokeAsync(action).WaitAsync(TimeSpan.FromSeconds(20));
    }
}
