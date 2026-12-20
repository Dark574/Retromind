using System.Diagnostics;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private static async Task<GogArchiveInstallerReference> BindUnverified(Fixture fixture,
        GogArchiveAssignment assignment, string name, bool present = true)
    {
        var entry = new GogArchiveInstallerReference(assignment.RelativePath, name);
        var path = Path.Combine(fixture.Archive, entry.Directory, entry.FileName);
        if (present) File.WriteAllText(path, "unverified installer");
        var set = new GogArchiveLocalInstallerSet(entry, [name], LinuxFileSystemHelper.ReadEntryIdentity(path));
        var result = await fixture.Store.AddImportAssignmentsAsync(fixture.Settings, await fixture.Store.LoadAsync(fixture.Settings),
            [new(assignment with { InstallerSets = [], DirectoryWide = false },
                LinuxFileSystemHelper.ReadEntryIdentity(Path.GetDirectoryName(path)!), set)], () => true, default);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, result.Status);
        return entry;
    }

    [Fact]
    public async Task CurrentRemoval_HandOfFateUsesOneConfirmationWithoutReceiptOrNetwork()
    {
        using var f = new Fixture(enableCleanup: false, recordChecks: true);
        const string product = "1819469826";
        const string name = "hand_of_fate_2_1_9_10_86498.sh";
        f.Root.CreateDirectory("Archive/Hand of Fate II");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings, await f.Store.LoadAsync(f.Settings),
            new(product, "Hand of Fate 2", "Hand of Fate II"))).Status);
        var current = await f.Publish(product, "1.9.11", "current installer", platform: GogInstallPlatform.Linux,
            installerFileName: "hand_of_fate_2_1_9_11_90000.sh");
        var reference = await BindUnverified(f, current.Assignment, name);
        var path = Path.Combine(f.Archive, reference.Directory, reference.FileName);
        // A sparse file reproduces the displayed logical size without reading 3.88 GiB.
        using (var stream = File.OpenWrite(path)) stream.SetLength(4_166_118_277);
        var dlcs = new List<GogArchivePackageReceipt>();
        for (var i = 0; i < 3; i++)
            dlcs.Add(await f.Publish($"18194698{40 + i}", "1.9.5", $"DLC {i}", platform: GogInstallPlatform.Linux,
                parent: product, installerFileName: $"dlc_{i}.sh"));
        var installed = f.Root.CreateFile("Games/Hand of Fate 2/game", "installed game");
        var retained = dlcs.Append(current).SelectMany(r => PartPaths(f, r)).ToArray();
        using var opens = new GogArchiveManifestTests.OpenMonitor(retained.Append(path));
        var prompts = new List<GogArchiveInventoryViewModel.RemovalPrompt>();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        using (var vm = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException("Second confirmation"), f.Store, removalQueue: q.Manager,
            confirmDeletion: prompt => { prompts.Add(prompt); return Task.FromResult(true); }))
        {
            await vm.LoadAssignments.ExecuteAsync(null);
            vm.TitleSearch = "Hand of Fate";
            vm.SelectedOverviewGeneration = Assert.Single(vm.SelectedInstallerSets, row => row.Reference == reference);
            Assert.Null(vm.SelectedOverviewGeneration.Receipt);
            await vm.RemovalReady;
            Assert.True(vm.ShowsInstallerRemoval);
            Assert.True(vm.RemoveReviewedInstaller.CanExecute(null), vm.RemovalHint);
            await vm.RemoveReviewedInstaller.ExecuteAsync(null);
            await vm.RemovalReady;
            var prompt = Assert.Single(prompts);
            Assert.Contains("1.9.10", prompt.Message);
            Assert.Contains("3.88 GiB", prompt.Message.Replace(',', '.'));
            Assert.Contains(name, Assert.Single(prompt.Files));
            Assert.False(File.Exists(path), vm.CleanupNotice + " / " + vm.RemovalHint);
            Assert.All(retained, file => Assert.True(File.Exists(file)));
            Assert.DoesNotContain(vm.SelectedInstallerSets, row => row.Reference == reference);
        }
        Assert.Empty(api.RequestPaths);
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
        Assert.Equal("installed game", File.ReadAllText(installed));
        var fresh = new GogArchiveManifestStore();
        var overview = await fresh.LoadOverviewAsync(f.Settings);
        Assert.Equal(4, overview.Receipts.Count);
        Assert.Empty(overview.Issues);
        Assert.DoesNotContain(reference, overview.Manifest.Assignments.Single(a => a.ProductId == product).BoundInstallers);
        Assert.Empty(fresh.CheckLocalInventory(f.Settings, default).Findings);
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
    }

    [Theory]
    [InlineData("present")]
    [InlineData("missing-entry")]
    [InlineData("missing-all")]
    [InlineData("replaced")]
    public async Task CurrentRemoval_UnregisteredPartialSetsUseOnlyExplicitScope(string scenario)
    {
        using var f = new Fixture(enableCleanup: false);
        var current = await f.Publish("11", "2", "existing", installerFileName: "other.exe");
        var reference = await BindUnverified(f, current.Assignment, "old.exe");
        var path = Path.Combine(f.Archive, reference.Directory, reference.FileName);
        var part = f.Root.CreateFile($"Archive/{reference.Directory}/old-2.bin", "part with numbering gap");
        var unrelated = f.Root.CreateFile($"Archive/{reference.Directory}/oldish-1.bin", "unrelated");
        if (scenario is "missing-entry" or "missing-all") File.Delete(path);
        if (scenario == "missing-all") File.Delete(part);
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var index = new GogArchiveManifestStore.RemovalIndex(await ReadRemovalOverview(f));
        var key = new GogRemovalBinding("11", reference).Key;
        var plan = index.Prepare(f.Settings, "11", key, q.Manager.GetManualArchiveUse);
        Assert.True(plan.CanPlan, plan.Block.ToString());
        Assert.Equal(scenario == "missing-all", plan.RegistrationOnly);
        if (scenario == "replaced")
        {
            File.Move(path, path + ".previous");
            File.WriteAllText(path, "new current selection");
            Assert.Equal(StaleMetadata, await index.RemoveAsync(f.Store, f.Settings, plan, q.Manager, () => true));
            Assert.True(File.Exists(path));
            plan = index.Prepare(f.Settings, "11", key, q.Manager.GetManualArchiveUse);
        }
        Assert.Equal(None, await index.RemoveAsync(f.Store, f.Settings, plan, q.Manager, () => true));
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(part));
        Assert.True(File.Exists(unrelated));
        Assert.All(PartPaths(f, current), p => Assert.True(File.Exists(p)));
        Assert.DoesNotContain(reference, (await f.Store.LoadAsync(f.Settings)).Assignments.Single().BoundInstallers);
    }

    [Theory]
    [InlineData("RemovalMove")]
    [InlineData("RemovalMoved")]
    [InlineData("RemovalRemoved")]
    [InlineData("RemovalMetadata")]
    public async Task CurrentRemoval_UnregisteredJournalSurvivesProcessExit(string checkpoint)
    {
        using var f = new Fixture(enableCleanup: false);
        var current = await f.Publish("11", "2", "current", platform: GogInstallPlatform.Linux);
        var reference = await BindUnverified(f, current.Assignment, "unverified.sh");
        var key = new GogRemovalBinding("11", reference).Key;
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(f.Settings));
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
            f.Root.RootPath, "manual-removal", key, checkpoint }) info.ArgumentList.Add(arg);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(info, TimeSpan.FromSeconds(60));
        Assert.True(code == 73, stdout + stderr);
        Assert.Equal(GogArchiveManifestStatus.UnsupportedVersion, (await f.Store.LoadAsync(f.Settings)).Status);
        var store = new GogArchiveManifestStore();
        var index = new GogArchiveManifestStore.RemovalIndex((await store.InventoryAsync(f.Settings, default)).Overview);
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var plan = index.Prepare(f.Settings, "11", key, q.Manager.GetManualArchiveUse);
        Assert.True(plan.CanPlan, plan.Block.ToString());
        Assert.Equal(None, await index.RemoveAsync(store, f.Settings, plan, q.Manager, () => true));
        Assert.False(File.Exists(Path.Combine(f.Archive, reference.Directory, reference.FileName)));
        Assert.True(File.Exists(f.PartPath(current)));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        Assert.DoesNotContain(reference, (await store.LoadAsync(f.Settings)).Assignments.Single().BoundInstallers);
    }
    [Fact]
    public async Task CurrentRemoval_DamagedDigestRetiresOnlyClearlyBoundPackage()
    {
        using var f = new Fixture(enableCleanup: false);
        var old = await f.Publish("11", "1", "previous", platform: GogInstallPlatform.Linux, historicalReceipt: true);
        var current = await f.Publish("11", "2", "new", platform: GogInstallPlatform.Linux, installerFileName: "new.sh", group: "independent-group");
        var reference = new GogArchiveInstallerReference(old.SourceDirectory, old.Files[0].RelativePath);
        if (!(await f.Store.LoadAsync(f.Settings)).Assignments.Single().BoundInstallers.Contains(reference))
            await BindUnverified(f, old.Assignment, reference.FileName, present: false);
        // Preserve the actual manifest registration while making just the historical digest invalid.
        EditReceipt(f, old, json => json["files"]!.AsArray()[0]!["sha256"] = "invalid digest");
        var preview = await f.Store.InventoryAsync(f.Settings, default);
        Assert.DoesNotContain(preview.Overview.Receipts, item => item.GenerationId == old.GenerationId);
        Assert.Contains(preview.Overview.Issues, issue => issue.Problem == GogArchiveReceiptProblem.Conflicting);
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var index = new GogArchiveManifestStore.RemovalIndex(preview);
        var plan = index.Prepare(f.Settings, "11", new GogRemovalBinding("11", reference).Key, q.Manager.GetManualArchiveUse);
        Assert.True(plan.CanPlan, plan.Block.ToString());
        using var opens = new GogArchiveManifestTests.OpenMonitor([f.PartPath(old), f.PartPath(current)]);
        Assert.Equal(None, await index.RemoveAsync(f.Store, f.Settings, plan, q.Manager, () => true));
        Assert.False(File.Exists(f.PartPath(old)));
        Assert.False(File.Exists(ReceiptPath(f, old)));
        Assert.True(File.Exists(f.PartPath(current)));
        Assert.Empty((await f.Store.LoadOverviewAsync(f.Settings)).Issues);
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
    }

    [Fact]
    public async Task CurrentRemoval_MissingAssignedDirectoryCanRetireAnExplicitBinding()
    {
        using var f = new Fixture(enableCleanup: false);
        var oldDirectory = f.Root.CreateDirectory("Archive/FormerFolder");
        var reference = new GogArchiveInstallerReference("FormerFolder", "setup.sh");
        File.WriteAllText(Path.Combine(oldDirectory, reference.FileName), "previous");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings, await f.Store.LoadAsync(f.Settings),
            new("11", "Missing", reference.Directory, InstallerSets: [reference]))).Status);
        File.Delete(Path.Combine(oldDirectory, reference.FileName));
        Directory.Delete(oldDirectory);
        var index = new GogArchiveManifestStore.RemovalIndex(await f.Store.InventoryAsync(f.Settings, default));
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var plan = index.Prepare(f.Settings, "11", new GogRemovalBinding("11", reference).Key, q.Manager.GetManualArchiveUse);
        Assert.True(plan.RegistrationOnly, plan.Block.ToString());
        Assert.Equal(None, await index.RemoveAsync(f.Store, f.Settings, plan, q.Manager, () => true));
        Assert.Empty((await f.Store.LoadAsync(f.Settings)).Assignments);
        Assert.False(Directory.Exists(oldDirectory));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentRemoval_AdministrativeAcknowledgementIsRetiredDurably(bool persistenceFailure)
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1", "previous");
        var selected = await f.Publish("11", "2", "next", [old], installerFileName: "second.exe");
        var unrelatedOld = await f.Publish("22", "1", "other previous");
        var unrelated = await f.Publish("22", "2", "other next", [unrelatedOld], installerFileName: "second.exe");
        var completion = Completion(f.Settings, selected, old);
        var otherCompletion = Completion(f.Settings, unrelated, unrelatedOld);
        var path = f.Root.GetPath("queue", "queue.json");
        using (var state = new DownloadQueueStore(path))
        {
            state.Load();
            state.Save([], true, [completion, otherCompletion]);
        }
        await using (var queue = new RemovalQueue(f.Root.RootPath, f.Settings))
        {
            var index = new GogArchiveManifestStore.RemovalIndex(await ReadRemovalOverview(f));
            var plan = index.Prepare(f.Settings, "11", selected.GenerationId, queue.Manager.GetManualArchiveUse);
            Assert.True(plan.CanPlan, plan.Block.ToString());
            Assert.Equal(ArchiveUse.None, queue.Manager.GetArchiveUse(plan.Key));
            if (persistenceFailure)
            {
                File.Move(path, path + ".saved");
                Directory.CreateDirectory(path);
            }
            try
            {
                Assert.Equal(persistenceFailure ? StorageFailure : None,
                    await index.RemoveAsync(f.Store, f.Settings, plan, queue.Manager, () => true));
                Assert.All(PartPaths(f, selected), file => Assert.False(File.Exists(file)));
                if (persistenceFailure)
                    Assert.NotNull((await f.Store.InventoryAsync(f.Settings, default)).Overview.Manifest.Document?.Removal);
            }
            finally
            {
                if (persistenceFailure)
                {
                    Directory.Delete(path);
                    File.Move(path + ".saved", path);
                }
            }
        }
        if (persistenceFailure)
        {
            await using var queue = new RemovalQueue(f.Root.RootPath, f.Settings);
            var index = new GogArchiveManifestStore.RemovalIndex(await f.Store.InventoryAsync(f.Settings, default));
            var plan = index.Prepare(f.Settings, "11", selected.GenerationId, queue.Manager.GetManualArchiveUse);
            Assert.True(plan.MetadataOnly, plan.Block.ToString());
            Assert.Equal(None, await index.RemoveAsync(f.Store, f.Settings, plan, queue.Manager, () => true));
        }
        using var reopened = new DownloadQueueStore(path);
        var retained = Assert.Single(reopened.Load().PendingArchiveJobs!);
        Assert.Equal(JsonSerializer.Serialize(otherCompletion), JsonSerializer.Serialize(retained));
        Assert.All(PartPaths(f, old).Concat(PartPaths(f, unrelated)), file => Assert.True(File.Exists(file)));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        Assert.DoesNotContain((await f.Store.LoadOverviewAsync(f.Settings)).Receipts, r => r.GenerationId == selected.GenerationId);
    }

}
