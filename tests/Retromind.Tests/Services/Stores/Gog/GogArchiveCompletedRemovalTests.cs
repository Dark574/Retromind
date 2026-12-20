using System.Diagnostics;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private static GogArchiveManifestStore CompactingStore(Fixture fixture, RemovalQueue queue,
        Action<GogArchiveManifestCheckpoint, string>? checkpoint = null, Func<ArchivePackageKey, ArchiveUse>? use = null) =>
        new(checkpoint, fixture.Checks, queue.Manager.IsGogArchiveSourceInUse, queue.Manager.ReserveRemoval,
            use ?? queue.Manager.GetArchiveUse);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedRetirementReleasesHistoricalBindingAndNeverOpensInstaller(bool interrupted)
    {
        using var fixture = new Fixture();
        var (old, next) = await PublishAdoptedPair(fixture, multipart: true);
        var preserve = fixture.Settings.ProtectExistingInstallers();
        var (preview, checkedPair) = await CheckPair(fixture.Store, preserve, old);
        Assert.Equal(GogArchiveCleanupRun.Finished,
            (await fixture.Store.RemoveCheckedGenerationAsync(preserve, preview, checkedPair, () => true, default)).Status);
        Assert.True((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts.Single(r => r.GenerationId == old.GenerationId).IsFullyRemoved);
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var fail = interrupted;
        var store = CompactingStore(fixture, queue, (phase, name) =>
        {
            if (fail && phase == GogArchiveManifestCheckpoint.RemovalReceipt && name == old.FileName)
            {
                fail = false;
                throw new IOException("Interrupted after receipt unlink");
            }
        });
        using var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(fixture, next));
        var result = await store.RunCleanupAsync(fixture.Settings, [], () => true, old.GenerationId);
        if (interrupted)
        {
            Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, result);
            store = CompactingStore(fixture, queue);
            result = await store.RunCleanupAsync(fixture.Settings, [], () => true, old.GenerationId);
        }
        Assert.Equal(GogArchiveCleanupRun.Finished, result);
        var overview = await store.LoadOverviewAsync(fixture.Settings);
        Assert.Empty(overview.Issues);
        var remaining = Assert.Single(overview.Receipts);
        Assert.Equal(next.GenerationId, remaining.GenerationId);
        Assert.Empty(remaining.Replaces);
        Assert.DoesNotContain(overview.Manifest.Assignments.Single().BoundInstallers,
            reference => reference.Directory == old.SourceDirectory && old.Files.Any(f => f.RelativePath == reference.FileName));
        Assert.Equal(next.Files.Length, remaining.Files.Length);
        Assert.Empty(store.CheckLocalInventory(fixture.Settings, default).Findings);
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
        Assert.False(File.Exists(ReceiptPath(fixture, old)));
        Assert.All(PartPaths(fixture, next), path => Assert.True(File.Exists(path)));
        var foreign = fixture.Root.CreateFile(Path.GetRelativePath(fixture.Root.RootPath, fixture.PartPath(old)), "foreign");
        var before = File.ReadAllBytes(Path.Combine(fixture.Archive, GogArchiveManifest.FileName));
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(fixture.Settings, [], () => true, old.GenerationId));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(fixture.Archive, GogArchiveManifest.FileName)));
        Assert.Equal("foreign", File.ReadAllText(foreign));
    }

    [Fact]
    public async Task CompletedRetirementKeepsCompactHistoryWhileReplacementReceiptIsInUse()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1.0", "previous");
        var next = await fixture.Publish("11", "2.0", "replacement", [old]);
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue, use: key => key.Package == next.GenerationId
            ? ArchiveUse.Staging : queue.Manager.GetArchiveUse(key));
        Assert.Equal(GogArchiveCleanupRun.Busy, await store.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, next, old)], () => true));
        var overview = await store.LoadOverviewAsync(fixture.Settings);
        var historic = overview.Receipts.Single(r => r.GenerationId == old.GenerationId);
        Assert.True(historic.IsFullyRemoved);
        Assert.Null(historic.Cleanup);
        Assert.NotNull(historic.RemovalHistory);
        var successor = overview.Receipts.Single(r => r.GenerationId == next.GenerationId);
        Assert.Contains(GogArchivePredecessor.From(old), successor.Replaces);
        var bytes = File.ReadAllBytes(ReceiptPath(fixture, historic));
        Assert.Equal(GogArchiveCleanupRun.Busy, await store.RunCleanupAsync(fixture.Settings, [], () => true, old.GenerationId));
        Assert.Equal(bytes, File.ReadAllBytes(ReceiptPath(fixture, historic)));
        store = CompactingStore(fixture, queue);
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(fixture.Settings, [], () => true, old.GenerationId));
        Assert.Equal(next.GenerationId, Assert.Single((await store.LoadOverviewAsync(fixture.Settings)).Receipts).GenerationId);
    }

    [Fact]
    public async Task CompletedRetirementCanResumeThroughExistingManualPlanner()
    {
        using var fixture = new Fixture();
        var (old, next) = await PublishAdoptedPair(fixture, multipart: true);
        var preserve = fixture.Settings.ProtectExistingInstallers();
        var (preview, checkedPair) = await CheckPair(fixture.Store, preserve, old);
        Assert.Equal(GogArchiveCleanupRun.Finished,
            (await fixture.Store.RemoveCheckedGenerationAsync(preserve, preview, checkedPair, () => true, default)).Status);
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue, (phase, name) =>
        {
            if (phase == GogArchiveManifestCheckpoint.RemovalReceipt && name == old.FileName)
                throw new IOException("Interrupted metadata completion");
        });
        Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, await store.FinishCompletedRemovalsAsync(fixture.Settings,
            [old.Assignment.ProductId], () => true));
        var index = new GogArchiveManifestStore.RemovalIndex(await fixture.Store.InventoryAsync(preserve, default));
        var plan = await index.PrepareAsync(preserve, old.Assignment.ProductId, old.GenerationId, queue.Manager.GetArchiveUse);
        Assert.True(plan.MetadataOnly, plan.Block.ToString());
        Assert.Equal(0, plan.ExpectedBytes);
        using var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(fixture, next));
        Assert.Equal(ArchiveRemovalBlock.None, await index.RemoveAsync(fixture.Store, preserve, plan, queue.Manager, () => true));
        Assert.Equal(next.GenerationId, Assert.Single((await fixture.Store.LoadOverviewAsync(preserve)).Receipts).GenerationId);
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
    }

    [Fact]
    public async Task CompletedRetirementCompactsOnlyTheIndependentProductUnderTheArchiveLease()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1.0", "previous");
        var next = await fixture.Publish("11", "2.0", "replacement", [old]);
        var other = await fixture.Publish("22", "1.0", "other");
        await fixture.Store.RunCleanupAsync(fixture.Settings, [Completion(fixture.Settings, next, old)], () => true);
        var oldBytes = File.ReadAllBytes(ReceiptPath(fixture, old));
        var damaged = ReceiptPath(fixture, other);
        File.WriteAllText(damaged, "{invalid receipt");
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue);
        using (var lease = File.Open(Path.Combine(fixture.Archive, GogArchiveManifest.LeaseName), FileMode.Open, FileAccess.ReadWrite))
        {
            Assert.True(Retromind.Helpers.LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(lease));
            Assert.Equal(GogArchiveCleanupRun.Busy, await store.FinishCompletedRemovalsAsync(fixture.Settings, ["11"], () => true));
            Assert.Equal(oldBytes, File.ReadAllBytes(ReceiptPath(fixture, old)));
        }
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.FinishCompletedRemovalsAsync(fixture.Settings, ["11"], () => true));
        Assert.False(File.Exists(ReceiptPath(fixture, old)));
        Assert.Equal("{invalid receipt", File.ReadAllText(damaged));
        Assert.True(File.Exists(fixture.PartPath(other)));
        Assert.True(File.Exists(fixture.PartPath(next)));
    }

    [Fact]
    public async Task CompletedRetirementMetadataJournalDoesNotTouchAFileRecreatedAfterItsPublication()
    {
        using var fixture = new Fixture();
        var (old, next) = await PublishAdoptedPair(fixture, multipart: true);
        var preserve = fixture.Settings.ProtectExistingInstallers();
        var (preview, checkedPair) = await CheckPair(fixture.Store, preserve, old);
        Assert.Equal(GogArchiveCleanupRun.Finished,
            (await fixture.Store.RemoveCheckedGenerationAsync(preserve, preview, checkedPair, () => true, default)).Status);
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue, (phase, name) =>
        {
            if (phase == GogArchiveManifestCheckpoint.AfterRename && name == GogArchiveManifest.FileName)
                throw new IOException("Journal visible, metadata completion interrupted");
        });
        Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, await store.FinishCompletedRemovalsAsync(fixture.Settings,
            [old.Assignment.ProductId], () => true));
        var foreign = fixture.Root.CreateFile(Path.GetRelativePath(fixture.Root.RootPath, fixture.PartPath(old)), "foreign");
        store = CompactingStore(fixture, queue);
        using var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(fixture, next).Append(foreign));
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.FinishCompletedRemovalsAsync(fixture.Settings,
            [old.Assignment.ProductId], () => true));
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
        Assert.Equal("foreign", File.ReadAllText(foreign));
        Assert.Equal(next.GenerationId, Assert.Single((await store.LoadOverviewAsync(fixture.Settings)).Receipts).GenerationId);
    }

    [Fact]
    public async Task CompletedRetirementPreservesNeutralInstallHandoffAndIndependentOriginalClaims()
    {
        using var fixture = new Fixture();
        var scope = await ApproveParts(fixture);
        var previous = await fixture.Publish("11", "1.0", "previous");
        var operation = scope.Operation;
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, operation)! with
        {
            OriginalScope = scope, Completion = GogOriginalCompletion.QueuedInstallation
        };
        var current = await fixture.Publish("11", "2.0", "replacement", installedRevision: previous.PackageRevision,
            installAuthorization: authorization);
        MarkHistoricalRemoval(fixture, previous, current, operation);
        var job = NeutralJob(fixture, current, operation, originals: scope);
        var settings = RotateCleanup(fixture);
        var decisionPath = Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile);
        var decisions = File.ReadAllBytes(decisionPath);
        await using var queue = new RemovalQueue(fixture.Root.RootPath, settings);
        var store = CompactingStore(fixture, queue);
        var result = await store.RunCompletionCleanupAsync(settings, [job], [], () => true);
        Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
        Assert.Single(result.Jobs);
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.FinishCompletedRemovalsAsync(settings, ["11"], () => true));
        var receipt = Assert.Single((await store.LoadOverviewAsync(settings)).Receipts);
        Assert.Equal(current.GenerationId, receipt.GenerationId);
        Assert.True(receipt.CleanupAuthorityRetired);
        Assert.Null(receipt.InstallCleanup);
        Assert.Empty(receipt.Replaces);
        Assert.Equal(decisions, File.ReadAllBytes(decisionPath));
        Assert.True(File.Exists(fixture.Root.GetPath("Archive/Game/" + OriginalExe)));
        var replay = await store.RunCompletionCleanupAsync(settings, [job], [], () => true);
        Assert.Equal(GogArchiveCleanupRun.Finished, replay.Status);
        Assert.Single(replay.Jobs);
        Assert.True(File.Exists(fixture.Root.GetPath("Archive/Game/" + OriginalExe)));
    }

    [Fact]
    public async Task CompletedOriginalApprovalCannotBeCapturedAgainAndItsBindingIsReleased()
    {
        using var fixture = new Fixture();
        var scope = await ApproveParts(fixture, twice: true);
        var oldDecisions = File.ReadAllBytes(Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile));
        var next = await fixture.Publish("11", "2.0", "replacement", originalOrder: scope);
        next = await SeedHistoricalOriginalIntentAsync(fixture, next);
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue);
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(fixture.Settings,
            [ArchiveProof(fixture, next, scope)], () => true));
        var overview = await store.LoadOverviewAsync(fixture.Settings);
        var receipt = Assert.Single(overview.Receipts);
        Assert.True(receipt.OriginalPublication!.CleanupAuthorityRetired);
        Assert.Empty(receipt.OriginalPublication.Originals);
        Assert.Single(overview.Manifest.Assignments.Single().BoundInstallers);
        Assert.Null(HistoricalScope(fixture.Settings, Guid.NewGuid(), ["11"]));
        Assert.Empty(store.CheckLocalInventory(fixture.Settings, default).Findings);
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile)));
        var decisions = document.RootElement.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(2, decisions.Length);
        Assert.All(decisions, decision =>
        {
            Assert.Equal((int)GogOriginalDecisionKind.Consumed, decision.GetProperty("kind").GetInt32());
            Assert.Equal(0, decision.GetProperty("localParts").GetArrayLength());
            Assert.Equal(2, decision.GetProperty("completedFiles").GetArrayLength());
        });
        Assert.Equal(File.ReadAllBytes(Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile)),
            File.ReadAllBytes(Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalAuthorityFile)));
        // A restored old decisions document cannot execute the same individual
        // consent again, even if an unrelated file now uses the old name.
        File.WriteAllBytes(Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile), oldDecisions);
        var foreign = fixture.Root.CreateFile("Archive/Game/" + OriginalExe, "new user file");
        Assert.Null(HistoricalScope(fixture.Settings, Guid.NewGuid(), ["11"]));
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.FinishCompletedRemovalsAsync(fixture.Settings, ["11"], () => true));
        Assert.Equal("new user file", File.ReadAllText(foreign));
    }

    [Fact]
    public async Task CompletedOriginalApprovalResumesAfterAuthorityExchangeWithoutRevokingAnotherApproval()
    {
        using var fixture = new Fixture();
        var scope = await ApproveParts(fixture, twice: true);
        var next = await fixture.Publish("11", "2.0", "replacement", originalOrder: scope);
        next = await SeedHistoricalOriginalIntentAsync(fixture, next);
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue, (phase, name) =>
        {
            if (phase == GogArchiveManifestCheckpoint.AfterRename && name == GogArchiveManifestStore.OriginalAuthorityFile)
                throw new IOException("Interrupted decision exchange");
        });
        Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, await store.RunCleanupAsync(fixture.Settings,
            [ArchiveProof(fixture, next, scope)], () => true));
        store = CompactingStore(fixture, queue);
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.FinishCompletedRemovalsAsync(fixture.Settings, ["11"], () => true));
        using var decisions = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile)));
        Assert.All(decisions.RootElement.GetProperty("entries").EnumerateArray(), entry =>
            Assert.Equal((int)GogOriginalDecisionKind.Consumed, entry.GetProperty("kind").GetInt32()));
        var publication = Assert.Single((await store.LoadOverviewAsync(fixture.Settings)).Receipts).OriginalPublication!;
        Assert.True(publication.CleanupAuthorityRetired);
        Assert.Empty(publication.Originals);
    }

    [Fact]
    public async Task CompletedRetirementBackupBeforeAndAfterKeepsOnlyNonExecutableHistoricalEvidence()
    {
        using var fixture = new Fixture();
        var (old, next) = await PublishAdoptedPair(fixture, multipart: true);
        var preserve = fixture.Settings.ProtectExistingInstallers();
        var (preview, checkedPair) = await CheckPair(fixture.Store, preserve, old);
        Assert.Equal(GogArchiveCleanupRun.Finished,
            (await fixture.Store.RemoveCheckedGenerationAsync(preserve, preview, checkedPair, () => true, default)).Status);
        var before = await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default);
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue);
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.FinishCompletedRemovalsAsync(fixture.Settings,
            [old.Assignment.ProductId], () => true));
        var after = await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(Retromind.Services.MetadataArchiveBackupStatus.Complete, before.Status);
        Assert.Equal(Retromind.Services.MetadataArchiveBackupStatus.Complete, after.Status);
        Assert.Contains(before.Data!.Files, f => f.Path.EndsWith(old.FileName, StringComparison.Ordinal));
        Assert.DoesNotContain(after.Data!.Files, f => f.Path.EndsWith(old.FileName, StringComparison.Ordinal));
        var review = await fixture.Store.PreviewBackupRestoreAsync(fixture.Settings, before.Data, default);
        Assert.Equal(GogArchiveRestoreState.Conflict, Assert.Single(review.Entries, item => item.Path.EndsWith(old.FileName, StringComparison.Ordinal)).State);
        Assert.False(File.Exists(ReceiptPath(fixture, old)));
        Assert.Equal(next.GenerationId, Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts).GenerationId);
    }

    [Fact]
    public async Task CompletedRetirementDoesNotChangeOpenOrActiveUnrelatedReceipts()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1.0", "previous");
        var next = await fixture.Publish("11", "2.0", "replacement", [old]);
        var protectedOld = await fixture.Publish("22", "2.5.3", "Kingdom Two Crowns");
        var protectedNext = await fixture.Publish("22", "2.5.4", "new Kingdom Two Crowns", [protectedOld]);
        var dlc = await fixture.Publish("23", "2.5.4", "Call of Olympus", parent: "22", combinedInstallation: Guid.NewGuid());
        File.AppendAllText(fixture.PartPath(protectedOld), "changed");
        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, protectedNext, protectedOld)], () => true));
        var records = new[] { protectedOld, protectedNext, dlc }.ToDictionary(r => r.FileName,
            r => File.ReadAllBytes(ReceiptPath(fixture, r)));
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue);
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, next, old)], () => true));
        foreach (var r in new[] { protectedOld, protectedNext, dlc })
            Assert.Equal(records[r.FileName], File.ReadAllBytes(ReceiptPath(fixture, r)));
        Assert.False(File.Exists(ReceiptPath(fixture, old)));
        Assert.True(File.Exists(fixture.PartPath(next)));
    }

    [Theory]
    [InlineData(nameof(GogArchiveManifestCheckpoint.BeforeRename))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.AfterRename))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.BeforeDirectorySync))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.RemovalReceipt))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.RemovalFinished))]
    public async Task CompletedRetirementRecoversInNewProcess(string boundary)
    {
        using var fixture = new Fixture();
        var (old, next) = await PublishAdoptedPair(fixture, multipart: true);
        var preserve = fixture.Settings.ProtectExistingInstallers();
        var (preview, checkedPair) = await CheckPair(fixture.Store, preserve, old);
        Assert.Equal(GogArchiveCleanupRun.Finished,
            (await fixture.Store.RemoveCheckedGenerationAsync(preserve, preview, checkedPair, () => true, default)).Status);
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(fixture.Settings));
        var product = old.Assignment.ProductId;
        var child = await Run(boundary);
        Assert.True(child.Code == 73, child.Output);
        child = await Run("resume");
        Assert.True(child.Code == 0, child.Output);
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        Assert.Empty(overview.Issues);
        Assert.Equal(next.GenerationId, Assert.Single(overview.Receipts).GenerationId);
        Assert.Empty(fixture.Store.CheckLocalInventory(fixture.Settings, default).Findings);
        Assert.All(PartPaths(fixture, next), path => Assert.True(File.Exists(path)));

        async Task<(int Code, string Output)> Run(string step)
        {
            var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
                fixture.Root.RootPath, "completed-retirement", product, step }) info.ArgumentList.Add(argument);
            var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(info, TimeSpan.FromSeconds(60));
            return (code, stdout + stderr);
        }
    }

    internal static async Task<int> RunCompletedRetirementProbeAsync(string root, DownloadSettings settings, string product, string boundary)
    {
        await using var queue = new RemovalQueue(root, settings);
        var store = new GogArchiveManifestStore((phase, name) =>
        {
            if (phase.ToString() == boundary && (phase is GogArchiveManifestCheckpoint.RemovalReceipt or
                GogArchiveManifestCheckpoint.RemovalFinished || name == GogArchiveManifest.FileName))
                Environment.Exit(73);
        }, reserveCleanup: queue.Manager.ReserveRemoval, archiveUse: queue.Manager.GetArchiveUse);
        return await store.FinishCompletedRemovalsAsync(settings, [product], () => true) == GogArchiveCleanupRun.Finished ? 0 : 1;
    }

    [Fact]
    public async Task PrivateMount_CompletedRetirementResumesAfterConfirmedRemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true);
        var (old, next) = await PublishAdoptedPair(fixture, multipart: true);
        var preserve = fixture.Settings.ProtectExistingInstallers();
        var (preview, checkedPair) = await CheckPair(fixture.Store, preserve, old);
        Assert.Equal(GogArchiveCleanupRun.Finished,
            (await fixture.Store.RemoveCheckedGenerationAsync(preserve, preview, checkedPair, () => true, default)).Status);
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue, (phase, name) =>
        {
            if (phase == GogArchiveManifestCheckpoint.AfterRename && name == GogArchiveManifest.FileName)
                throw new IOException("Interrupted after journal publication");
        });
        Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, await store.FinishCompletedRemovalsAsync(fixture.Settings,
            [old.Assignment.ProductId], () => true));
        fixture.Unmount();
        fixture.Remount();
        store = CompactingStore(fixture, queue);
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.FinishCompletedRemovalsAsync(fixture.Settings,
            [old.Assignment.ProductId], () => true));
        Assert.Equal(next.GenerationId, Assert.Single((await store.LoadOverviewAsync(fixture.Settings)).Receipts).GenerationId);
    }

    [Fact]
    public async Task PrivateMount_CompletedRetirementLeavesReadOnlyAndUnavailableMediaUnchanged()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true);
        var (old, next) = await PublishAdoptedPair(fixture, multipart: true);
        var preserve = fixture.Settings.ProtectExistingInstallers();
        var (preview, checkedPair) = await CheckPair(fixture.Store, preserve, old);
        Assert.Equal(GogArchiveCleanupRun.Finished,
            (await fixture.Store.RemoveCheckedGenerationAsync(preserve, preview, checkedPair, () => true, default)).Status);
        var receipt = File.ReadAllBytes(ReceiptPath(fixture, old));
        var manifest = File.ReadAllBytes(Path.Combine(fixture.Archive, GogArchiveManifest.FileName));
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        var store = CompactingStore(fixture, queue);
        GogArchiveManifestTests.MountCommand("mount", ["-o", "remount,bind,ro", fixture.Archive]);
        try
        {
            Assert.NotEqual(GogArchiveCleanupRun.Finished, await store.FinishCompletedRemovalsAsync(fixture.Settings,
                [old.Assignment.ProductId], () => true));
            Assert.Equal(receipt, File.ReadAllBytes(ReceiptPath(fixture, old)));
            Assert.Equal(manifest, File.ReadAllBytes(Path.Combine(fixture.Archive, GogArchiveManifest.FileName)));
        }
        finally { GogArchiveManifestTests.MountCommand("mount", ["-o", "remount,bind,rw", fixture.Archive]); }
        fixture.Unmount();
        Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, await store.FinishCompletedRemovalsAsync(fixture.Settings,
            [old.Assignment.ProductId], () => true));
        fixture.Remount();
        Assert.Equal(receipt, File.ReadAllBytes(ReceiptPath(fixture, old)));
        Assert.Equal(manifest, File.ReadAllBytes(Path.Combine(fixture.Archive, GogArchiveManifest.FileName)));
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.FinishCompletedRemovalsAsync(fixture.Settings,
            [old.Assignment.ProductId], () => true));
        Assert.Equal(next.GenerationId, Assert.Single((await store.LoadOverviewAsync(fixture.Settings)).Receipts).GenerationId);
    }
}
