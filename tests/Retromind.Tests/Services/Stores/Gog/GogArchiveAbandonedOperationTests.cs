using System.Text.Json;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private static void SeedHistoricalPreflight(Fixture fixture, GogArchivePackageReceipt previous,
        GogArchivePackageReceipt replacement, Guid operation)
    {
        var cleanup = new GogArchiveCleanupProgress(operation, replacement.GenerationId,
            fixture.Settings.GogCleanupConsent!.Value, false,
            [.. previous.Files.Select((_, index) => new GogArchiveCleanupStep(index, GogArchiveCleanupStepState.Changed))]);
        EditReceipt(fixture, previous, json => json["cleanup"] = JsonSerializer.SerializeToNode(cleanup, JsonOptionsForAbandonment));
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    public async Task AbandonedOperation_HistoricalFamilyJournalAndIndependentDlcGenerations(int schema, bool mixedVersions)
    {
        using var f = new Fixture();
        var operation = Guid.NewGuid();
        var main = await f.Publish("1943177518", "2.5.3 r25983", "main previous",
            installerFileName: "main-old.exe", legacyLayout: true);
        RemoveRecordedModes(f, main, schema);
        var replacement = await f.Publish("1943177518", "2.5.4 r26035", "main next", [main],
            installerFileName: "main-new.exe", combinedInstallation: operation);
        var call = await f.Publish("1503809296", mixedVersions ? "1.0" : "2.5.3 r25983", "call previous", parent: "1943177518",
            installerFileName: "call-old.exe", binParts: 0, legacyLayout: true);
        RemoveRecordedModes(f, call, 2);
        var callNext = await f.Publish("1503809296", mixedVersions ? "1.1" : "2.5.4 r26035", "call next", [call], parent: "1943177518",
            installerFileName: "call-new.exe", binParts: 0, combinedInstallation: operation);
        var norse = await f.Publish("2066958942", mixedVersions ? "3.17" : "2.5.3 r25983", "norse previous", parent: "1943177518",
            installerFileName: "norse-old.exe", binParts: 0, legacyLayout: true);
        RemoveRecordedModes(f, norse, 2);
        var norseNext = await f.Publish("2066958942", mixedVersions ? "3.18" : "2.5.4 r26035", "norse next", parent: "1943177518",
            installerFileName: "norse-new.exe", binParts: 0);

        SeedHistoricalPreflight(f, main, replacement, operation);
        var overview = await ReadRemovalOverview(f);
        Assert.Empty(overview.Issues);
        var observed = Assert.Single(overview.Receipts, r => r.GenerationId == main.GenerationId);
        Assert.NotNull(observed.Cleanup);
        Assert.Equal(2, observed.Cleanup.Steps.Length);
        Assert.All(observed.Cleanup.Steps, step =>
        {
            Assert.Equal(GogArchiveCleanupStepState.Changed, step.State);
            Assert.Equal(GogArchiveCleanupFailure.None, step.Failure);
        });
        Assert.False(observed.HasRemoval);
        var all = new[] { main, replacement, call, callNext, norse, norseNext };
        using (var opens = new GogArchiveManifestTests.OpenMonitor(all.SelectMany(r => PartPaths(f, r)).ToArray()))
        {
            foreach (var receipt in all)
                Assert.Equal(None, Plan(f, overview, receipt).Block);
            Assert.False(opens.HasActivity());
        }

        Assert.Equal(None, await Delete(f, main));
        Assert.All(PartPaths(f, main), path => Assert.False(File.Exists(path)));
        Assert.Equal(None, await Delete(f, call));
        var remaining = await ReadRemovalOverview(f);
        Assert.Empty(remaining.Issues);
        var retired = Assert.Single(remaining.Receipts, r => r.GenerationId == callNext.GenerationId);
        Assert.Null(retired.InstallCleanup);
        Assert.True(retired.CleanupAuthorityRetired);
        Assert.Null(retired.EffectiveCleanupConsent);
        Assert.Equal(None, await Delete(f, norse));
        Assert.All(new[] { replacement, callNext, norseNext }.SelectMany(r => PartPaths(f, r)), path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("mode")]
    [InlineData("missing")]
    [InlineData("unknown-workspace")]
    [InlineData("uncertain")]
    [InlineData("removed")]
    public async Task AbandonedOperation_ProtectsActualOrUncertainPhysicalProgress(string problem)
    {
        using var f = new Fixture();
        var previous = await f.Publish("11", "1", "previous", legacyLayout: true);
        var next = await f.Publish("11", "2", "next", [previous]);
        var steps = previous.Files.Select((_, index) => new GogArchiveCleanupStep(index,
            index == 0 && problem == "uncertain" ? GogArchiveCleanupStepState.Uncertain :
            index == 0 && problem == "removed" ? GogArchiveCleanupStepState.Removed : GogArchiveCleanupStepState.Changed));
        var cleanup = new GogArchiveCleanupProgress(Guid.NewGuid(), next.GenerationId,
            f.Settings.GogCleanupConsent!.Value, false, [.. steps]);
        EditReceipt(f, previous, json => json["cleanup"] = JsonSerializer.SerializeToNode(cleanup, JsonOptionsForAbandonment));
        var path = f.PartPath(previous);
        switch (problem)
        {
            case "changed": File.AppendAllText(path, "modified"); break;
            case "mode": File.SetUnixFileMode(path, UnixFileMode.UserRead); break;
            case "missing": File.Delete(path); break;
            case "unknown-workspace": Directory.CreateDirectory(Path.Combine(f.Archive, ".retromind-removal-" + Guid.NewGuid().ToString("N"))); break;
        }
        var overview = await ReadRemovalOverview(f);
        var safePreflight = problem is "changed" or "missing" or "mode";
        Assert.Equal(safePreflight, Plan(f, overview, previous).CanPlan);
        Assert.Equal(safePreflight, Plan(f, overview, next).CanPlan);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbandonedOperation_MissingPreflightPartCanBeRemovedByCurrentSelection(bool missingEntryPoint)
    {
        using var f = new Fixture();
        var previous = await f.Publish("11", "1", "previous", legacyLayout: true);
        var next = await f.Publish("11", "2", "next", [previous]);
        var missingIndex = missingEntryPoint ? 0 : 1;
        File.Delete(Path.Combine(f.Archive, previous.SourceDirectory, previous.Files[missingIndex].RelativePath));
        var cleanup = new GogArchiveCleanupProgress(Guid.NewGuid(), next.GenerationId,
            f.Settings.GogCleanupConsent!.Value, false,
            [new(missingIndex, GogArchiveCleanupStepState.Missing)]);
        EditReceipt(f, previous, json => json["cleanup"] = JsonSerializer.SerializeToNode(cleanup, JsonOptionsForAbandonment));
        var overview = await ReadRemovalOverview(f);
        var plan = Plan(f, overview, previous);
        Assert.True(plan.CanPlan, plan.Block.ToString());
        Assert.True(plan.SupersedesCleanup);
        Assert.Single(plan.Files, file => file.State == ArchiveFileState.Missing);
        Assert.Equal(None, await Delete(f, previous));
        Assert.All(PartPaths(f, previous), path => Assert.False(File.Exists(path)));
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
        Assert.DoesNotContain((await ReadRemovalOverview(f)).Receipts, r => r.GenerationId == previous.GenerationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbandonedOperation_DurableNeutralHandoffDoesNotInventEarlierSuccess(bool separateInstall)
    {
        using var f = new Fixture();
        await f.Publish("22", "1", "base", installerFileName: "base.exe");
        var old = await f.Publish("11", "1", "previous", parent: "22", installerFileName: "dlc-old.exe");
        var auth = GogArchiveInstallAuthorization.Capture(f.Settings, Guid.NewGuid())!;
        var next = await f.Publish("11", "2", "next", [old], parent: "22", installerFileName: "dlc-new.exe", combinedInstallation: auth.Operation);
        var proof = GogArchiveInstallCompletionTestExtensions.HistoricalSeparateCompletion(next, auth with { Operation = Guid.NewGuid() }, f.Settings)!;
        Assert.True(proof.Supersedes);
        var library = new GogArchiveLibraryCompletion(proof, "game",
            new(Guid.NewGuid().ToString("N"), next.PackageRevision, new string('A', 64)), true, Published: true);
        var abandon = new DownloadJob(auth.Operation, "game", DownloadStore.Gog, DownloadKind.Update, next.PackageRevision,
            false, false, false, DownloadState.Cancelled, PayloadReady: true, Platform: "windows", StoreGameId: "11",
            PayloadRevision: next.PayloadRevision, ArchiveTarget: auth.Target, ArchiveInstallConsent: auth.Consent,
            InstalledArchiveGeneration: next.GenerationId, ArchiveInstallAbandoned: true);
        using (var queueStore = new DownloadQueueStore(f.Root.GetPath("queue", "queue.json")))
        {
            queueStore.Load();
            queueStore.Save([], pendingArchiveJobs: separateInstall ? [] : [abandon],
                pendingArchiveInstalls: separateInstall ? [library] : []);
        }
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        Assert.False(q.Manager.PersistenceFailed);
        var store = new GogArchiveManifestStore(reserveCleanup: q.Manager.ReserveRemoval, archiveUse: q.Manager.GetArchiveUse);
        using var monitor = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, old).Concat(PartPaths(f, next)).ToArray());
        var result = await store.RunCompletionCleanupAsync(f.Settings, separateInstall ? [] : [abandon],
            separateInstall ? [library] : [], () => true, transferOnly: true);
        if (separateInstall) Assert.Equal(library, Assert.Single(result.Installations));
        else Assert.Equal(abandon, Assert.Single(result.Jobs));
        var receipt = await ReadHandoffReceipt(f, next);
        Assert.Null(receipt.InstallCleanup);
        Assert.True(receipt.CleanupAuthorityRetired);
        Assert.Null(receipt.EffectiveCleanupConsent);
        Assert.False(monitor.HasActivity());
        Assert.All(PartPaths(f, old), path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData("RemovalMoved")]
    [InlineData("RemovalRemoved")]
    [InlineData("RemovalMetadata")]
    [InlineData("RemovalReceipt")]
    public async Task AbandonedOperation_PreflightJournalCanBeReplacedAndResumedAfterProcessExit(string checkpoint)
    {
        using var f = new Fixture();
        var operation = Guid.NewGuid();
        var old = await f.Publish("11", "1", "previous", legacyLayout: true);
        RemoveRecordedModes(f, old, 3);
        var next = await f.Publish("11", "2", "next", [old], combinedInstallation: operation);
        SeedHistoricalPreflight(f, old, next, operation);
        Assert.True(Plan(f, await ReadRemovalOverview(f), old).SupersedesCleanup);
        await InterruptRemoval(f, old, checkpoint);
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var store = new GogArchiveManifestStore();
        var preview = await store.InventoryAsync(f.Settings, default);
        var index = new GogArchiveManifestStore.RemovalIndex(preview);
        var plan = index.Prepare(f.Settings, old.Assignment.ProductId, old.GenerationId, q.Manager.GetArchiveUse);
        Assert.True(plan.CanPlan, plan.Block.ToString());
        Assert.Equal(None, await index.RemoveAsync(store, f.Settings, plan, q.Manager, () => true));
        Assert.False(File.Exists(ReceiptPath(f, old)));
        Assert.All(PartPaths(f, old), path => Assert.False(File.Exists(path)));
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        Assert.Empty((await ReadRemovalOverview(f)).Issues);
    }

    [Fact]
    public async Task AbandonedOperation_CancelledFamilyTransfersOnlyNeverStartedComponentsBeforeHistoryRemoval()
    {
        using var f = new Fixture();
        var main = await f.Publish("22", "2", "base", installerFileName: "base.exe");
        var old = await f.Publish("11", "1", "previous", parent: "22", installerFileName: "dlc-old.exe");
        var operation = Guid.NewGuid();
        var dlc = await f.Publish("11", "2", "next", [old], parent: "22", installerFileName: "dlc-new.exe", combinedInstallation: operation);
        var target = GogArchiveTarget.Capture(f.Settings);
        var digest = new string('A', 64);
        GogPreparedArchiveSource Source(GogArchivePackageReceipt receipt) => new(receipt.ArchiveId, receipt.GenerationId, digest, receipt.SourceDirectory);
        var plan = new GogPreparedInstallPlan(2,
            new("22", "windows", main.PackageRevision, main.PayloadRevision, Archive: Source(main),
                State: GogInstallComponentState.Applied, Completion: new(Guid.NewGuid().ToString("N"), main.PackageRevision, digest)),
            [new("11", "windows", dlc.PackageRevision, dlc.PayloadRevision, Archive: Source(dlc), Parent: "22")],
            digest, digest);
        var family = new DownloadJob(operation, "game", DownloadStore.Gog, DownloadKind.Update, main.PackageRevision,
            false, false, false, DownloadState.RepairRequired, Reason: DownloadReason.GogInstallationPartial,
            PayloadReady: true, Platform: "windows", StoreGameId: "22", PayloadRevision: main.PayloadRevision,
            ArchiveTarget: target, ArchiveInstallConsent: f.Settings.GogCleanupConsent, GogPlan: plan);
        Assert.True(DownloadQueueStore.IsValid(family));
        using (var queueStore = new DownloadQueueStore(f.Root.GetPath("queue", "queue.json")))
        {
            queueStore.Load();
            queueStore.Save([family]);
        }
        await using (var q = new RemovalQueue(f.Root.RootPath, f.Settings))
        {
            Assert.True(q.Manager.DecideGogRecovery(family.Id, GogInstallDecision.Abandon));
            Assert.Equal(DownloadState.Cancelled, Assert.Single(q.Manager.Snapshot()).Job.State);
            Assert.True(q.Manager.Change(family.Id, DownloadAction.Remove));
        }
        using (var queueStore = new DownloadQueueStore(f.Root.GetPath("queue", "queue.json")))
        {
            var state = queueStore.Load();
            Assert.Empty(state.Jobs);
            Assert.Empty(state.PendingArchiveJobs!);
        }
        await using var reopened = new RemovalQueue(f.Root.RootPath, f.Settings);
        Assert.Equal(ArchiveUse.None, reopened.Manager.GetArchiveUse(new(DownloadStore.Gog, dlc.ArchiveId,
            dlc.Assignment.ProductId, dlc.GenerationId, dlc.PackageRevision)));
    }

    [Fact]
    public async Task AbandonedOperation_ManualTakeoverUsesCurrentSelectionWithoutHistoricalHash()
    {
        using var f = new Fixture();
        var previous = await f.Publish("11", "1", "previous", legacyLayout: true);
        RemoveRecordedModes(f, previous, 3);
        var next = await f.Publish("11", "2", "next", [previous], historicalReceipt: true);
        SeedHistoricalPreflight(f, previous, next, Guid.NewGuid());
        // Model the historically undifferentiated Changed state: file stamps
        // match the persisted observation, but the verified digests do not.
        var path = f.PartPath(previous);
        File.WriteAllText(path, "altered!");
        var folder = Path.GetDirectoryName(path)!;
        using var directory = new Retromind.Helpers.LinuxFileSystemHelper.DirectoryHandle(folder,
            Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(folder)!.Value);
        EditReceipt(f, previous, json =>
        {
            var part = json["files"]!.AsArray().Single(node => (string?)node!["relativePath"] == Path.GetFileName(path))!;
            var stamp = JsonSerializer.SerializeToNode(directory.ObserveFile(Path.GetFileName(path))!.Value, JsonOptionsForAbandonment)!.AsObject();
            stamp.Remove("mode");
            part["fileIdentity"] = stamp;
        });
        Assert.True(Plan(f, await ReadRemovalOverview(f), previous).CanPlan);
        using var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, previous).Concat(PartPaths(f, next)));
        Assert.Equal(None, await Delete(f, previous));
        Assert.All(PartPaths(f, previous), file => Assert.False(File.Exists(file)));
        Assert.All(PartPaths(f, next), file => Assert.True(File.Exists(file)));
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
    }

    [Fact]
    public async Task AbandonedOperation_SeparateProofAfterEarlierAbandonmentIsAcknowledgedWithoutRevivingConsent()
    {
        using var f = new Fixture();
        await f.Publish("22", "1", "base", installerFileName: "base.exe");
        var old = await f.Publish("11", "1", "previous", parent: "22", installerFileName: "dlc-old.exe");
        var auth = GogArchiveInstallAuthorization.Capture(f.Settings, Guid.NewGuid())!;
        var next = await f.Publish("11", "2", "next", [old], parent: "22", installerFileName: "dlc-new.exe", combinedInstallation: auth.Operation);
        var proof = GogArchiveInstallCompletionTestExtensions.HistoricalSeparateCompletion(next, auth with { Operation = Guid.NewGuid() }, f.Settings)!;
        var library = new GogArchiveLibraryCompletion(proof, "game",
            new(Guid.NewGuid().ToString("N"), next.PackageRevision, new string('A', 64)), true, Published: true);
        var retired = next with { InstallCleanup = next.InstallCleanup! with { Abandoned = true }, CleanupAuthorityRetired = true };
        File.WriteAllText(ReceiptPath(f, next), JsonSerializer.Serialize(retired, JsonOptionsForAbandonment));
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var store = new GogArchiveManifestStore(reserveCleanup: q.Manager.ReserveRemoval, archiveUse: q.Manager.GetArchiveUse);
        var result = await store.RunCompletionCleanupAsync(f.Settings, [], [library], () => true, transferOnly: true);
        Assert.Equal(library, Assert.Single(result.Installations));
        var compact = await ReadHandoffReceipt(f, next);
        Assert.Null(compact.InstallCleanup);
        Assert.Null(compact.EffectiveCleanupConsent);
        Assert.True(compact.CleanupAuthorityRetired);
        Assert.All(PartPaths(f, old).Concat(PartPaths(f, next)), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task PrivateMount_AbandonedOperation_HistoricalPreflightCanBeSupersededAfterConfirmedRemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var f = new Fixture(useMount: true);
        var operation = Guid.NewGuid();
        var old = await f.Publish("11", "1", "previous", legacyLayout: true);
        RemoveRecordedModes(f, old, 3);
        var next = await f.Publish("11", "2", "next", [old], combinedInstallation: operation);
        SeedHistoricalPreflight(f, old, next, operation);
        var recorded = old.SourceIdentity!.Value.MountId;
        f.Unmount();
        f.Remount();
        if (Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(f.Archive)!.Value.MountId == recorded)
            RemountWithSpare(f);
        Assert.NotEqual(recorded, Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(f.Archive)!.Value.MountId);
        var overview = await ReadRemovalOverview(f);
        Assert.True(Plan(f, overview, old).CanPlan);
        Assert.True(Plan(f, overview, next).CanPlan);
        Assert.Equal(None, await Delete(f, old));
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AbandonedOperation_NeutralHandoffReplaysAfterTwoRealProcessRestarts(bool separate, bool both)
    {
        using var f = new Fixture();
        await f.Publish("22", "1", "base", installerFileName: "base.exe");
        var old = await f.Publish("11", "1", "previous", parent: "22", installerFileName: "dlc-old.exe");
        var operation = Guid.NewGuid();
        var next = await f.Publish("11", "2", "next", [old], parent: "22", installerFileName: "dlc-new.exe", combinedInstallation: operation);
        var target = GogArchiveTarget.Capture(f.Settings);
        var proof = new GogArchiveInstallCompletion(target, f.Settings.GogCleanupConsent!.Value, operation, "11", "windows",
            next.PackageRevision, next.GenerationId, Supersedes: true);
        var library = new GogArchiveLibraryCompletion(proof, "game",
            new(Guid.NewGuid().ToString("N"), next.PackageRevision, new string('A', 64)), true, Published: true);
        var job = new DownloadJob(operation, "game", DownloadStore.Gog, DownloadKind.Update, next.PackageRevision,
            false, false, false, DownloadState.Cancelled, PayloadReady: true, Platform: "windows", StoreGameId: "11",
            PayloadRevision: next.PayloadRevision, ArchiveTarget: target, ArchiveInstallConsent: f.Settings.GogCleanupConsent,
            InstalledArchiveGeneration: next.GenerationId, ArchiveInstallAbandoned: true);
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(f.Settings));
        SeedHandoffs(f, separate && !both ? [] : [job], proofs: separate ? [library] : []);
        using var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, old).Concat(PartPaths(f, next)).ToArray());
        await RunHandoffProcess(f);
        var first = ReadHandoffs(f);
        Assert.Empty(first.PendingArchiveJobs!);
        Assert.Empty(first.PendingArchiveInstalls!);
        var receipt = await ReadHandoffReceipt(f, next);
        Assert.Null(receipt.InstallCleanup);
        var bytes = File.ReadAllBytes(ReceiptPath(f, next));
        SeedHandoffs(f, separate && !both ? [] : [job], proofs: separate ? [library] : []);
        await RunHandoffProcess(f);
        var second = ReadHandoffs(f);
        Assert.Empty(second.PendingArchiveJobs!);
        Assert.Empty(second.PendingArchiveInstalls!);
        Assert.Equal(bytes, File.ReadAllBytes(ReceiptPath(f, next)));
        Assert.False(opens.HasActivity());
        Assert.All(PartPaths(f, old), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task AbandonedOperation_NeutralMetadataHandoffDoesNotReleaseActivePreparedSource()
    {
        using var f = new Fixture();
        await f.Publish("22", "1", "base", installerFileName: "base.exe");
        var old = await f.Publish("11", "1", "previous", parent: "22", installerFileName: "dlc-old.exe");
        var operation = Guid.NewGuid();
        var next = await f.Publish("11", "2", "next", [old], parent: "22", installerFileName: "dlc-new.exe", combinedInstallation: operation);
        var target = GogArchiveTarget.Capture(f.Settings);
        var proof = new GogArchiveInstallCompletion(target, f.Settings.GogCleanupConsent!.Value, operation, "11", "windows",
            next.PackageRevision, next.GenerationId, Supersedes: true);
        var library = new GogArchiveLibraryCompletion(proof, "game",
            new(Guid.NewGuid().ToString("N"), next.PackageRevision, new string('A', 64)), true, Published: true);
        var component = new GogPreparedInstallComponent("11", "windows", next.PackageRevision, next.PayloadRevision,
            Archive: new(next.ArchiveId, next.GenerationId, GogArchiveManifestStore.CheckReceiptKey(next), next.SourceDirectory));
        var active = new DownloadJob(Guid.NewGuid(), "another-item", DownloadStore.Gog, DownloadKind.Update, next.PackageRevision,
            false, false, false, DownloadState.InstallationPending, PayloadReady: true, Platform: "windows", StoreGameId: "11",
            PayloadRevision: next.PayloadRevision, ArchiveTarget: target, GogPlan: new(1, component));
        Assert.True(DownloadQueueStore.IsValid(active));
        using (var queueStore = new DownloadQueueStore(f.Root.GetPath("queue", "queue.json")))
        {
            queueStore.Load();
            queueStore.Save([active]);
        }
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var store = new GogArchiveManifestStore(reserveCleanup: q.Manager.ReserveRemoval, archiveUse: q.Manager.GetArchiveUse);
        Assert.Equal(library, Assert.Single((await store.RunCompletionCleanupAsync(f.Settings, [], [library], () => true,
            transferOnly: true)).Installations));
        var overview = await ReadRemovalOverview(f);
        Assert.Equal(component.Archive!.Binding, GogArchiveManifestStore.CheckReceiptKey(
            Assert.Single(overview.Receipts, r => r.GenerationId == next.GenerationId)));
        var index = new GogArchiveManifestStore.RemovalIndex(overview);
        Assert.Equal(InUse, index.Prepare(f.Settings, "11", next.GenerationId, q.Manager.GetArchiveUse).Block);
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
    }

    private static readonly JsonSerializerOptions JsonOptionsForAbandonment = new(JsonSerializerDefaults.Web);
}
