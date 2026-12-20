using System.Diagnostics;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.Tests.Services.Stores.Gog;

internal sealed class RemovalQueue : IAsyncDisposable
{
    internal DownloadManagerService Manager { get; }

    internal RemovalQueue(string root, DownloadSettings settings)
    {
        Manager = new(Path.Combine(root, "queue", "queue.json"), new RecordingErrorService(), TimeProvider.System);
        Manager.Start(settings, (_, _) => throw new InvalidOperationException("Unexpected download"));
    }

    public async ValueTask DisposeAsync()
    {
        await Manager.StopAsync();
        Manager.Release();
    }
}

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removal_DiplomacyCancelDeleteReopenAndDeleteLast(bool older)
    {
        using var f = new Fixture(enableCleanup: false, recordChecks: true);
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var pair = await Diplomacy(f, true);
        var first = older ? pair.Old : pair.Next;
        var last = older ? pair.Next : pair.Old;
        var target = GogArchiveTarget.Capture(f.Settings);
        var overview = await ReadRemovalOverview(f);
        var id = first.Assignment.ProductId;
        f.Checks.RecordOffers(target, overview.CheckBinding!, "test-account",
            [new(id, pair.Old.Platform, "en", pair.Old.GroupId, pair.Old.VersionLabel, pair.Old.PackageRevision, "basis",
                [pair.Old.GenerationId], pair.Old.GenerationId, GogArchiveUpdateStatus.Current, pair.Old.VerifiedUtc, pair.Old.VerifiedUtc)]);
        var all = PartPaths(f, first).Concat(PartPaths(f, last)).ToArray();
        using var opens = new GogArchiveManifestTests.OpenMonitor(all);
        var survivor = File.ReadAllBytes(ReceiptPath(f, last));
        var prompts = new List<GogArchiveInventoryViewModel.RemovalPrompt>();
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        using (var vm = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
            _ => throw new Exception("Unexpected confirmation"), f.Store, removalQueue: q.Manager,
            confirmDeletion: prompt => { prompts.Add(prompt); return Task.FromResult(prompts.Count == 2); }))
        {
            await vm.LoadAssignments.ExecuteAsync(null);
            vm.TitleSearch = "Diplomacy";
            vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(r => r.Key == first.GenerationId);
            await vm.RemovalReady;
            Assert.True(vm.ShowsInstallerRemoval);
            Assert.True(vm.RemoveReviewedInstaller.CanExecute(null), vm.RemovalHint);
            using (var writes = new GogArchiveManifestTests.OpenMonitor(Directory.EnumerateFileSystemEntries(
                f.Archive, "*", SearchOption.AllDirectories).Append(f.Archive), writesOnly: true))
            {
                await vm.RemoveReviewedInstaller.ExecuteAsync(null);
                await vm.RemovalReady;
                Assert.False(writes.HasActivity());
                Assert.All(all, p => Assert.True(File.Exists(p)));
            }
            var prompt = Assert.Single(prompts);
            Assert.Contains(first.VersionLabel!, prompt.Message);
            Assert.Contains(older ? "9.12 GiB" : "9.41 GiB", prompt.Message.Replace(',', '.'));
            Assert.Equal(4, prompt.Files.Length);
            Assert.All(first.Files, p => Assert.Contains(prompt.Files, file => file.StartsWith(p.RelativePath, StringComparison.Ordinal)));
            await vm.RemoveReviewedInstaller.ExecuteAsync(null);
            await vm.RemovalReady;
            Assert.Equal(2, prompts.Count);
            Assert.True(!File.Exists(ReceiptPath(f, first)), vm.CleanupNotice + " " + vm.RemovalHint);
            Assert.Equal("Diplomacy", vm.TitleSearch);
            Assert.Equal(last.GenerationId, Assert.Single(vm.SelectedInstallerSets).Key);
            Assert.Equal(last.GenerationId, vm.SelectedOverviewGeneration?.Key);
        }
        Assert.Equal(survivor, File.ReadAllBytes(ReceiptPath(f, last)));
        Assert.All(PartPaths(f, first), path => Assert.False(File.Exists(path)));
        Assert.All(PartPaths(f, last), path => Assert.True(File.Exists(path)));
        var fresh = new GogArchiveManifestStore();
        var reopened = await fresh.LoadOverviewAsync(f.Settings);
        Assert.Empty(reopened.Issues);
        Assert.Equal(last.GenerationId, Assert.Single(reopened.Receipts).GenerationId);
        Assert.Single(Assert.Single(reopened.Manifest.Assignments).BoundInstallers);
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        var index = new GogArchiveManifestStore.RemovalIndex(reopened);
        var plan = index.Prepare(f.Settings, id, last.GenerationId, q.Manager.GetArchiveUse);
        Assert.Equal(older ? 10_100_790_437L : 9_792_739_577L, plan.ExpectedBytes);
        Assert.Contains(Resources.GogArchiveStrings.Get("Delete.Last", ""), GogArchiveInventoryViewModel.DescribeRemoval(plan, reopened).Message);
        Assert.Equal(None, await index.RemoveAsync(fresh, f.Settings, plan, q.Manager, () => true));
        Assert.Empty((await ReadRemovalOverview(f)).Manifest.Assignments);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(f.Archive, last.SourceDirectory)));
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
        Assert.Empty(api.RequestPaths);
    }

    private static async Task<ArchiveRemovalBlock> Delete(Fixture f, GogArchivePackageReceipt receipt,
        GogArchiveManifestStore? store = null)
    {
        await using var queue = new RemovalQueue(f.Root.RootPath, f.Settings);
        store ??= f.Store;
        var preview = await store.InventoryAsync(f.Settings, default);
        var index = new GogArchiveManifestStore.RemovalIndex(preview);
        var plan = index.Prepare(f.Settings, receipt.Assignment.ProductId, receipt.GenerationId, queue.Manager.GetManualArchiveUse);
        if (!plan.CanPlan) return plan.Block;
        return await index.RemoveAsync(store, f.Settings, plan, queue.Manager, () => true);
    }

    [Theory]
    [InlineData("RemovalMove")]
    [InlineData("RemovalMoved")]
    [InlineData("RemovalCaptured")]
    [InlineData("RemovalPrepared")]
    [InlineData("RemovalUnlink")]
    [InlineData("RemovalUnlinked")]
    [InlineData("RemovalRemoved")]
    [InlineData("RemovalMetadata")]
    [InlineData("RemovalReceipt")]
    public async Task Removal_InterruptedProcessRequiresNewDecisionForRemainingFiles(string step)
    {
        using var f = new Fixture(enableCleanup: false);
        var (old, next) = await Diplomacy(f, false);
        using var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, old).Concat(PartPaths(f, next)));
        await InterruptRemoval(f, old, step);
        Assert.Equal(GogArchiveManifestStatus.UnsupportedVersion, (await f.Store.LoadAsync(f.Settings)).Status);
        var store = new GogArchiveManifestStore();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        await using var queue = new RemovalQueue(f.Root.RootPath, f.Settings);
        var prompts = 0;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
            _ => throw new Exception(), store, removalQueue: queue.Manager, confirmDeletion: prompt =>
            {
                prompts++;
                if (step == "RemovalUnlinked")
                {
                    Assert.Equal(Resources.GogArchiveStrings.Get("Delete.ReturnConfirm", ""), prompt.Confirm);
                    Assert.Equal(3, prompt.Files.Length);
                    return Task.FromResult(true);
                }
                Assert.Equal(step == "RemovalRemoved" ? 3 : 4, prompt.Files.Count(s =>
                    s.Contains(Resources.GogArchiveStrings.Get("Delete.Remove", ""))));
                return Task.FromResult(true);
            });
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(r => r.Key == old.GenerationId);
        await vm.RemovalReady;
        Assert.Equal(0, prompts);
        if (step == "RemovalUnlinked")
        {
            Assert.False(vm.RemoveReviewedInstaller.CanExecute(null));
            Assert.Contains(".retromind-removal-", vm.RemovalHint);
            Assert.True(vm.RetryCleanup.CanExecute(null));
            await vm.RetryCleanup.ExecuteAsync(null);
            Assert.Equal(1, prompts);
            Assert.Equal(3, PartPaths(f, old).Count(File.Exists));
            Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
            Assert.True(File.Exists(ReceiptPath(f, old)));
            Assert.Equal(2, (await ReadRemovalOverview(f)).Receipts.Count);
            Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
            return;
        }
        Assert.True(vm.RemoveReviewedInstaller.CanExecute(null), vm.RemovalHint);
        await vm.RemoveReviewedInstaller.ExecuteAsync(null);
        Assert.Equal(step is "RemovalMetadata" or "RemovalReceipt" ? 0 : 1, prompts);
        Assert.True(!File.Exists(ReceiptPath(f, old)), vm.CleanupNotice + " " + vm.RemovalHint);
        Assert.Equal(next.GenerationId, Assert.Single((await ReadRemovalOverview(f)).Receipts).GenerationId);
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
    }

    private static async Task InterruptRemoval(Fixture f, GogArchivePackageReceipt receipt, string step, int expectedExit = 73)
    {
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(f.Settings));
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
            f.Root.RootPath, "manual-removal", receipt.GenerationId, step }) info.ArgumentList.Add(argument);
        using var child = Process.Start(info)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(child.ExitCode == expectedExit, $"{step} {child.ExitCode} " + await stdout + await stderr);
    }

    private static async Task<int> RunRemovalProbe(string root, DownloadSettings selection, string generation, string step)
    {
        await using var queue = new RemovalQueue(root, selection);
        var store = new GogArchiveManifestStore((eventName, file) =>
        {
            if (eventName.ToString() == step || eventName + "|" + file == step) Environment.Exit(73);
        });
        var overview = step == "finish" ? (await store.InventoryAsync(selection, default)).Overview :
            await store.LoadOverviewAsync(selection);
        var receipt = overview.Receipts.SingleOrDefault(r => r.GenerationId == generation);
        var index = new GogArchiveManifestStore.RemovalIndex(overview);
        var product = receipt?.Assignment.ProductId ?? generation.Split('/')[0];
        var plan = index.Prepare(selection, product, generation, queue.Manager.GetManualArchiveUse);
        var result = await index.RemoveAsync(store, selection, plan, queue.Manager, () => true);
        Console.Error.WriteLine(result);
        return step == "finish" && result == None ? 0 : 2;
    }

    [Fact]
    public async Task Removal_ConfirmingStaleSizesDoesNotAuthorizeTheNewScope()
    {
        using var f = new Fixture(enableCleanup: false);
        var (old, next) = await Diplomacy(f, false);
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var preview = await f.Store.InventoryAsync(f.Settings, default);
        var index = new GogArchiveManifestStore.RemovalIndex(preview);
        var confirmed = index.Prepare(f.Settings, old.Assignment.ProductId, old.GenerationId, q.Manager.GetArchiveUse);
        Assert.True(confirmed.CanPlan);
        File.AppendAllText(f.PartPath(old), "more");
        using var monitor = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, old).Concat(PartPaths(f, next)));
        Assert.Equal(StaleMetadata, await index.RemoveAsync(f.Store, f.Settings, confirmed, q.Manager, () => true));
        Assert.All(PartPaths(f, old), p => Assert.True(File.Exists(p)));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        var updated = index.Prepare(f.Settings, old.Assignment.ProductId, old.GenerationId, q.Manager.GetArchiveUse);
        Assert.Equal(confirmed.ExpectedBytes + 4, updated.ExpectedBytes);
        Assert.Equal(None, await index.RemoveAsync(f.Store, f.Settings, updated, q.Manager, () => true));
        Assert.All(monitor.CountOpens(), file => Assert.Equal(0, file.Value));
    }

    [Fact]
    public async Task Removal_RestartNeverDeletesAReoccupiedOriginalName()
    {
        using var f = new Fixture(enableCleanup: false);
        var (old, next) = await Diplomacy(f, false);
        await InterruptRemoval(f, old, "RemovalRemoved");
        var preview = await f.Store.InventoryAsync(f.Settings, default);
        var journal = preview.Overview.Manifest.Document!.Removal!;
        var removed = Assert.Single(journal.Progress.Parts, p => p.State == RemovalStep.Removed);
        var path = Path.Combine(f.Archive, old.SourceDirectory, removed.Name);
        File.WriteAllText(path, "new owner");
        Assert.Equal(Uncertain, await Delete(f, old));
        Assert.Equal("new owner", File.ReadAllText(path));
        Assert.True(File.Exists(ReceiptPath(f, old)));
        Assert.All(PartPaths(f, next), p => Assert.True(File.Exists(p)));
        Assert.Equal(3, Directory.GetFiles(Path.Combine(f.Archive, journal.Progress.Folder)).Length);
        File.Move(path, path + ".kept");
        Assert.Equal(None, await Delete(f, old));
        Assert.Equal("new owner", File.ReadAllText(path + ".kept"));
    }

    [Theory]
    [InlineData("race")]
    [InlineData("occupied")]
    [InlineData("modified")]
    [InlineData("captured")]
    [InlineData("permission")]
    [InlineData("space")]
    [InlineData("sync")]
    [InlineData("before-unlink")]
    public async Task Removal_ConflictsNeverOverwriteOrDeleteForeignFiles(string scenario)
    {
        using var f = new Fixture(enableCleanup: false);
        var (old, next) = await Diplomacy(f, false);
        var path = Path.GetDirectoryName(f.PartPath(old))!;
        var moves = 0;
        var hit = false;
        string? foreign = null;
        var store = new GogArchiveManifestStore((step, name) =>
        {
            if (hit) return;
            if (step == GogArchiveManifestCheckpoint.RemovalMove && ++moves == 2 && scenario is "race" or "occupied")
            {
                hit = true;
                foreign = Path.Combine(path, name);
                File.Move(foreign, foreign + ".saved");
                File.WriteAllText(foreign, "foreign");
                if (scenario == "occupied")
                    File.WriteAllText(Path.Combine(Directory.GetDirectories(f.Archive, ".retromind-removal-*").Single(), name), "occupied");
            }
            if (step == GogArchiveManifestCheckpoint.RemovalPrepared && scenario == "modified" ||
                step == GogArchiveManifestCheckpoint.RemovalUnlink && scenario == "before-unlink")
            {
                hit = true;
                var directory = Directory.GetDirectories(f.Archive, ".retromind-removal-*").Single();
                File.AppendAllText(scenario == "modified" ? Directory.GetFiles(directory).First() :
                    Path.Combine(directory, name), "changed");
            }
            if (step == GogArchiveManifestCheckpoint.RemovalCaptured && scenario == "captured" ||
                step == GogArchiveManifestCheckpoint.BeforeFileSync && scenario == "space" ||
                step == GogArchiveManifestCheckpoint.BeforeDirectorySync && scenario == "sync")
            {
                hit = true;
                throw new IOException("injected ENOSPC or sync error", 28);
            }
            if (step == GogArchiveManifestCheckpoint.RemovalValidated && scenario == "permission")
            {
                hit = true;
                File.SetUnixFileMode(f.Archive, (UnixFileMode)320);
            }
        });
        try { Assert.NotEqual(None, await Delete(f, old, store)); }
        finally { File.SetUnixFileMode(f.Archive, (UnixFileMode)448); }
        Assert.True(hit);
        Assert.True(File.Exists(ReceiptPath(f, old)));
        Assert.All(PartPaths(f, next), p => Assert.True(File.Exists(p)));
        if (foreign != null)
        {
            Assert.Equal("foreign", File.ReadAllText(foreign));
            Assert.True(File.Exists(foreign + ".saved"));
        }
        if (scenario == "occupied")
            Assert.Equal("occupied", File.ReadAllText(Directory.GetFiles(f.Archive, Path.GetFileName(foreign!), SearchOption.AllDirectories)
                .Single(p => p != foreign)));
        if (scenario != "before-unlink")
            Assert.All(PartPaths(f, old), p => Assert.True(File.Exists(p)));
        if (scenario == "sync")
            Assert.Equal(None, await Delete(f, old));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removal_RetiresApprovalButNeverWithdrawsRevocation(bool revoked)
    {
        using var f = new Fixture();
        var original = await f.AdoptInPlace(explicitBinding: true);
        var set = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings));
        await f.Store.SaveOriginalsAsync(f.Settings, [new(set, GogOriginalDecisionKind.Approved, set.ProvenVariant)]);
        if (revoked)
            await f.Store.SaveOriginalsAsync(f.Settings,
                [new(Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings)), GogOriginalDecisionKind.Revoked)]);
        var path = Path.Combine(f.Archive, GogArchiveManifestStore.OriginalsFile);
        var before = File.ReadAllBytes(path);
        using var opens = new GogArchiveManifestTests.OpenMonitor([f.PartPath(original)]);
        File.SetUnixFileMode(f.PartPath(original), UnixFileMode.None);
        Assert.Equal(None, await Delete(f, original));
        Assert.False(File.Exists(f.PartPath(original)));
        Assert.False(File.Exists(ReceiptPath(f, original)));
        if (revoked) Assert.Equal(before, File.ReadAllBytes(path));
        else Assert.Equal((int)GogOriginalDecisionKind.Revoked, JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.GetProperty("entries")[0].GetProperty("kind").GetInt32());
        var preview = await f.Store.InventoryAsync(f.Settings, default);
        Assert.Empty(preview.Overview.Issues);
        Assert.Empty(preview.Overview.Receipts);
        Assert.All(preview.OriginalSets, set => Assert.False(set.Approved));
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
    }

    [Fact]
    public async Task Removal_DeletingAnUnapprovedTipCannotReactivateAnOlderCleanup()
    {
        using var f = new Fixture();
        var first = await f.Publish("11", "1", "first");
        var middle = await f.Publish("11", "2", "middle", [first], historicalReceipt: true);
        var last = await f.Publish("11", "3", "last", [middle], withCleanupConsent: false, historicalReceipt: true);
        Assert.False(Find(await f.Store.PreviewCleanupAsync(f.Settings), first).IsCandidate);
        Assert.Equal(None, await Delete(f, last));
        var after = await f.Store.PreviewCleanupAsync(f.Settings);
        Assert.False(Find(after, first).IsCandidate);
        Assert.Null(Find(after, middle).Previous.CleanupConsent);
        Assert.True(File.Exists(f.PartPath(middle)));
        Assert.True(File.Exists(f.PartPath(first)));
    }

    [Fact]
    public async Task Removal_DlcAndBaseRetireOnlyTheSelectedGeneration()
    {
        using var f = new Fixture(enableCleanup: false);
        var main = await f.Publish("11", "1.0", "base");
        var old = await f.Publish("12", "1.0", "addon", parent: "11");
        var next = await f.Publish("12", "2.0", "new", [old], parent: "11");
        var other = await f.Publish("13", "2.0", "another", parent: "11");
        var installed = f.Root.CreateFile("Games/Base/dlc.cfg", "installed");
        foreach (var target in new[] { old, main, next })
        {
            Assert.Equal(None, await Delete(f, target));
            Assert.False(File.Exists(ReceiptPath(f, target)));
            Assert.True(File.Exists(f.PartPath(other)));
            Assert.Equal("installed", File.ReadAllText(installed));
            if (target != next) Assert.True(File.Exists(f.PartPath(next)));
            if (target == old) Assert.True(File.Exists(f.PartPath(main)));
            Assert.Empty((await ReadRemovalOverview(f)).Issues);
        }
        Assert.Equal(other.GenerationId, Assert.Single((await ReadRemovalOverview(f)).Receipts).GenerationId);
    }

    [Fact]
    public async Task Removal_SelectionAndDoubleClickCannotReuseConfirmation()
    {
        using var f = new Fixture(enableCleanup: false);
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var (old, next) = await Diplomacy(f, false);
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompts = 0;
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
            _ => { prompts++; return confirmation.Task; }, f.Store, removalQueue: q.Manager);
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(r => r.Key == next.GenerationId);
        var previous = vm.RemovalReady;
        vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(r => r.Key == old.GenerationId);
        await Task.WhenAll(previous, vm.RemovalReady);
        var first = vm.RemoveReviewedInstaller.ExecuteAsync(null);
        Assert.False(vm.RemoveReviewedInstaller.CanExecute(null));
        await vm.RemoveReviewedInstaller.ExecuteAsync(null);
        vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(r => r.Key == next.GenerationId);
        confirmation.SetResult(true);
        await first;
        Assert.Equal(1, prompts);
        Assert.All(PartPaths(f, old).Concat(PartPaths(f, next)), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task Removal_ChangingSelectionAndInstallingWaitsForCancelledPreviews()
    {
        using var f = new Fixture(enableCleanup: false);
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var old = await f.Publish("11", "1.0", "#!/bin/sh\nexit 0\n", platform: GogInstallPlatform.Linux);
        var next = await f.Publish("11", "2.0", "#!/bin/sh\n# new\nexit 0\n", [old], GogInstallPlatform.Linux);
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var previews = new List<Task>();
        var installed = new List<string>();
        var errors = new List<string>();
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => f.Settings, () => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException("Unexpected confirmation"), f.Store, removalQueue: q.Manager,
            installLocal: source =>
            {
                Assert.All(previews, preview => Assert.True(preview.IsCompletedSuccessfully));
                installed.Add(source.Receipt.GenerationId);
                return Task.CompletedTask;
            }, showInstallError: error => { errors.Add(error); return Task.CompletedTask; });
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(r => r.Key == old.GenerationId);
        for (var index = 0; index < 12; index++)
        {
            vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(r => r.Key ==
                (index % 2 == 0 ? next.GenerationId : old.GenerationId));
            previews.Add(vm.RemovalReady);
        }
        Assert.True(vm.InstallSelectedArchive.CanExecute(null), vm.ArchiveInstallProblem);
        await vm.InstallSelectedArchive.ExecuteAsync(null);
        Assert.Empty(errors);
        Assert.Equal(old.GenerationId, Assert.Single(installed));
        await vm.RemovalReady;
        Assert.All(PartPaths(f, old).Concat(PartPaths(f, next)), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task PrivateMount_RemovalResumeRejectsCopiedArchiveAndAcceptsFreshRemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var f = new Fixture(useMount: true, enableCleanup: false);
        var (old, next) = await Diplomacy(f, false);
        await InterruptRemoval(f, old, "RemovalCaptured");
        RemountWithSpare(f);
        var copy = f.Root.CreateDirectory("Copy");
        foreach (var file in Directory.EnumerateFiles(f.Archive, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(copy, Path.GetRelativePath(f.Archive, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
        }
        GogArchiveManifestTests.MountCommand("mount", "--bind", copy, f.Archive);
        try { Assert.NotEqual(None, await Delete(f, old)); }
        finally { GogArchiveManifestTests.MountCommand("umount", f.Archive); }
        Assert.Equal(None, await Delete(f, old));
        Assert.True(File.Exists(f.PartPath(next)));
        Assert.False(File.Exists(ReceiptPath(f, old)));
    }
}
