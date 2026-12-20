using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, false, true)]
    public async Task HistoricalPairChecksAllPartsAndAuthorizesOnlyExplicitRemoval(bool oldModeMissing, bool newModeMissing,
        bool observation, bool automaticCleanup)
    {
        using var fixture = new Fixture();
        var (old, replacement) = await PublishPair(fixture, oldModeMissing, newModeMissing, observation);
        var other = await fixture.Publish("1446930743", "1.12.0.17", "other set", language: "de");
        var sidecar = fixture.Root.CreateFile("Archive/" + old.SourceDirectory + "/notes.txt", "keep this");
        var settings = automaticCleanup ? fixture.Settings : fixture.Settings.ProtectExistingInstallers();
        var policy = settings.GogRetention;
        var previousReceipt = File.ReadAllBytes(ReceiptPath(fixture, old));
        var replacementReceipt = File.ReadAllBytes(ReceiptPath(fixture, replacement));
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        var row = Find(preview, old);
        var check = await fixture.Store.CheckCleanupAsync(settings, preview, row);
        var proof = Assert.IsType<GogArchiveManualCleanupProof>(check.ManualProof);

        Assert.Equal(GogArchiveCleanupStatus.Passed, check.Status);
        Assert.Equal(oldModeMissing || newModeMissing, proof.MissingHistoricalModes);
        Assert.Equal(old.Files.Sum(part => part.Size) + replacement.Files.Sum(part => part.Size), check.CheckedBytes);
        Assert.Equal(2, proof.Candidate.Files.Count);
        Assert.Equal(2, proof.ReplacementFiles.Length);
        Assert.Equal(previousReceipt, File.ReadAllBytes(ReceiptPath(fixture, old)));
        Assert.Equal(replacementReceipt, File.ReadAllBytes(ReceiptPath(fixture, replacement)));
        Assert.Null(row.Previous.Cleanup);
        Assert.Null(row.Replacement!.CleanupConsent);
        Assert.Equal(observation, row.Previous.ModeObservation != null);
        if (oldModeMissing || newModeMissing)
            Assert.Empty(preview.ManualRows);
        await fixture.Store.RunCleanupAsync(settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(old)));

        var result = await fixture.Store.RemoveCheckedGenerationAsync(settings, preview, proof, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
        Assert.Equal(2, result.Removed.Count);
        Assert.False(File.Exists(fixture.PartPath(old)));
        Assert.Equal("keep this", File.ReadAllText(sidecar));
        Assert.True(File.Exists(fixture.PartPath(other)));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
        Assert.Equal(replacementReceipt, File.ReadAllBytes(ReceiptPath(fixture, replacement)));
        var final = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        var cleaned = Find(final, old).Previous;
        Assert.Equal(row.Previous.Files.ToArray(), cleaned.Files.ToArray());
        Assert.Equal(row.Previous.ModeObservation?.ObservedUtc, cleaned.ModeObservation?.ObservedUtc);
        Assert.Null(cleaned.CleanupConsent);
        Assert.Equal(cleaned.Cleanup!.JobId, cleaned.Cleanup.Consent);
        Assert.All(cleaned.Cleanup.Steps, step => Assert.Equal(GogArchiveCleanupStepState.Removed, step.State));
        Assert.Equal(policy, settings.GogRetention);
        Assert.Empty((await fixture.Store.RemoveCheckedGenerationAsync(settings, preview, proof, () => true, default)).Removed);
    }

    [Fact]
    public async Task FoundationPairCanBeReviewedWithKeepAllWhileHistoricalInstallHandoffStaysPending()
    {
        using var fixture = new Fixture();
        const string product = "1446930743";
        var old = await fixture.Publish(product, "alpha 1.12.0.19", "old", legacyLayout: true);
        var replacement = await fixture.Publish(product, "alpha 1.12.0.20", "new", [old], combinedInstallation: Guid.NewGuid());
        Assert.False(replacement.InstallCleanup!.Completed);
        RemoveRecordedModes(fixture, old, 2);
        RemoveRecordedModes(fixture, replacement, 3);
        Assert.Equal(GogArchiveCleanupReason.NoCurrentConsent, Find(await fixture.Store.PreviewReviewedCleanupAsync(
            fixture.Settings, default), old).Reason);

        var settings = fixture.Settings.ProtectExistingInstallers();
        var (preview, proof) = await CheckPair(fixture.Store, settings, old);
        var receipt = File.ReadAllBytes(ReceiptPath(fixture, replacement));
        var result = await fixture.Store.RemoveCheckedGenerationAsync(settings, preview, proof, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
        Assert.Equal(receipt, File.ReadAllBytes(ReceiptPath(fixture, replacement)));
        Assert.Equal(GogInstallerRetention.KeepAll, settings.GogRetention);
    }

    [Theory]
    [InlineData("zero-source", nameof(GogArchiveCleanupCheckIssue.ModeChanged))]
    [InlineData("zero-target", nameof(GogArchiveCleanupCheckIssue.ModeChanged))]
    [InlineData("content", nameof(GogArchiveCleanupCheckIssue.DigestMismatch))]
    [InlineData("missing", nameof(GogArchiveCleanupCheckIssue.PartMissing))]
    [InlineData("directory", nameof(GogArchiveCleanupCheckIssue.DirectoryChanged))]
    public async Task HistoricalPairReportsTheSpecificFailedCheck(string scenario, string expected)
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, replacement) = await PublishPair(fixture);
        var file = Path.Combine(fixture.Archive, old.SourceDirectory, old.Files[1].RelativePath);
        if (scenario is "zero-source" or "zero-target")
            EditReceipt(fixture, scenario == "zero-source" ? old : replacement, json => json["files"]![0]!["fileIdentity"]!["mode"] = 0);
        if (scenario == "content")
        {
            File.WriteAllBytes(file, Enumerable.Repeat((byte)'X', (int)old.Files[1].Size).ToArray());
            var folder = Path.GetDirectoryName(file)!;
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(folder, old.SourceIdentity!.Value);
            var observed = directory.ObserveFile(Path.GetFileName(file))!.Value;
            var stamp = JsonSerializer.SerializeToNode(observed, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
            stamp.Remove("mode");
            EditReceipt(fixture, old, json => json["files"]![1]!["fileIdentity"] = stamp);
        }
        if (scenario == "missing")
            File.Delete(file);
        if (scenario == "directory")
        {
            var directory = Path.GetDirectoryName(file)!;
            Directory.Move(directory, fixture.Root.GetPath("moved"));
            Directory.CreateDirectory(directory);
        }
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var result = await fixture.Store.CheckCleanupAsync(fixture.Settings, preview, Find(preview, old));
        Assert.Equal(expected, result.CheckIssue.ToString());
        Assert.False(string.IsNullOrEmpty(result.CheckPath));
        Assert.Equal(scenario == "content", result.CheckedBytes > 0);
        Assert.Null(result.ManualProof);
    }

    [Theory]
    [InlineData("replaced-part")]
    [InlineData("mode")]
    [InlineData("missing-replacement")]
    [InlineData("different-preview")]
    public async Task ChangesAfterHistoricalPairCheckInvalidateRemoval(string scenario)
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, replacement) = await PublishPair(fixture);
        var (preview, proof) = await CheckPair(fixture.Store, fixture.Settings, old);
        var path = fixture.PartPath(old);
        switch (scenario)
        {
            case "replaced-part": File.Move(path, fixture.Root.GetPath("prior")); File.WriteAllText(path, "old"); break;
            case "mode": File.SetUnixFileMode(path, File.GetUnixFileMode(path) ^ UnixFileMode.UserExecute); break;
            case "missing-replacement":
                File.Move(fixture.PartPath(replacement), fixture.Root.GetPath("unavailable"));
                break;
            case "different-preview": preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default); break;
        }
        var result = await fixture.Store.RemoveCheckedGenerationAsync(fixture.Settings, preview, proof, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.Protected, result.Status);
        Assert.Empty(result.Removed);
        Assert.All(PartPaths(fixture, old), part => Assert.True(File.Exists(part)));
        Assert.DoesNotContain("\"cleanup\"", File.ReadAllText(ReceiptPath(fixture, old)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedHistoricalPredecessorOrReplacementCannotBeApproved(bool sharedReplacement)
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, replacement) = await PublishPair(fixture, false, false);
        var shared = sharedReplacement ? replacement : old;
        await fixture.AddSharedReceipt(shared, new("22", "DLC 22", shared.Assignment.RelativePath, old.Assignment.ProductId));
        RemoveRecordedModes(fixture, old, 2);
        RemoveRecordedModes(fixture, replacement, 3);
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var check = await fixture.Store.CheckCleanupAsync(fixture.Settings, preview, Find(preview, old));
        Assert.Equal(GogArchiveCleanupReason.SharedFiles, check.Reason);
        Assert.Equal(0, check.CheckedBytes);
        Assert.Null(check.ManualProof);
    }

    [Fact]
    public async Task ACancelledHistoricalCheckLeavesReceiptsAndPartsIntact()
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, _) = await PublishPair(fixture);
        var before = File.ReadAllBytes(ReceiptPath(fixture, old));
        using var stop = new CancellationTokenSource();
        var store = new GogArchiveManifestStore((checkpoint, _) =>
        {
            if (checkpoint == GogArchiveManifestCheckpoint.CleanupFileChecked)
                stop.Cancel();
        });
        var preview = await store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.CheckCleanupAsync(fixture.Settings, preview, Find(preview, old), ct: stop.Token));
        Assert.Equal(before, File.ReadAllBytes(ReceiptPath(fixture, old)));
        Assert.All(PartPaths(fixture, old), part => Assert.True(File.Exists(part)));
    }

    [Fact]
    public async Task HistoricalPairIntentMustBeSyncedAgainBeforeItCanBeRetried()
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, replacement) = await PublishPair(fixture);
        var failSync = true;
        var fault = new CleanupIntentFault(ReceiptPath(fixture, old), () => failSync, interrupt: false);
        var store = new GogArchiveManifestStore(fault.Checkpoint);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (preview, proof) = await CheckPair(store, fixture.Settings, old);
            var result = await store.RemoveCheckedGenerationAsync(fixture.Settings, preview, proof, () => true, default);
            Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, result.Status);
            Assert.All(PartPaths(fixture, old), part => Assert.True(File.Exists(part)));
            var state = await store.RefreshReviewedCleanupAsync(fixture.Settings, default);
            var pending = Assert.Single(Find(state, old).Previous.Cleanup!.Steps);
            Assert.Equal(GogArchiveCleanupStepState.Pending, pending.State);
            Assert.NotNull(pending.ReviewedStamp);
        }
        failSync = false;
        var (checkedPreview, checkedProof) = await CheckPair(store, fixture.Settings, old);
        Assert.Equal(GogArchiveCleanupRun.Finished, (await store.RemoveCheckedGenerationAsync(fixture.Settings, checkedPreview,
            checkedProof, () => true, default)).Status);
        fault.AssertUnlinksFollowSyncedIntent(2);
        Assert.All(PartPaths(fixture, replacement), part => Assert.True(File.Exists(part)));
    }

    [Theory]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupIntentSaved), nameof(GogArchiveCleanupStepState.Pending))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.RemovalMoved), nameof(GogArchiveCleanupStepState.Pending))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.RemovalPrepared), nameof(GogArchiveCleanupStepState.Pending))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupUnlinked), nameof(GogArchiveCleanupStepState.Uncertain))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupResultSaved), nameof(GogArchiveCleanupStepState.Removed))]
    public async Task HistoricalPairRecoversConservativelyAfterProcessExit(string boundary, string stateExpected)
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, replacement) = await PublishPair(fixture);
        var root = fixture.Root.RootPath;
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(fixture.Settings));
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, WorkingDirectory = root
        };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location,
            "--gog-archive-cleanup-probe", root, boundary, "reviewed-pair" })
            info.ArgumentList.Add(argument);
        using (var child = Process.Start(info)!)
        {
            try { Assert.Equal("checkpoint", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15))); }
            finally
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.NotEqual(0, child.ExitCode);
        }
        var restarted = new GogArchiveManifestStore();
        var reopened = await restarted.RefreshReviewedCleanupAsync(fixture.Settings, default);
        var row = Find(reopened, old);
        var expected = Enum.Parse<GogArchiveCleanupStepState>(stateExpected);
        Assert.Equal(expected, Assert.Single(row.Previous.Cleanup!.Steps).State);
        if (expected == GogArchiveCleanupStepState.Uncertain)
        {
            Assert.Equal(GogArchiveCleanupReason.UncertainOutcome, row.Reason);
            Assert.Equal(GogArchiveCleanupReason.ReplacementInUse, Find(reopened, replacement).Reason);
            Assert.Null((await restarted.CheckCleanupAsync(fixture.Settings, reopened, row)).ManualProof);
            Assert.True(File.Exists(fixture.PartPath(old)));
        }
        else
        {
            var reviewed = Assert.IsType<GogArchiveManualCleanupProof>(
                (await restarted.CheckCleanupAsync(fixture.Settings, reopened, row)).ManualProof);
            var result = await restarted.RemoveCheckedGenerationAsync(fixture.Settings, reopened, reviewed, () => true, default);
            Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
            Assert.Equal(expected == GogArchiveCleanupStepState.Removed ? 1 : 2, result.Removed.Count);
        }
        Assert.All(PartPaths(fixture, replacement), part => Assert.True(File.Exists(part)));
    }

    [Fact]
    public async Task PrivateMount_CheckedHistoricalPairCannotTransferToAReplacementMount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        var (old, _) = await PublishPair(fixture);
        var (preview, checkedProof) = await CheckPair(fixture.Store, fixture.Settings, old);
        using var proof = checkedProof;
        fixture.Unmount(lazy: true);
        var foreign = fixture.Root.CreateDirectory("Foreign");
        GogArchiveManifestTests.MountCommand("mount", "--bind", foreign, fixture.Archive);
        try
        {
            var changed = await fixture.Store.RemoveCheckedGenerationAsync(fixture.Settings, preview, proof, () => true, default);
            Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, changed.Status);
            Assert.Empty(Directory.GetFileSystemEntries(foreign));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", fixture.Archive); }
        fixture.Remount();
        var result = await fixture.Store.RemoveCheckedGenerationAsync(fixture.Settings, preview, proof, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, result.Status);
        Assert.All(PartPaths(fixture, old), part => Assert.True(File.Exists(part)));
    }

    [Fact]
    public async Task HistoricalPairOffersRemovalBeforeAnyContentCheckAndRequiresConfirmation()
    {
        using var fixture = new Fixture(enableCleanup: false);
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var (old, replacement) = await PublishPair(fixture);
        using var reads = new GogArchiveManifestTests.OpenMonitor(PartPaths(fixture, old).Concat(PartPaths(fixture, replacement)));
        string? confirmation = null;
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => fixture.Settings, () => Task.FromResult<string?>(null),
            message => { confirmation = message; return Task.FromResult(false); }, fixture.Store, removalQueue: queue.Manager);
        await model.LoadAssignments.ExecuteAsync(null);
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Receipt?.GenerationId == old.GenerationId);
        await model.RemovalReady;
        Assert.True(model.RemoveReviewedInstaller.CanExecute(null));
        Assert.True(model.ShowsInstallerRemoval);
        Assert.Contains(model.ArchiveCleanupPolicy, model.SelectedCleanupDetails);
        Assert.Contains(replacement.VersionLabel!, model.SelectedCleanupDetails);
        Assert.False(reads.HasActivity());
        await model.RemoveReviewedInstaller.ExecuteAsync(null);
        Assert.False(reads.HasActivity());
        Assert.Contains(GogArchiveStrings.Get("Delete.Warning", ""), confirmation);
        Assert.Contains("Game 1446930743", confirmation);
        Assert.Contains(old.VersionLabel!, confirmation);
        Assert.DoesNotContain(replacement.VersionLabel!, confirmation);
        Assert.All(PartPaths(fixture, old), part => Assert.Contains(Path.GetFileName(part), confirmation));
        Assert.All(PartPaths(fixture, old), part => Assert.True(File.Exists(part)));
        await model.CheckCleanup.ExecuteAsync(null);
        Assert.Contains(GogArchiveStrings.Get("Cleanup.CheckedHistorical", ""), model.CleanupStatus);
        Assert.All(reads.CountOpens(), file => Assert.Equal(1, file.Value));
        Assert.Empty(api.RequestPaths);
    }

    private static async Task<(GogArchivePackageReceipt Old, GogArchivePackageReceipt Replacement)> PublishPair(
        Fixture fixture, bool oldMissing = true, bool replacementMissing = true, bool observation = false)
    {
        const string product = "1446930743";
        var old = await fixture.Publish(product, "alpha 1.12.0.19", "old", legacyLayout: true);
        if (oldMissing)
            RemoveRecordedModes(fixture, old, 2);
        var replacement = await fixture.Publish(product, "alpha 1.12.0.20", "new", [old], withCleanupConsent: false);
        if (replacementMissing)
            RemoveRecordedModes(fixture, replacement, 3);
        if (observation)
        {
            var historical = new GogArchiveModeObservation(DateTimeOffset.UtcNow, replacement.GenerationId,
                [.. old.Files.Select(file => new GogArchiveObservedMode(file.RelativePath, file.FileIdentity.Mode))]);
            EditReceipt(fixture, old, json => json["modeObservation"] = JsonSerializer.SerializeToNode(historical,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }
        return (old, replacement);
    }

    private static async Task<(GogArchiveCleanupPreview Preview, GogArchiveManualCleanupProof Proof)> CheckPair(
        GogArchiveManifestStore store, DownloadSettings settings, GogArchivePackageReceipt old)
    {
        var preview = await store.PreviewReviewedCleanupAsync(settings, default);
        var checkedRow = await store.CheckCleanupAsync(settings, preview, Find(preview, old));
        Assert.Equal(GogArchiveCleanupStatus.Passed, checkedRow.Status);
        return (preview, Assert.IsType<GogArchiveManualCleanupProof>(checkedRow.ManualProof));
    }

    private static IEnumerable<string> PartPaths(Fixture fixture, GogArchivePackageReceipt receipt) =>
        receipt.Files.Select(part => Path.Combine(fixture.Archive, receipt.SourceDirectory, part.RelativePath));

    private static void EditReceipt(Fixture fixture, GogArchivePackageReceipt receipt, Action<JsonNode> edit)
    {
        var path = ReceiptPath(fixture, receipt);
        var document = JsonNode.Parse(File.ReadAllText(path))!;
        edit(document);
        File.WriteAllText(path, document.ToJsonString());
    }

    private static void RemoveRecordedModes(Fixture fixture, GogArchivePackageReceipt receipt, int schema) => EditReceipt(fixture, receipt, json =>
    {
        if (receipt.Layout == GogArchivePublicationLayout.Unspecified)
            json["schemaVersion"] = schema;
        foreach (var part in json["files"]!.AsArray())
            part!["fileIdentity"]!.AsObject().Remove("mode");
    });
}
