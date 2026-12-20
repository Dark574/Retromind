using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task HistoricalAdministration_OriginalPreflightCannotStartPhysicalRemovalOnRetry()
    {
        using var fixture = new Fixture();
        var scope = await ApproveParts(fixture);
        var replacement = await fixture.Publish("11", "2.0", "replacement", originalOrder: scope);
        replacement = await SeedHistoricalOriginalIntentAsync(fixture, replacement);
        EditReceipt(fixture, replacement, json => json["originalPublication"]!["originals"]![0]!["progress"]!["steps"]![0]!["state"] =
            (int)GogArchiveCleanupStepState.Changed);
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var original = Assert.Single(preview.Originals);
        Assert.Null(original.RetryRevision);
        Assert.Equal("Cleanup.Reason.NoCurrentConsent", original.Reason);
        using var monitor = new GogArchiveManifestTests.OpenMonitor([fixture.Root.GetPath("Archive/Game/" + OriginalExe),
            fixture.Root.GetPath("Archive/Game/" + OriginalBin), fixture.PartPath(replacement)]);
        Assert.Equal(GogArchiveCleanupRun.Protected, await fixture.Store.RunCleanupAsync(fixture.Settings,
            [ArchiveProof(fixture, replacement, scope)], () => true, scope.Claims.Single().Revision.ToString("N")));
        Assert.True(File.Exists(fixture.Root.GetPath("Archive/Game/" + OriginalExe)));
        Assert.True(File.Exists(fixture.Root.GetPath("Archive/Game/" + OriginalBin)));
        Assert.False(monitor.HasActivity());
    }

    [Fact]
    public async Task HistoricalAdministration_CompletedOldDownloadDoesNotAppearEligibleForNewRemoval()
    {
        using var fixture = new Fixture();
        var previous = await fixture.Publish("11", "1.0", "previous");
        var replacement = await fixture.Publish("11", "2.0", "replacement", [previous], historicalReceipt: true);
        var job = Completion(fixture.Settings, replacement, previous);
        var proof = new GogArchiveDownloadCompletion(job.Id, [previous.GenerationId]);
        EditReceipt(fixture, replacement, json => json["downloadCompletion"] =
            System.Text.Json.JsonSerializer.SerializeToNode(proof, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        Assert.Empty(preview.Overview.Issues);
        var row = Find(preview, previous);
        Assert.False(row.IsCandidate);
        Assert.Equal(GogArchiveCleanupReason.NoCurrentConsent, row.Reason);
        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings, [job], () => true));
        Assert.True(File.Exists(fixture.PartPath(previous)));
        Assert.Equal(GogArchiveCleanupRun.Finished, (await fixture.Store.RunCompletionCleanupAsync(fixture.Settings,
            [job], [], () => true)).Status);
        var stored = Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts,
            receipt => receipt.GenerationId == replacement.GenerationId);
        Assert.Null(stored.DownloadCompletion);
        Assert.Null(stored.CleanupConsent);
        Assert.True(File.Exists(fixture.PartPath(previous)));
    }

    [Fact]
    public async Task HistoricalAdministration_QueueReadRetiresScopesAndKeepsActualPreparedSource()
    {
        using var fixture = new Fixture();
        var scope = await ApproveParts(fixture);
        var receipt = await fixture.Publish("11", "2.0", "new archive bytes", historicalReceipt: true);
        var component = GogArchiveManifestStore.CaptureLocalArchiveComponent(receipt, "Game", "2.0");
        var target = GogArchiveTarget.Capture(fixture.Settings);
        var owner = new DownloadJob(scope.Operation, "game", DownloadStore.Gog, DownloadKind.Update, component.Revision,
            false, false, false, DownloadState.InstallationPending, PayloadReady: true, Platform: component.Platform,
            StoreGameId: component.Product, PayloadRevision: component.Payload, ArchiveTarget: target,
            ArchiveInstallConsent: fixture.Settings.GogCleanupConsent, OriginalScope: scope, GogPlan: new(1, component));
        var order = new GogArchiveDownload(target, new string('A', 64), new("11", "Game", null), null,
            receipt.Assignment.RelativePath, receipt.Platform, receipt.Language!, receipt.GroupId!,
            receipt.PackageRevision, [receipt.GenerationId], GogArchiveDownloadReason.UpdateVariant,
            fixture.Settings.GogCleanupConsent, owner.Id, scope);
        var archive = new DownloadJob(Guid.NewGuid(), "archive-11", DownloadStore.Gog, DownloadKind.OfflineInstaller,
            order.ProviderRevision, false, false, false, DownloadState.Queued, Platform: component.Platform,
            StoreGameId: order.Product.Id, ArchiveTarget: target, ArchiveDownload: order);
        Assert.True(DownloadQueueStore.IsValid(owner));
        Assert.True(DownloadQueueStore.IsValid(archive));

        var path = fixture.Root.GetPath("legacy-queue", "downloads.json");
        using (var queue = new DownloadQueueStore(path))
        {
            queue.Load();
            queue.Save([owner, archive], isPaused: true);
        }
        byte[]? first = null;
        for (var reopening = 0; reopening < 2; reopening++)
        {
            var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
            manager.Start(fixture.Settings, (_, _) => throw new InvalidOperationException("The queue remains paused."));
            try
            {
                Assert.False(manager.PersistenceFailed);
                var jobs = manager.Snapshot().Select(row => row.Job).ToArray();
                var prepared = Assert.Single(jobs, job => job.Id == owner.Id);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(owner.GogPlan), System.Text.Json.JsonSerializer.Serialize(prepared.GogPlan));
                Assert.True(prepared.KeepsPreparedGogSources);
                Assert.True(prepared.PublicationBased);
                Assert.Null(prepared.OriginalScope);
                Assert.Null(prepared.ArchiveInstallConsent);
                var download = Assert.Single(jobs, job => job.Id == archive.Id).ArchiveDownload!;
                Assert.True(download.PublicationBased);
                Assert.Null(download.CleanupInstallation);
                Assert.Null(download.OriginalScope);
                Assert.Null(download.CleanupConsent);
                Assert.Equal(order.Generations.ToArray(), download.Generations.ToArray());
                var key = new ArchivePackageKey(DownloadStore.Gog, receipt.ArchiveId, receipt.Assignment.ProductId,
                    receipt.GenerationId, receipt.PackageRevision);
                Assert.Equal(ArchiveUse.PendingInstallation, manager.GetManualArchiveUse(key));
            }
            finally
            {
                await manager.StopAsync();
                manager.Release();
            }
            var bytes = File.ReadAllBytes(path);
            if (first == null) first = bytes;
            else Assert.Equal(first, bytes);
        }
        Assert.True(File.Exists(fixture.PartPath(receipt)));
        Assert.True(File.Exists(fixture.Root.GetPath("Archive/Game/" + OriginalExe)));
    }
}
