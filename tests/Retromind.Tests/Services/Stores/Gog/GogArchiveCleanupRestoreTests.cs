using System.Text.Json.Nodes;
using Retromind.Services;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestorePreservesRemovedGenerationHistoryWithOrWithoutItsDirectory(bool keepDirectory)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "previous", legacyLayout: true);
        var replacement = await fixture.Publish("11", "2", "replacement", [old]);
        var source = Path.Combine(fixture.Archive, old.SourceDirectory);
        if (keepDirectory)
            File.WriteAllText(Path.Combine(source, "notes.txt"), "keep these notes");

        var before = await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, before.Status);
        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, replacement, old)], () => true));
        Assert.False(File.Exists(fixture.PartPath(old)));
        Assert.Equal(keepDirectory, Directory.Exists(source));
        var capture = await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, capture.Status);
        var receiptPath = Path.Combine(fixture.Archive, old.Assignment.RelativePath, old.FileName);
        File.Delete(receiptPath);

        var payloads = fixture.PayloadSnapshot();
        var oldPlan = await fixture.Store.PreviewBackupRestoreAsync(fixture.Settings, before.Data!, default);
        var oldRow = Assert.Single(oldPlan.Entries, item => item.Path.EndsWith(old.FileName, StringComparison.Ordinal));
        if (keepDirectory)
        {
            Assert.True(oldRow.CanSelect);
            Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single((await fixture.Store.RestoreBackupAsync(fixture.Settings,
                oldPlan, [oldRow.Key], default)).Entries).Outcome);
            Assert.False(Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts,
                item => item.GenerationId == old.GenerationId).IsFullyRemoved);
            File.Delete(receiptPath);
        }
        else
            Assert.Equal(GogArchiveRestoreState.MissingDirectory, oldRow.State);

        using var monitor = new GogArchiveManifestTests.OpenMonitor(fixture.PayloadPaths());
        var plan = await fixture.Store.PreviewBackupRestoreAsync(fixture.Settings, capture.Data!, default);
        var row = Assert.Single(plan.Entries, item => item.Path.EndsWith(old.FileName, StringComparison.Ordinal));
        Assert.True(row.CanSelect, row.State.ToString());
        if (!keepDirectory)
        {
            var racingStore = new GogArchiveManifestStore((phase, target) =>
            {
                if (phase != GogArchiveManifestCheckpoint.BeforeRename || target != old.FileName)
                    return;
                Directory.CreateDirectory(source);
                File.WriteAllText(fixture.PartPath(old), "added during restore");
            });
            var aborted = await racingStore.RestoreBackupAsync(fixture.Settings, plan, [row.Key], default);
            Assert.Equal(GogArchiveRestoreOutcome.Failed, Assert.Single(aborted.Entries).Outcome);
            Assert.False(File.Exists(receiptPath));
            Assert.Equal("added during restore", File.ReadAllText(fixture.PartPath(old)));
            File.Delete(fixture.PartPath(old));
            Directory.Delete(source);
        }
        var result = await fixture.Store.RestoreBackupAsync(fixture.Settings, plan, [row.Key], default);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single(result.Entries).Outcome);
        Assert.Equal(keepDirectory, Directory.Exists(source));
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        var restored = Assert.Single(overview.Receipts, item => item.GenerationId == old.GenerationId);
        Assert.True(restored.IsFullyRemoved);
        Assert.Equal(GogArchiveReceiptOrigin.Restored, restored.Origin);
        Assert.Null(restored.Cleanup);
        Assert.Null(restored.CleanupConsent);
        Assert.False(monitor.HasActivity());
        Assert.Equal(payloads, fixture.PayloadSnapshot());
        Assert.Contains(old.GenerationId, (await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default)).RemovedGenerations);
        Assert.Equal(replacement.GenerationId, restored.RemovalHistory!.Replacement);
        Assert.True(restored.RemovalHistory.ManagedGeneration);
        Assert.Empty(fixture.Store.CheckLocalInventory(fixture.Settings, default).Findings);
        var integrity = await fixture.Store.CheckGenerationIntegrityAsync(fixture.Settings, restored, null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Complete, integrity.Status);
        Assert.All(integrity.Files, file => Assert.Equal(GogArchiveIntegrityFinding.Removed, file.Finding));
        Assert.Equal(MetadataArchiveBackupStatus.Complete,
            (await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default)).Status);
        var repeated = await fixture.Store.PreviewBackupRestoreAsync(fixture.Settings, capture.Data!, default);
        var confirm = Assert.Single(repeated.Entries, item => item.Key == row.Key);
        Assert.Equal(GogArchiveRestoreState.Identical, confirm.State);
        Assert.NotNull(confirm.ReceiptToConfirm);
        Assert.Null(Assert.Single(repeated.Entries, item => item.Key.EndsWith(replacement.FileName, StringComparison.Ordinal)).ReceiptToConfirm);
        var originalReceipt = File.ReadAllBytes(receiptPath);
        Assert.Equal(GogArchiveRestoreOutcome.Confirmed, Assert.Single((await fixture.Store.RestoreBackupAsync(fixture.Settings,
            repeated, [confirm.Key], default)).Entries).Outcome);
        Assert.Equal(originalReceipt, File.ReadAllBytes(receiptPath));

        Directory.CreateDirectory(source);
        File.WriteAllText(fixture.PartPath(old), "new payload at the old path");
        var reopened = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        Assert.DoesNotContain(old.GenerationId, reopened.RemovedGenerations);
        Assert.Contains(fixture.Store.CheckLocalInventory(fixture.Settings, default).Findings, finding =>
            finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate &&
            finding.Path == Path.Combine(old.SourceDirectory, old.Files[0].RelativePath));
        var reappeared = await fixture.Store.CheckGenerationIntegrityAsync(fixture.Settings, restored, null, default);
        Assert.Equal(GogArchiveIntegrityFinding.Changed, Assert.Single(reappeared.Files,
            file => file.RelativePath == Path.Combine(old.SourceDirectory, old.Files[0].RelativePath)).Finding);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [Completion(fixture.Settings, replacement, old)], () => true);
        Assert.Equal("new payload at the old path", File.ReadAllText(fixture.PartPath(old)));
    }

    [Fact]
    public async Task PrivateMount_RemovedGenerationReceiptCanBeRestoredAfterRemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var fixture = new Fixture(useMount: true);
        var old = await fixture.Publish("11", "1", "previous", legacyLayout: true);
        var replacement = await fixture.Publish("11", "2", "replacement", [old]);
        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, replacement, old)], () => true));
        var backup = await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Status);
        File.Delete(ReceiptPath(fixture, old));
        fixture.Unmount();
        Assert.Equal(GogArchiveManifestStatus.VolumeMissing,
            (await fixture.Store.PreviewBackupRestoreAsync(fixture.Settings, backup.Data!, default)).TargetStatus);
        fixture.Remount();

        var plan = await fixture.Store.PreviewBackupRestoreAsync(fixture.Settings, backup.Data!, default);
        var row = Assert.Single(plan.Entries, item => item.CanSelect);
        var restored = await fixture.Store.RestoreBackupAsync(fixture.Settings, plan, [row.Key], default);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single(restored.Entries).Outcome);
        Assert.False(Directory.Exists(Path.Combine(fixture.Archive, old.SourceDirectory)));
        Assert.Contains(old.GenerationId, (await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default)).RemovedGenerations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OriginalRestoreKeepsOnlyConfirmedFileResultsAndNoPermission(bool complete)
    {
        using var fixture = new Fixture();
        var (original, part, replacement, reference) = await PrepareManualOriginal(fixture, "setup_original_unknown");
        var set = Assert.Single(await fixture.Store.ReadOriginalsAsync(fixture.Settings));
        await fixture.Store.SeedHistoricalOriginalsAsync(fixture.Settings,
            [new(set, GogOriginalDecisionKind.Approved, new(replacement.Platform, replacement.Language!, replacement.GroupId!))]);
        var before = await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, before.Status);
        var approved = Assert.Single(await fixture.Store.ReadOriginalsAsync(fixture.Settings));
        await fixture.Store.RevokeOriginalAsync(fixture.Settings, approved);
        var settings = fixture.Settings.ProtectExistingInstallers();
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        var candidate = Assert.Single(preview.ManualRows);
        preview = await SeedHistoricalReviewAsync(fixture, settings, preview, candidate);
        candidate = Assert.Single(preview.ManualRows);
        var store = new GogArchiveManifestStore((phase, path) =>
        {
            if (!complete && phase == GogArchiveManifestCheckpoint.CleanupUnlinked && path.EndsWith(".exe", StringComparison.Ordinal))
                throw new OperationCanceledException();
        });
        var cleanup = await store.RemoveReviewedInstallerAsync(settings, preview, candidate, () => true, default);
        Assert.Equal(complete ? GogArchiveCleanupRun.Finished : GogArchiveCleanupRun.Protected, cleanup.Status);
        Assert.False(File.Exists(part));
        Assert.False(File.Exists(original));
        var after = await fixture.Store.CaptureBackupAsync(settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, after.Status);
        var receiptPath = ReceiptPath(fixture, replacement);
        File.Delete(receiptPath);

        var payloads = fixture.PayloadSnapshot();
        var beforeRestore = await fixture.Store.PreviewBackupRestoreAsync(settings, before.Data!, default);
        var beforeRow = Assert.Single(beforeRestore.Entries, row => row.Path.EndsWith(replacement.FileName, StringComparison.Ordinal));
        if (complete)
        {
            // Completed manual removal dropped the old binding. A stale backup must not add it back.
            Assert.Equal(GogArchiveRestoreState.Conflict, beforeRow.State);
        }
        else
        {
            Assert.True(beforeRow.CanSelect);
            Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single((await fixture.Store.RestoreBackupAsync(settings,
                beforeRestore, [beforeRow.Key], default)).Entries).Outcome);
            Assert.Null(Assert.Single((await fixture.Store.LoadOverviewAsync(settings)).Receipts).RemovalHistory);
            File.Delete(receiptPath);
        }
        var afterRestore = await fixture.Store.PreviewBackupRestoreAsync(settings, after.Data!, default);
        var afterRow = Assert.Single(afterRestore.Entries, row => row.Path.EndsWith(replacement.FileName, StringComparison.Ordinal));
        Assert.True(afterRow.CanSelect);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single((await fixture.Store.RestoreBackupAsync(settings,
            afterRestore, [afterRow.Key], default)).Entries).Outcome);

        var result = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var restored = Assert.Single(result.Overview.Receipts);
        var history = Assert.Single(restored.RemovalHistory!.Originals);
        Assert.Equal(reference, history.Installer);
        Assert.Equal(complete, history.IsComplete);
        Assert.Equal(complete ? new[] { Path.GetFileName(original), Path.GetFileName(part) }.Order() : [Path.GetFileName(part)],
            history.Files.Order());
        Assert.Equal(complete, result.RemovedOriginals.Contains(new("11", reference)));
        Assert.Empty(restored.OriginalPublications());
        Assert.Null(restored.InstallCleanup);
        Assert.Null(restored.PreparedByInstallation);
        Assert.Null(restored.DownloadCompletion);
        Assert.Empty(result.ManualRows);
        Assert.Equal(payloads, fixture.PayloadSnapshot());
        Assert.Null(HistoricalScope(fixture.Settings, Guid.NewGuid(), ["11"]));

        File.WriteAllText(original, "new user file");
        var present = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        Assert.DoesNotContain(new GogOriginalKey("11", reference), present.RemovedOriginals);
        Assert.Contains(fixture.Store.CheckLocalInventory(fixture.Settings, default).Findings, finding =>
            finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate && finding.Path == Path.Combine(reference.Directory, reference.FileName));
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.Equal("new user file", File.ReadAllText(original));
    }

    [Fact]
    public async Task ExistingV2ReceiptStaysReadableAndChangesSchemaOnDurableWrite()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "previous", legacyLayout: true);
        var path = ReceiptPath(fixture, old);
        ChangeSchema(path, GogArchivePackageReceipt.PreviousSchema);
        var receiptBytes = File.ReadAllBytes(path);
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        var read = Assert.Single(overview.Receipts);
        Assert.Equal(GogArchivePackageReceipt.PreviousSchema, read.SchemaVersion);
        Assert.Empty(overview.Issues);
        var backup = await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Status);
        Assert.Equal(receiptBytes, File.ReadAllBytes(path));

        var replacement = await fixture.Publish("11", "2", "replacement", [read]);
        Assert.Equal(GogArchivePackageReceipt.ArchiveLifecycleSchema, replacement.SchemaVersion);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [Completion(fixture.Settings, replacement, read)], () => true);
        var updated = Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts,
            receipt => receipt.GenerationId == old.GenerationId);
        Assert.Equal(GogArchivePackageReceipt.CurrentSchema, updated.SchemaVersion);
        Assert.True(updated.IsFullyRemoved);
    }

    [Fact]
    public async Task FutureReceiptBlocksDownloadAndCleanupAndCannotBeOverwrittenByRestore()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "previous");
        var replacement = await fixture.Publish("11", "2", "replacement", [old]);
        var backup = await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Status);
        var path = ReceiptPath(fixture, replacement);
        var previousBytes = File.ReadAllBytes(path);
        File.Delete(path);
        var pendingPreview = await fixture.Store.PreviewBackupRestoreAsync(fixture.Settings, backup.Data!, default);
        var toRestore = Assert.Single(pendingPreview.Entries, item => item.CanSelect);
        File.WriteAllBytes(path, previousBytes);
        ChangeSchema(path, 99);
        var bytes = File.ReadAllBytes(path);
        var payloads = fixture.PayloadSnapshot();
        Assert.Equal(GogArchiveReceiptProblem.UnsupportedVersion, Assert.Single(
            (await fixture.Store.LoadOverviewAsync(fixture.Settings)).Issues).Problem);
        await Assert.ThrowsAsync<IOException>(() => fixture.Publish("11", "3", "next"));
        Assert.Equal(GogArchiveCleanupRun.Protected, await fixture.Store.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, replacement, old)], () => true));
        var review = await fixture.Store.PreviewBackupRestoreAsync(fixture.Settings, backup.Data!, default);
        Assert.Equal(GogArchiveRestoreState.Conflict, Assert.Single(review.Entries, item => item.Key == toRestore.Key).State);
        var attempted = await fixture.Store.RestoreBackupAsync(fixture.Settings, pendingPreview, [toRestore.Key], default);
        Assert.Equal(GogArchiveRestoreOutcome.Skipped, Assert.Single(attempted.Entries).Outcome);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(payloads, fixture.PayloadSnapshot());
    }

    private static string ReceiptPath(Fixture fixture, GogArchivePackageReceipt receipt) =>
        Path.Combine(fixture.Archive, receipt.Assignment.RelativePath, receipt.FileName);

    private static void ChangeSchema(string path, int version)
    {
        var receipt = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        receipt["schemaVersion"] = version;
        File.WriteAllText(path, receipt.ToJsonString());
    }
}
