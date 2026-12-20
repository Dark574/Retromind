using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private const string OriginalExe = "setup_game_11.exe";
    private const string OriginalBin = "setup_game_11-1.bin";
    private static readonly GogOriginalVariant OriginalVariant = new(GogInstallPlatform.Windows, "en", "fixture-group");

    private static async Task<GogOriginalScope> ApproveParts(Fixture fixture, string id = "11", string? parent = null, bool twice = false)
    {
        var names = twice ? new[] { OriginalExe, "setup_game_11_1.2.exe" } : [OriginalExe];
        foreach (var name in names)
        {
            fixture.Root.CreateFile("Archive/Game/" + name, "old");
            fixture.Root.CreateFile("Archive/Game/" + Path.GetFileNameWithoutExtension(name) + "-1.bin", "part old");
        }
        var saved = await fixture.Store.SaveAsync(fixture.Settings, await fixture.Store.LoadAsync(fixture.Settings),
            new(id, "Game 11", "Game", parent, names.Select(n => new GogArchiveInstallerReference("Game", n)).ToImmutableArray()));
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
        var sets = await fixture.Store.ReadOriginalsAsync(fixture.Settings);
        Assert.All(sets, set => Assert.False(set.Protected));
        await fixture.Store.SeedHistoricalOriginalsAsync(fixture.Settings, sets.Select(s =>
            new GogOriginalSelection(s, GogOriginalDecisionKind.Approved, OriginalVariant)).ToArray());
        var scope = HistoricalScope(fixture.Settings, Guid.NewGuid(), [parent ?? id]);
        Assert.Equal(names.Length, scope!.Claims.Length);
        return scope;
    }

    private static DownloadJob ArchiveProof(Fixture f, GogArchivePackageReceipt receipt, GogOriginalScope scope,
        GogArchivePackageReceipt? previous = null)
    {
        var job = Completion(f.Settings, receipt, previous == null ? [] : [previous]);
        var order = job.ArchiveDownload! with { Reason = previous == null ? GogArchiveDownloadReason.ArchiveOffer :
            GogArchiveDownloadReason.UpdateVariant, OriginalScope = scope, CleanupInstallation = receipt.InstallCleanup?.Operation };
        Assert.True(order.IsValid);
        return job with { ArchiveDownload = order };
    }

    private static DownloadJob Installed(Fixture f, GogArchivePackageReceipt receipt, GogOriginalScope scope, string id) =>
        new(scope.Operation, "game", DownloadStore.Gog, DownloadKind.Update, receipt.PackageRevision, false, false, false,
            DownloadState.Completed, Platform: "windows", StoreGameId: id, ArchiveTarget: GogArchiveTarget.Capture(f.Settings),
            ArchiveInstallConsent: f.Settings.GogCleanupConsent, ArchiveInstallApplied: true, OriginalScope: scope);

    // A previous application version could already have persisted an unlink intent.
    // Build that document directly so the current publisher cannot grant new historical authority.
    private static async Task<GogArchivePackageReceipt> SeedHistoricalOriginalIntentAsync(Fixture fixture,
        GogArchivePackageReceipt receipt, GogArchivePackageReceipt? adopted = null)
    {
        var publication = Assert.IsType<GogOriginalPublication>(receipt.OriginalPublication);
        var decisions = await fixture.Store.ReadOriginalsAsync(fixture.Settings);
        var links = publication.Originals.ToBuilder();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        for (var index = 0; index < links.Count; index++)
        {
            var link = links[index];
            var decision = Assert.Single(decisions, set => set.Decision?.Revision == link.Revision).Decision!;
            var part = adopted == null
                ? decision.Parts.Select((file, i) => (file.Name, Index: i)).OrderBy(file => file.Name == link.Installer.FileName).First()
                : adopted.Files.Select((file, i) => (Name: file.RelativePath, Index: i)).OrderBy(file => file.Name == link.Installer.FileName).First();
            var progress = new GogArchiveCleanupProgress(publication.Operation, receipt.GenerationId, receipt.CleanupConsent!.Value,
                false, [new(part.Index, GogArchiveCleanupStepState.Pending, OriginalFile: adopted == null ? part.Name : null)],
                OriginalRevision: link.Revision);
            if (adopted == null)
                links[index] = link with { Progress = progress };
            else
                EditReceipt(fixture, adopted, json => json["cleanup"] = JsonSerializer.SerializeToNode(progress, options));
        }
        publication = publication with { QueueCompleted = true, Originals = links.ToImmutable() };
        EditReceipt(fixture, receipt, json => json["originalPublication"] = JsonSerializer.SerializeToNode(publication, options));
        return receipt with { OriginalPublication = publication };
    }

    [Fact]
    public async Task OriginalReplacement_FirstDownloadVerifiesTwoSetsAndReplacementOnceAndPreservesHistory()
    {
        using var f = new Fixture();
        var scope = await ApproveParts(f, twice: true);
        var mod = f.Root.CreateFile("Archive/Game/mod.exe", "user");
        var waiting = await f.Store.PreviewReviewedCleanupAsync(f.Settings, default);
        Assert.Equal(2, waiting.Originals.Count);
        Assert.All(waiting.Originals, row =>
        {
            Assert.Equal("Protected", row.State);
            Assert.Equal("Cleanup.Reason.NoCurrentConsent", row.Reason);
        });
        var receipt = await f.Publish("11", "current", "new", originalOrder: scope);
        var proof = ArchiveProof(f, receipt, scope);
        Assert.Equal(2, receipt.OriginalPublication!.Originals.Length);
        Assert.True(DownloadQueueStore.IsValid(proof));
        Assert.Equal(GogArchiveCleanupRun.Finished, await f.Store.RunCleanupAsync(f.Settings, [], () => true));
        Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalExe)));
        var checkedParts = new List<string>();
        var store = new GogArchiveManifestStore((eventId, file) =>
        {
            if (eventId == GogArchiveManifestCheckpoint.CleanupFileChecked) checkedParts.Add(file);
        });
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(f.Settings, [proof], () => true));
        var handoff = await store.RunCompletionCleanupAsync(f.Settings, [proof], [], () => true);
        Assert.Equal(GogArchiveCleanupRun.Finished, handoff.Status);
        Assert.Empty(checkedParts);
        Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalExe)));
        Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalBin)));
        Assert.Equal("user", File.ReadAllText(mod));
        Assert.Equal("new", File.ReadAllText(f.PartPath(receipt)));
        Assert.Equal(GogArchiveCleanupRun.Finished, (await store.RunCompletionCleanupAsync(f.Settings, [proof], [], () => true)).Status);
        Assert.Empty(checkedParts);
        var done = await store.PreviewReviewedCleanupAsync(f.Settings, default);
        Assert.Empty(done.Overview.Issues);
        Assert.All(done.Overview.Receipts, item => Assert.Null(item.OriginalPublication));
    }

    [Fact]
    public async Task OriginalReplacement_OfflineInstallerFromTheGameQueueUsesItsOwnDurableDownloadCompletion()
    {
        using var f = new Fixture();
        var scope = await ApproveParts(f);
        var job = new DownloadJob(scope.Operation, "game", DownloadStore.Gog, DownloadKind.OfflineInstaller, "", false, false,
            false, DownloadState.Queued, Platform: "windows", StoreGameId: "11", ArchiveTarget: GogArchiveTarget.Capture(f.Settings),
            ArchiveInstallConsent: f.Settings.GogCleanupConsent, OriginalScope: scope);
        var previous = await f.Publish("11", "1.0", "previous download");
        var next = await f.Publish("11", "2.0", "new", installAuthorization: new(scope.Operation, job.ArchiveTarget!, job.ArchiveInstallConsent!.Value, scope, GogOriginalCompletion.QueuedDownload));
        Assert.Equal(GogOriginalCompletion.QueuedDownload, next.OriginalPublication!.Completion);
        var complete = job with { State = DownloadState.Completed, Revision = next.PackageRevision, PublishedArchiveGeneration = next.GenerationId };
        Assert.True(DownloadQueueStore.IsValid(complete));
        await f.Store.RunCleanupAsync(f.Settings, [job], () => true);
        Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalExe)));
        var handoff = await f.Store.RunCompletionCleanupAsync(f.Settings, [complete], [], () => true);
        Assert.Equal(GogArchiveCleanupRun.Finished, handoff.Status);
        Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalExe)));
        Assert.True(File.Exists(f.PartPath(previous)));
        Assert.True(File.Exists(f.PartPath(next)));
        Assert.Null(Assert.Single((await f.Store.LoadOverviewAsync(f.Settings)).Receipts,
            receipt => receipt.GenerationId == next.GenerationId).OriginalPublication);
    }

    [Fact]
    public async Task OriginalReplacement_RealQueuePersistsThePlannedGrantAndTheSuccessfulPublication()
    {
        using var f = new Fixture();
        await ApproveParts(f);
        var queuePath = f.Root.GetPath("queue", "downloads.json");
        using (var seed = new DownloadQueueStore(queuePath))
        {
            seed.Load();
            seed.Save([new(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.OfflineInstaller, "", false, false, false,
                DownloadState.Queued, Platform: "windows", StoreGameId: "11", ArchiveTarget: GogArchiveTarget.Capture(f.Settings),
                ArchiveInstallConsent: f.Settings.GogCleanupConsent, AwaitingFirstStart: true)]);
        }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System);
        manager.Changed += () =>
        {
            if (manager.Snapshot().Any(row => row.Job.State == DownloadState.Completed)) done.TrySetResult();
        };
        manager.Start(f.Settings, async (execution, _) =>
        {
            var next = await f.Publish("11", "current", "new", installAuthorization: execution.Job.ArchiveInstallAuthorization);
            return new DownloadOutcome(DownloadState.Completed, ResolvedRevision: next.PackageRevision,
                PublishedArchiveGeneration: next.GenerationId);
        }, archiveHandoff: async (selection, entries, installs, current, stagingReceiptReplacing) =>
        {
            var run = await f.Store.RunCompletionCleanupAsync(selection, entries, installs, current, stagingReceiptReplacing: stagingReceiptReplacing);
            return run;
        });
        try
        {
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { await manager.StopAsync(); manager.Release(); }
        using var queue = new DownloadQueueStore(queuePath);
        var recorded = Assert.Single(queue.Load().Jobs);
        Assert.Equal(DownloadState.Completed, recorded.State);
        Assert.Null(recorded.OriginalScope);
        Assert.True(recorded.PublicationBased);
        Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalExe)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginalReplacement_RemovingCompletedQueueHistoryWhileArchiveIsBusyRetainsCompletion(bool capacity)
    {
        using var f = new Fixture();
        await ApproveParts(f);
        var path = f.Root.GetPath("queue", "downloads.json");
        using (var seed = new DownloadQueueStore(path))
        {
            seed.Load();
            var jobs = capacity ? Enumerable.Range(1, DownloadQueueStore.Capacity - 1).Select(index => new DownloadJob(
                Guid.NewGuid(), "paused-" + index, DownloadStore.Gog, DownloadKind.Update, "", false, false, false,
                DownloadState.Paused)).ToList() : [];
            jobs.Add(new(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.OfflineInstaller, "", false, false, false,
                DownloadState.Queued, Platform: "windows", StoreGameId: "11", ArchiveTarget: GogArchiveTarget.Capture(f.Settings),
                ArchiveInstallConsent: f.Settings.GogCleanupConsent, AwaitingFirstStart: true));
            seed.Save(jobs);
        }
        var blocked = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        FileStream? lease = null;
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Changed += () =>
        {
            var completed = manager.Snapshot().FirstOrDefault(row => row.Job.State == DownloadState.Completed);
            if (completed.Job != null) blocked.TrySetResult(completed.Job.Id);
        };
        manager.Start(f.Settings, async (execution, _) =>
        {
            var next = await f.Publish("11", "current", "new", installAuthorization: execution.Job.ArchiveInstallAuthorization);
            lease = File.Open(Path.Combine(f.Archive, GogArchiveManifest.LeaseName), FileMode.Open, FileAccess.ReadWrite);
            Assert.True(Retromind.Helpers.LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(lease));
            return new DownloadOutcome(DownloadState.Completed, ResolvedRevision: next.PackageRevision,
                PublishedArchiveGeneration: next.GenerationId);
        }, archiveHandoff: async (selection, entries, installs, current, stagingReceiptReplacing) =>
        {
            var run = await f.Store.RunCompletionCleanupAsync(selection, entries, installs, current, stagingReceiptReplacing: stagingReceiptReplacing);
            if (run.Status == GogArchiveCleanupRun.Busy && entries.SingleOrDefault() is { } job)
                blocked.TrySetResult(job.Id);
            return run;
        });
        var original = f.Root.GetPath("Archive/Game/" + OriginalExe);
        try
        {
            var completed = await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (capacity)
            {
                manager.ToggleQueuePause();
                Assert.True(await manager.EnqueueAsync("queued-to-capacity", DownloadStore.Gog, DownloadKind.Update));
                var next = Assert.Single(manager.Snapshot(), row => row.Job.ItemId == "queued-to-capacity").Job;
                Assert.True(manager.Change(next.Id, DownloadAction.Pause));
                manager.ToggleQueuePause();
                Assert.Equal(DownloadQueueStore.Capacity, manager.Snapshot().Length);
            }
            else
                Assert.True(manager.Change(completed, DownloadAction.Remove));
            Assert.DoesNotContain(manager.Snapshot(), row => row.Job.Id == completed);
            Assert.True(File.Exists(original));
        }
        finally { await manager.StopAsync(); manager.Release(); lease?.Dispose(); }

        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(f.Settings, (_, _) => throw new InvalidOperationException("The finished download must not run again."),
            archiveHandoff: async (selection, entries, installs, current, stagingReceiptReplacing) =>
            {
                var run = await f.Store.RunCompletionCleanupAsync(selection, entries, installs, current, stagingReceiptReplacing: stagingReceiptReplacing);
                resumed.TrySetResult();
                return run;
            });
        try { await resumed.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await manager.StopAsync(); manager.Release(); }
        Assert.True(File.Exists(original));
        using var persisted = new DownloadQueueStore(path);
        Assert.Empty(persisted.Load().PendingArchiveJobs!);
    }

    [Fact]
    public async Task OriginalReplacement_CrashAfterUnlinkNeverTurnsAnUncertainPartIntoAConfirmedRemoval()
    {
        using var f = new Fixture();
        var scope = await ApproveParts(f);
        var next = await f.Publish("11", "first", "replacement", originalOrder: scope);
        next = await SeedHistoricalOriginalIntentAsync(f, next);
        var interrupted = new GogArchiveManifestStore((eventId, _) =>
        {
            if (eventId == GogArchiveManifestCheckpoint.CleanupUnlinked) throw new OperationCanceledException();
        });
        Assert.Equal(GogArchiveCleanupRun.Protected, await interrupted.RunCleanupAsync(f.Settings,
            [ArchiveProof(f, next, scope)], () => true));
        await f.Store.RunCleanupAsync(f.Settings, [], () => true);
        var journal = Assert.Single((await f.Store.LoadOverviewAsync(f.Settings)).Receipts).OriginalPublication!.Originals.Single().Progress!;
        Assert.Equal(GogArchiveCleanupStepState.Uncertain, Assert.Single(journal.Steps).State);
        var later = await f.Publish("11", "second", "another replacement", originalOrder: scope);
        Assert.True(File.Exists(f.PartPath(later)));
        await f.Store.RunCleanupAsync(f.Settings, [], () => true);
        Assert.True(await CleanupPartRetained(f, f.Root.GetPath("Archive/Game/" + OriginalExe)));
    }

    [Fact]
    public async Task OriginalReplacement_InterruptedIntentWithoutFileEvidenceCannotResumeByName()
    {
        using var fixture = new Fixture();
        var scope = await ApproveParts(fixture);
        var replacement = await fixture.Publish("11", "first", "replacement", originalOrder: scope);
        replacement = await SeedHistoricalOriginalIntentAsync(fixture, replacement);
        var stopped = new GogArchiveManifestStore((eventId, _) =>
        {
            if (eventId == GogArchiveManifestCheckpoint.CleanupIntentSaved) throw new OperationCanceledException();
        });
        Assert.Equal(GogArchiveCleanupRun.Protected, await stopped.RunCleanupAsync(fixture.Settings,
            [ArchiveProof(fixture, replacement, scope)], () => true));
        var decisionPath = Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile);
        var old = File.ReadAllBytes(decisionPath);
        File.Delete(decisionPath);
        var reopened = await new GogArchiveManifestStore().RefreshReviewedCleanupAsync(fixture.Settings, default);
        var progress = Assert.Single(reopened.Originals).Progress!;
        Assert.Equal(GogArchiveCleanupStepState.Uncertain, Assert.Single(progress.Steps).State);
        File.WriteAllBytes(decisionPath, old);

        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        var after = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        Assert.Null(Assert.Single(after.Originals).RetryRevision);
        Assert.True(File.Exists(fixture.Root.GetPath("Archive/Game/" + OriginalExe)));
        Assert.True(File.Exists(fixture.Root.GetPath("Archive/Game/" + OriginalBin)));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
    }

    [Fact]
    public async Task OriginalReplacement_AdoptedReceiptIsTheSourceJournalForAnArchiveUpdate()
    {
        using var f = new Fixture();
        var old = await f.AdoptInPlace();
        var set = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings));
        await f.Store.SeedHistoricalOriginalsAsync(f.Settings, [new(set, GogOriginalDecisionKind.Approved, set.ProvenVariant)]);
        var scope = HistoricalScope(f.Settings, Guid.NewGuid(), ["11"])!;
        var next = await f.Publish("11", "current", "new", [old], GogInstallPlatform.Linux, originalOrder: scope);
        next = await SeedHistoricalOriginalIntentAsync(f, next, old);
        Assert.Equal(GogArchiveCleanupRun.Finished, await f.Store.RunCleanupAsync(f.Settings, [ArchiveProof(f, next, scope, old)], () => true));
        var archived = Assert.Single((await f.Store.LoadOverviewAsync(f.Settings)).Receipts, r => r.GenerationId == old.GenerationId);
        Assert.Equal(scope.Claims.Single().Revision, archived.Cleanup!.OriginalRevision);
        Assert.True(archived.IsFullyRemoved);
        Assert.False(File.Exists(f.PartPath(old)));
        Assert.Equal("new", File.ReadAllText(f.PartPath(next)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginalReplacement_HistoricalApprovalCannotExecuteAPreviouslyPinnedOrder(bool adopted)
    {
        using var f = new Fixture();
        GogArchivePackageReceipt? previous = null;
        GogOriginalScope scope;
        if (adopted)
        {
            previous = await f.AdoptInPlace();
            var set = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings));
            await f.Store.SeedHistoricalOriginalsAsync(f.Settings, [new(set, GogOriginalDecisionKind.Approved, set.ProvenVariant)]);
            scope = Assert.IsType<GogOriginalScope>(HistoricalScope(f.Settings, Guid.NewGuid(), ["11"]));
        }
        else
            scope = await ApproveParts(f);
        var original = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings));
        var next = await f.Publish("11", "current", "new", previous == null ? [] : [previous],
            original.Platform, originalOrder: scope);
        var proof = ArchiveProof(f, next, scope, previous);

        var path = Path.Combine(f.Archive, GogArchiveManifestStore.OriginalsFile);
        var document = GogOriginalDecisionCompatibilityTests.ReadDocument(path);
        GogOriginalDecisionCompatibilityTests.MakeHistorical(document, original.Key.Installer.FileName,
            GogOriginalDecisionCompatibilityTests.Fingerprint(f.Archive, await f.Store.LoadAsync(f.Settings), original));
        GogOriginalDecisionCompatibilityTests.WriteDocument(path, document);
        var historicalBytes = File.ReadAllBytes(path);
        Assert.Null(HistoricalScope(f.Settings, Guid.NewGuid(), ["11"]));
        Assert.Equal(GogOriginalApprovalStatus.ReconfirmationRequired,
            Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings)).ApprovalStatus);
        var part = previous == null ? Path.Combine(f.Archive, "Game", OriginalExe) : f.PartPath(previous);
        using var watch = new GogArchiveManifestTests.OpenMonitor([part]);
        var preview = await f.Store.PreviewReviewedCleanupAsync(f.Settings, default);
        Assert.DoesNotContain(preview.ManualRows, row => row.Installer == original.Key.Installer);
        Assert.Contains(preview.Originals, row => row.Key == original.Key && row.Reason == "Original.ReconfirmationRequired" &&
            row.RetryRevision == null);
        await f.Store.RunCleanupAsync(f.Settings, [proof], () => true);
        Assert.True(File.Exists(part));
        Assert.False(watch.HasActivity());
        Assert.Equal(historicalBytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("queued")]
    [InlineData("dlc")]
    [InlineData("reapply")]
    [InlineData("combined")]
    public async Task OriginalReplacement_OnlyDurableGameAndDlcCompletionsEnableRemoval(string pathway)
    {
        using var f = new Fixture();
        var parent = pathway is "dlc" or "reapply" ? "22" : null;
        var scope = await ApproveParts(f, parent: parent);
        var queued = pathway is "queued" or "reapply";
        var auth = new GogArchiveInstallAuthorization(scope.Operation, GogArchiveTarget.Capture(f.Settings), f.Settings.GogCleanupConsent!.Value,
            scope, pathway == "reapply" ? GogOriginalCompletion.ReappliedDlc :
                queued ? GogOriginalCompletion.QueuedInstallation : GogOriginalCompletion.DirectInstallation);
        var combined = pathway == "combined";
        var order = combined ? scope with { Operation = Guid.NewGuid() } : null;
        var next = await f.Publish("11", "current", "new", parent: parent, installAuthorization: combined ? null : auth,
            originalOrder: order, combinedInstallation: combined ? scope.Operation : null);
        var job = Installed(f, next, scope, pathway == "reapply" ? parent! : "11");
        var archives = order == null ? Array.Empty<DownloadJob>() : new[] { ArchiveProof(f, next, order) };
        await f.Store.RunCleanupAsync(f.Settings, [.. archives, job with { State = DownloadState.Cancelled }], () => true);
        var original = f.Root.GetPath("Archive/Game/" + OriginalExe);
        Assert.True(File.Exists(original));
        var jobs = archives.Append(job).ToArray();
        var run = await f.Store.RunCompletionCleanupAsync(f.Settings, jobs, [], () => true);
        Assert.Equal(GogArchiveCleanupRun.Finished, run.Status);
        Assert.True(File.Exists(original));
        Assert.Equal("new", File.ReadAllText(f.PartPath(next)));
        var stored = Assert.Single((await f.Store.LoadOverviewAsync(f.Settings)).Receipts);
        Assert.Null(stored.InstallCleanup);
        Assert.Null(stored.OriginalPublication);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("damaged replacement")]
    [InlineData("language")]
    [InlineData("platform")]
    [InlineData("group")]
    [InlineData("identical")]
    [InlineData("old job")]
    [InlineData("revoked")]
    [InlineData("reused")]
    public async Task OriginalReplacement_UnsafeOrUnplannedSetsStayIntact(string scenario)
    {
        using var f = new Fixture();
        var scope = await ApproveParts(f);
        var settings = f.Settings;
        if (scenario == "reused") await f.Publish("11", "current", "new");
        var next = await f.Publish("11", "current", scenario == "identical" ? "old" : "new",
            platform: scenario == "platform" ? GogInstallPlatform.Linux : GogInstallPlatform.Windows,
            language: scenario == "language" ? "de" : "en", group: scenario == "group" ? "other" : "fixture-group",
            originalOrder: scenario == "old job" ? null : scope);
        var original = f.Root.GetPath("Archive/Game/" + OriginalExe);
        var bin = f.Root.GetPath("Archive/Game/" + OriginalBin);
        if (scenario == "edit") File.WriteAllText(original, "NEW");
        if (scenario == "missing") File.Delete(original);
        if (scenario == "extra") f.Root.CreateFile("Archive/Game/setup_game_11-2.bin", "other");
        if (scenario == "damaged replacement") File.WriteAllText(f.PartPath(next), "bad");
        if (scenario == "revoked")
        {
            var set = Assert.Single(await f.Store.ReadOriginalsAsync(settings), s => s.Decision != null);
            await f.Store.RevokeOriginalAsync(settings, set);
        }
        var proof = next.OriginalPublication == null ? Completion(settings, next) : ArchiveProof(f, next, scope);
        var before = f.PayloadSnapshot();
        Assert.Equal(GogArchiveCleanupRun.Finished, await f.Store.RunCleanupAsync(settings, [proof], () => true));
        Assert.Equal(before, f.PayloadSnapshot());
        Assert.True(File.Exists(bin));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginalReplacement_InterruptedSetResumesOnlyUnderTheSameLiveGrant(bool revoke)
    {
        using var f = new Fixture();
        var scope = await ApproveParts(f);
        var next = await f.Publish("11", "release", "replacement", originalOrder: scope);
        next = await SeedHistoricalOriginalIntentAsync(f, next);
        var proof = ArchiveProof(f, next, scope);
        using var cancel = new CancellationTokenSource();
        var store = new GogArchiveManifestStore((eventId, _) =>
        {
            if (eventId == GogArchiveManifestCheckpoint.CleanupResultSaved) cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RunCleanupAsync(f.Settings, [proof], () => true, ct: cancel.Token));
        var original = f.Root.GetPath("Archive/Game/" + OriginalExe);
        Assert.True(await CleanupPartRetained(f, original));
        Assert.False(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalBin)));
        if (revoke)
        {
            var set = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings), s => s.Decision != null);
            await f.Store.RevokeOriginalAsync(f.Settings, set);
        }
        var retry = scope.Claims[0].Revision.ToString("N");
        var result = await f.Store.RunCleanupAsync(f.Settings, [], () => true, retry: retry);
        Assert.Equal(revoke ? GogArchiveCleanupRun.Protected : GogArchiveCleanupRun.Finished, result);
        await f.Store.RunCleanupAsync(f.Settings, [], () => true);
        Assert.Equal(revoke, await CleanupPartRetained(f, original));
        Assert.Equal("replacement", File.ReadAllText(f.PartPath(next)));
    }

    [Fact]
    public async Task OriginalReplacement_RegrantDuringDownloadDoesNotAuthorizeEarlierPlansOrRestoredReceipts()
    {
        using var f = new Fixture();
        var scope = await ApproveParts(f);
        var next = await f.Publish("11", "first", "replacement", originalOrder: scope);
        var proof = ArchiveProof(f, next, scope);
        var backup = (await f.Store.CaptureBackupAsync(f.Settings, () => DateTimeOffset.UtcNow, default)).Data!;
        var set = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings), s => s.Decision != null);
        await f.Store.RevokeOriginalAsync(f.Settings, set);
        set = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings), s => s.Decision != null);
        await f.Store.SeedHistoricalOriginalsAsync(f.Settings, [new(set, GogOriginalDecisionKind.Approved, OriginalVariant)]);
        Assert.NotEqual(scope.Claims[0].Revision, HistoricalScope(f.Settings, Guid.NewGuid(), ["11"])!.Claims[0].Revision);
        var original = f.Root.GetPath("Archive/Game/" + OriginalExe);
        await f.Store.RunCleanupAsync(f.Settings, [proof], () => true);
        Assert.True(File.Exists(original));
        File.Delete(Path.Combine(f.Archive, next.Assignment.RelativePath, next.FileName));
        var plan = await f.Store.PreviewBackupRestoreAsync(f.Settings, backup, default);
        var entry = Assert.Single(plan.Entries, x => x.Path.EndsWith(next.FileName, StringComparison.Ordinal));
        var result = await f.Store.RestoreBackupAsync(f.Settings, plan, [entry.Key], default);
        Assert.Equal(GogArchiveRestoreStatus.Finished, result.Status);
        Assert.Null(Assert.Single((await f.Store.LoadOverviewAsync(f.Settings)).Receipts).OriginalPublication);
        await f.Store.RunCleanupAsync(f.Settings, [proof], () => true);
        Assert.True(File.Exists(original));
    }

    [Fact]
    public async Task OriginalReplacement_ChecksAuthorityAfterDurableIntentBeforeUnlink()
    {
        using var f = new Fixture();
        var scope = await ApproveParts(f);
        var next = await f.Publish("11", "current", "new", originalOrder: scope);
        next = await SeedHistoricalOriginalIntentAsync(f, next);
        var proof = ArchiveProof(f, next, scope);
        var store = new GogArchiveManifestStore((eventId, _) =>
        {
            if (eventId == GogArchiveManifestCheckpoint.CleanupIntentSaved)
                File.Delete(Path.Combine(f.Archive, GogArchiveManifestStore.OriginalsFile));
        });
        await store.RunCleanupAsync(f.Settings, [proof], () => true);
        Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalExe)));
        Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalBin)));
        var preview = await f.Store.PreviewReviewedCleanupAsync(f.Settings, default);
        Assert.Equal("Original.NoAuthority", Assert.Single(preview.Originals).Reason);
    }

    [Fact]
    public async Task OriginalReplacement_RevocationYieldsTheActiveLeaseBeforeTheNextFile()
    {
        using var f = new Fixture();
        var scope = await ApproveParts(f);
        var original = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings));
        var next = await f.Publish("11", "current", "new", originalOrder: scope);
        next = await SeedHistoricalOriginalIntentAsync(f, next);
        var proof = ArchiveProof(f, next, scope);
        var firstRemoved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var withdrawing = new ManualResetEventSlim();
        var store = new GogArchiveManifestStore((eventId, _) =>
        {
            if (eventId == GogArchiveManifestCheckpoint.CleanupResultSaved)
            {
                firstRemoved.TrySetResult();
                Assert.True(withdrawing.Wait(TimeSpan.FromSeconds(10)));
            }
            if (eventId == GogArchiveManifestCheckpoint.OriginalWithdrawalRequested) withdrawing.Set();
        });
        var cleanup = store.RunCleanupAsync(f.Settings, [proof], () => true);
        await firstRemoved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await store.RevokeOriginalAsync(f.Settings, original);
        Assert.Equal(GogArchiveCleanupRun.Protected, await cleanup);
        Assert.True(await CleanupPartRetained(f, f.Root.GetPath("Archive/Game/" + OriginalExe)));
        Assert.False(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalBin)));
        Assert.Equal(GogOriginalDecisionKind.Revoked, Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings),
            s => s.Decision != null).Decision!.Kind);
    }

    [Fact]
    public async Task PrivateMount_OriginalReplacementProtectsChangedMediumAndResumesSameConfirmedVolume()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var f = new Fixture(useMount: true);
        var scope = await ApproveParts(f);
        var next = await f.Publish("11", "current", "new", originalOrder: scope);
        next = await SeedHistoricalOriginalIntentAsync(f, next);
        var proof = ArchiveProof(f, next, scope);
        f.Unmount();
        Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, await f.Store.RunCleanupAsync(f.Settings, [proof], () => true));
        Assert.True(File.Exists(f.Root.GetPath("Disk/Game/" + OriginalExe)));
        f.Remount();
        var status = await f.Store.RunCleanupAsync(f.Settings, [proof], () => true);
        Assert.Equal(GogArchiveCleanupRun.Finished, status);
        Assert.Equal(f.Settings.GogCleanupFileSystem == null, File.Exists(f.Root.GetPath("Archive/Game/" + OriginalExe)));
    }

    [Fact]
    public async Task PrivateMount_PendingCompletionResumesAfterTheConfirmedArchiveReturns()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var f = new Fixture(useMount: true);
        var scope = await ApproveParts(f);
        var replacement = await f.Publish("11", "current", "new", originalOrder: scope);
        var path = f.Root.GetPath("queue", "downloads.json");
        using (var seed = new DownloadQueueStore(path))
        {
            seed.Load();
            seed.Save([], pendingArchiveJobs: [ArchiveProof(f, replacement, scope)]);
        }
        f.Unmount();
        var foreignFile = f.Root.CreateFile("Archive/Game/" + OriginalExe, "fallback file");
        var unavailable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), new ArchiveProbeClock());
        manager.Start(f.Settings, (_, _) => throw new InvalidOperationException("The finished download must not run again."),
            archiveHandoff: async (settings, jobs, installs, current, stagingReceiptReplacing) =>
            {
                var run = await f.Store.RunCompletionCleanupAsync(settings, jobs, installs, current, stagingReceiptReplacing: stagingReceiptReplacing);
                if (run.Status == GogArchiveCleanupRun.VolumeUnavailable) unavailable.TrySetResult();
                if (run.Jobs.Count > 0) acknowledged.TrySetResult();
                return run;
            });
        try
        {
            await unavailable.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("fallback file", File.ReadAllText(foreignFile));
            Assert.True(File.Exists(f.Root.GetPath("Disk/Game/" + OriginalExe)));
            f.Remount();
            await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalExe)));
            Assert.Equal("new", File.ReadAllText(f.PartPath(replacement)));
        }
        finally { await manager.StopAsync(); manager.Release(); }
        f.Unmount();
        Assert.Equal("fallback file", File.ReadAllText(foreignFile));
        using var queue = new DownloadQueueStore(path);
        Assert.Empty(queue.Load().PendingArchiveJobs!);
    }

    private sealed class ArchiveProbeClock : TimeProvider
    {
        private readonly long _started = global::System.Diagnostics.Stopwatch.GetTimestamp();
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch +
            global::System.Diagnostics.Stopwatch.GetElapsedTime(_started) * 100;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, dueTime / 100, period);
    }
}
