using System.Text.Json;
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
    [InlineData("2", true)]
    [InlineData("3", true)]
    [InlineData("4", true)]
    [InlineData("5", true)]
    [InlineData(null, false)]
    [InlineData("\"6\"", false)]
    [InlineData("6.5", false)]
    public async Task V6ReceiptWithChangedSchemaVersionIsRejectedAndBlocksCleanup(string? versionJson, bool unsupported)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "previous");
        var replacement = await fixture.Publish("11", "2", "replacement", [old]);
        var path = ReceiptPath(fixture, replacement);
        // Keep the published V6 body and change only its version field.
        var receipt = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        Assert.Equal(6, receipt["schemaVersion"]!.GetValue<int>());
        if (versionJson == null)
            receipt.Remove("schemaVersion");
        else
            receipt["schemaVersion"] = JsonNode.Parse(versionJson);
        File.WriteAllText(path, receipt.ToJsonString());

        var before = File.ReadAllBytes(path);
        AssertOnDiskVersion(before, versionJson);
        await AssertProtected(fixture, old, path, unsupported ? GogArchiveReceiptProblem.UnsupportedVersion : GogArchiveReceiptProblem.Damaged);
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("conflict")]
    [InlineData("foreign and conflict")]
    [InlineData("unsupported and foreign")]
    [InlineData("missing version and foreign")]
    [InlineData("symlink")]
    public async Task UnreadableReplacementProtectsBothPackages(string scenario)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "previous");
        var replacement = await fixture.Publish("11", "2", "replacement", [old]);
        var path = ReceiptPath(fixture, replacement);
        var receipt = JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
        if (scenario.Contains("foreign", StringComparison.Ordinal))
            receipt["archiveId"] = "00112233445566778899aabbccddeeff";
        if (scenario.Contains("conflict", StringComparison.Ordinal))
            receipt["files"]![0]!["size"] = 0;
        if (scenario == "unsupported and foreign")
            receipt["schemaVersion"] = 5;
        if (scenario == "missing version and foreign")
            receipt.Remove("schemaVersion");
        if (scenario == "symlink")
        {
            var target = Path.Combine(fixture.Root.RootPath, "outside.json");
            File.Move(path, target);
            File.CreateSymbolicLink(path, target);
        }
        else
            File.WriteAllText(path, receipt.ToJsonString());

        await AssertProtected(fixture, old, path, scenario switch
        {
            "foreign" or "foreign and conflict" => GogArchiveReceiptProblem.ForeignArchive,
            "conflict" => GogArchiveReceiptProblem.Conflicting,
            "unsupported and foreign" => GogArchiveReceiptProblem.UnsupportedVersion,
            "missing version and foreign" => GogArchiveReceiptProblem.Damaged,
            "symlink" => GogArchiveReceiptProblem.Unsafe,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        });
    }

    private static async Task AssertProtected(Fixture fixture, GogArchivePackageReceipt old, string path,
        GogArchiveReceiptProblem expected)
    {
        var before = File.ReadAllBytes(path);
        var target = new FileInfo(path).LinkTarget;
        var sibling = ReceiptPath(fixture, old);
        var siblingBytes = File.ReadAllBytes(sibling);
        var payloads = fixture.PayloadSnapshot();

        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        Assert.Equal(old.GenerationId, Assert.Single(overview.Receipts).GenerationId);
        var issue = Assert.Single(overview.Issues);
        Assert.Equal(Path.GetRelativePath(fixture.Archive, path), issue.RelativePath);
        Assert.Equal(expected, issue.Problem);
        AssertUnchanged();
        Assert.DoesNotContain((await fixture.Store.PreviewCleanupAsync(fixture.Settings)).Rows, row => row.IsCandidate);
        Assert.Equal(GogArchiveCleanupRun.Protected, await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true));
        AssertUnchanged();

        void AssertUnchanged()
        {
            Assert.Equal(target, new FileInfo(path).LinkTarget);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal(siblingBytes, File.ReadAllBytes(sibling));
            Assert.Equal(new[] { path, sibling }.Order(StringComparer.Ordinal),
                Directory.EnumerateFiles(fixture.Archive, GogArchivePackageReceipt.Prefix + "*.json", SearchOption.AllDirectories)
                    .Order(StringComparer.Ordinal));
            Assert.Equal(payloads, fixture.PayloadSnapshot());
        }
    }

    [Fact]
    public async Task PublishedV6ReceiptIsReadAndPreservesTheCleanupCandidate()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "previous");
        var replacement = await fixture.Publish("11", "2", "replacement", [old]);
        var path = ReceiptPath(fixture, replacement);
        var before = File.ReadAllBytes(path);
        var payloads = fixture.PayloadSnapshot();
        AssertOnDiskVersion(before, "6");

        var preview = await fixture.Store.PreviewCleanupAsync(fixture.Settings);
        Assert.Empty(preview.Overview.Issues);
        var receipt = Assert.Single(preview.Overview.Receipts, item => item.GenerationId == replacement.GenerationId);
        Assert.Equal(6, receipt.SchemaVersion);
        var candidate = Assert.Single(preview.Rows, row => row.IsCandidate);
        Assert.Equal(old.GenerationId, candidate.Previous.GenerationId);
        Assert.Equal(receipt.GenerationId, candidate.Replacement!.GenerationId);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(payloads, fixture.PayloadSnapshot());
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
        AssertOnDiskVersion(bytes, "99");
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

    private static void AssertOnDiskVersion(byte[] bytes, string? versionJson)
    {
        using var json = JsonDocument.Parse(bytes);
        var hasVersion = json.RootElement.TryGetProperty("schemaVersion", out var version);
        Assert.Equal(versionJson != null, hasVersion);
        if (hasVersion)
            Assert.Equal(versionJson, version.GetRawText());
    }

    private static void ChangeSchema(string path, int version)
    {
        var receipt = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        receipt["schemaVersion"] = version;
        File.WriteAllText(path, receipt.ToJsonString());
    }
}
