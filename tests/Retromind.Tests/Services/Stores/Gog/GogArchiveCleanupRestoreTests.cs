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
        Assert.Equal(keepDirectory ? GogArchiveRestoreState.Protected : GogArchiveRestoreState.MissingDirectory, oldRow.State);
        Assert.False(oldRow.CanSelect);
        Assert.False(File.Exists(receiptPath));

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
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task DevelopmentReceiptIsProtected(int schema)
    {
        using var fixture = new Fixture();
        var receipt = await fixture.Publish("11", "1", "previous");
        var path = ReceiptPath(fixture, receipt);
        ChangeSchema(path, schema);
        var before = File.ReadAllBytes(path);
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        Assert.Empty(overview.Receipts);
        Assert.Contains(overview.Issues, issue => issue.Problem == GogArchiveReceiptProblem.UnsupportedVersion);
        Assert.Equal(GogArchiveCleanupRun.Protected, await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true));
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.True(File.Exists(fixture.PartPath(receipt)));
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
