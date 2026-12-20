using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ImportedHistoricalPairRequiresExplicitRemovalAndKeepsTheOriginalFolder(bool multipart, bool observation)
    {
        using var fixture = new Fixture();
        var (old, replacement) = await PublishAdoptedPair(fixture, multipart, observation);
        var folder = Path.Combine(fixture.Archive, old.SourceDirectory);
        var sidecars = new[] { "setup_dlc.exe", "setup_dlc-1.bin", "linux-de.sh", "mod-installer.exe", "patch.exe", "manual.pdf", "extra.bin" };
        foreach (var name in sidecars)
            File.WriteAllText(Path.Combine(folder, name), name);
        var dlc = new GogArchiveAssignment("22", "DLC 22", old.Assignment.RelativePath, old.Assignment.ProductId,
            InstallerSets: [new(old.SourceDirectory, "setup_dlc.exe")]);
        var saved = await fixture.Store.SaveAsync(fixture.Settings, await fixture.Store.LoadAsync(fixture.Settings), dlc);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
        var preserve = fixture.Settings.ProtectExistingInstallers();
        var replacementRecord = File.ReadAllBytes(ReceiptPath(fixture, replacement));
        var manifest = File.ReadAllBytes(Path.Combine(fixture.Archive, GogArchiveManifest.FileName));
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(preserve, default);
        var row = Find(preview, old);
        Assert.Equal(GogArchiveReceiptOrigin.Adopted, row.Previous.Origin);
        Assert.Equal(observation, row.Previous.ModeObservation != null);
        Assert.Contains(GogArchivePredecessor.From(row.Previous), row.Replacement!.Replaces);
        Assert.Empty(preview.ManualRows);
        var check = await fixture.Store.CheckCleanupAsync(preserve, preview, row);
        Assert.Equal(GogArchiveCleanupCheckIssue.None, check.CheckIssue);
        var proof = Assert.IsType<GogArchiveManualCleanupProof>(check.ManualProof);
        Assert.Equal(old.Files.Sum(part => part.Size) + replacement.Files.Sum(part => part.Size), check.CheckedBytes);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.All(PartPaths(fixture, old), part => Assert.True(File.Exists(part)));

        var result = await fixture.Store.RemoveCheckedGenerationAsync(preserve, preview, proof, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
        Assert.Equal(old.Files.Length, result.Removed.Count);
        Assert.All(PartPaths(fixture, old), part => Assert.False(File.Exists(part)));
        Assert.All(PartPaths(fixture, replacement), part => Assert.True(File.Exists(part)));
        Assert.All(sidecars, name => Assert.Equal(name, File.ReadAllText(Path.Combine(folder, name))));
        Assert.Equal(manifest, File.ReadAllBytes(Path.Combine(fixture.Archive, GogArchiveManifest.FileName)));
        Assert.Equal(replacementRecord, File.ReadAllBytes(ReceiptPath(fixture, replacement)));
        var after = await fixture.Store.RefreshReviewedCleanupAsync(preserve, default);
        Assert.Contains(old.GenerationId, after.RemovedGenerations);
        Assert.False(File.Exists(Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile)));
    }

    [Theory]
    [InlineData("original-replaced")]
    [InlineData("replacement-missing")]
    [InlineData("revoke")]
    [InlineData("extra-bin")]
    public async Task ChangesBetweenReviewAndConfirmationProtectAnImportedPair(string scenario)
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, replacement) = await PublishAdoptedPair(fixture, multipart: true);
        var (preview, proof) = await CheckPair(fixture.Store, fixture.Settings, old);
        string? receiptBefore = null;
        switch (scenario)
        {
            case "original-replaced":
                var part = fixture.PartPath(old);
                File.Move(part, fixture.Root.GetPath("prior"));
                File.WriteAllBytes(part, File.ReadAllBytes(fixture.Root.GetPath("prior")));
                break;
            case "replacement-missing":
                File.Delete(PartPaths(fixture, replacement).Last());
                break;
            case "revoke":
                var set = Assert.Single(await fixture.Store.ReadOriginalsAsync(fixture.Settings), set => set.Generation == old.GenerationId);
                await fixture.Store.SaveOriginalsAsync(fixture.Settings, [new(set, GogOriginalDecisionKind.Revoked)]);
                receiptBefore = File.ReadAllText(ReceiptPath(fixture, old));
                var fresh = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
                var blocked = await fixture.Store.CheckCleanupAsync(fixture.Settings, fresh, Find(fresh, old));
                Assert.Equal(GogArchiveCleanupReason.OriginalDecisionProtected, blocked.Reason);
                Assert.Null(blocked.ManualProof);
                break;
            case "extra-bin":
                var original = Assert.Single(old.Files, file => file.RelativePath.EndsWith(".exe", StringComparison.Ordinal));
                fixture.Root.CreateFile("Archive/" + old.SourceDirectory + "/" +
                    Path.GetFileNameWithoutExtension(original.RelativePath) + "-3.bin", "unknown part");
                break;
        }
        var result = await fixture.Store.RemoveCheckedGenerationAsync(fixture.Settings, preview, proof, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.Protected, result.Status);
        Assert.Empty(result.Removed);
        Assert.All(PartPaths(fixture, old), part => Assert.True(File.Exists(part)));
        if (receiptBefore != null)
            Assert.Equal(receiptBefore, File.ReadAllText(ReceiptPath(fixture, old)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedMultipartPairProtectsSharedOrUndocumentedParts(bool shared)
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, _) = await PublishAdoptedPair(fixture, multipart: true);
        if (shared)
        {
            var other = new GogArchiveAssignment("22", "DLC 22", old.Assignment.RelativePath, old.Assignment.ProductId,
                InstallerSets: [new(old.SourceDirectory, old.Files[1].RelativePath)]);
            var assign = await fixture.Store.SaveAsync(fixture.Settings, await fixture.Store.LoadAsync(fixture.Settings), other);
            Assert.Equal(GogArchiveManifestWriteStatus.Saved, assign.Status);
        }
        else
            fixture.Root.CreateFile("Archive/" + old.SourceDirectory + "/setup_project_zomboid_42_22_2_95175-3.bin", "unknown part");
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var oldRow = preview.Rows.SingleOrDefault(row => row.Previous.GenerationId == old.GenerationId);
        if (shared)
        {
            Assert.NotEmpty(preview.Overview.Issues);
            Assert.Null(oldRow);
        }
        else
        {
            var check = await fixture.Store.CheckCleanupAsync(fixture.Settings, preview, Assert.IsType<GogArchiveCleanupRow>(oldRow));
            Assert.Equal(GogArchiveCleanupReason.SharedFiles, check.Reason);
            Assert.Null(check.ManualProof);
            Assert.Equal(0, check.CheckedBytes);
        }
        Assert.All(PartPaths(fixture, old), part => Assert.True(File.Exists(part)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedPairRejectsDifferentBytesEvenWhenTheMetadataMatches(bool changeReplacement)
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, replacement) = await PublishAdoptedPair(fixture);
        var changed = changeReplacement ? replacement : old;
        var path = fixture.PartPath(changed);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)'X', (int)changed.Files[0].Size).ToArray());
        var folder = Path.GetDirectoryName(path)!;
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(folder, changed.SourceIdentity!.Value);
        var stamp = JsonSerializer.SerializeToNode(directory.ObserveFile(Path.GetFileName(path)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
        stamp.Remove("mode");
        EditReceipt(fixture, changed, json => json["files"]![0]!["fileIdentity"] = stamp);

        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var check = await fixture.Store.CheckCleanupAsync(fixture.Settings, preview, Find(preview, old));
        Assert.Equal(GogArchiveCleanupCheckIssue.DigestMismatch, check.CheckIssue);
        Assert.Equal(changeReplacement ? old.Files[0].Size + replacement.Files[0].Size : old.Files[0].Size, check.CheckedBytes);
        Assert.Null(check.ManualProof);
    }

    [Fact]
    public async Task ImportedOriginalPendingIntentCannotBeReusedAutomaticallyOrWithoutSync()
    {
        using var fixture = new Fixture();
        var (old, replacement) = await PublishAdoptedPair(fixture, multipart: true);
        var failSync = true;
        var fault = new CleanupIntentFault(ReceiptPath(fixture, old), () => failSync, interrupt: false);
        var store = new GogArchiveManifestStore(fault.Checkpoint);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (preview, proof) = await CheckPair(store, fixture.Settings, old);
            var result = await store.RemoveCheckedGenerationAsync(fixture.Settings, preview, proof, () => true, default);
            Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, result.Status);
            var pending = Find(await store.RefreshReviewedCleanupAsync(fixture.Settings, default), old).Previous.Cleanup!;
            Assert.True(pending.ReviewedOriginal);
            Assert.False(pending.OriginalApproved);
            Assert.Null(pending.OriginalRevision);
            Assert.NotNull(Assert.Single(pending.Steps).ReviewedStamp);
            await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
            Assert.All(PartPaths(fixture, old), part => Assert.True(File.Exists(part)));
        }
        failSync = false;
        var (checkedPreview, checkedProof) = await CheckPair(store, fixture.Settings, old);
        var finished = await store.RemoveCheckedGenerationAsync(fixture.Settings, checkedPreview, checkedProof, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.Finished, finished.Status);
        fault.AssertUnlinksFollowSyncedIntent(old.Files.Length);
        Assert.All(PartPaths(fixture, replacement), part => Assert.True(File.Exists(part)));
    }

    [Theory]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupIntentSaved), nameof(GogArchiveCleanupStepState.Pending))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupUnlinked), nameof(GogArchiveCleanupStepState.Uncertain))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupResultSaved), nameof(GogArchiveCleanupStepState.Removed))]
    public async Task ImportedOriginalProcessExitPreservesJournalGuarantees(string boundary, string expectedState)
    {
        using var fixture = new Fixture(enableCleanup: false);
        var (old, replacement) = await PublishAdoptedPair(fixture, multipart: true);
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
        var expected = Enum.Parse<GogArchiveCleanupStepState>(expectedState);
        Assert.Equal(expected, Assert.Single(row.Previous.Cleanup!.Steps).State);
        var checkedRow = await restarted.CheckCleanupAsync(fixture.Settings, reopened, row);
        if (expected == GogArchiveCleanupStepState.Uncertain)
        {
            Assert.Equal(GogArchiveCleanupReason.UncertainOutcome, checkedRow.Reason);
            Assert.Equal(GogArchiveCleanupReason.ReplacementInUse, Find(reopened, replacement).Reason);
            Assert.Null(checkedRow.ManualProof);
            Assert.True(File.Exists(fixture.PartPath(old)));
        }
        else
        {
            var proof = Assert.IsType<GogArchiveManualCleanupProof>(checkedRow.ManualProof);
            var result = await restarted.RemoveCheckedGenerationAsync(fixture.Settings, reopened, proof, () => true, default);
            Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
            Assert.Equal(old.Files.Length - (expected == GogArchiveCleanupStepState.Removed ? 1 : 0), result.Removed.Count);
        }
        Assert.All(PartPaths(fixture, replacement), part => Assert.True(File.Exists(part)));
    }

    [Fact]
    public async Task PrivateMount_CheckedImportedOriginalCannotTransferToARemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        var (old, _) = await PublishAdoptedPair(fixture);
        var (preview, checkedProof) = await CheckPair(fixture.Store, fixture.Settings, old);
        using var proof = checkedProof;
        fixture.Unmount(lazy: true);
        fixture.Remount();
        var result = await fixture.Store.RemoveCheckedGenerationAsync(fixture.Settings, preview, proof, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, result.Status);
        Assert.All(PartPaths(fixture, old), part => Assert.True(File.Exists(part)));
    }

    [Fact]
    public async Task ImportedHistoricalPairUsesAnExplicitConfirmationWithOriginalFileName()
    {
        using var fixture = new Fixture(enableCleanup: false);
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var (old, replacement) = await PublishAdoptedPair(fixture);
        string? confirmation = null;
        await using var queue = new RemovalQueue(fixture.Root.RootPath, fixture.Settings);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => fixture.Settings, () => Task.FromResult<string?>(null),
            message => { confirmation = message; return Task.FromResult(false); }, fixture.Store, removalQueue: queue.Manager);
        await model.LoadAssignments.ExecuteAsync(null);
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Receipt?.GenerationId == old.GenerationId);
        await model.RemovalReady;
        Assert.True(model.RemoveReviewedInstaller.CanExecute(null));
        await model.RemoveReviewedInstaller.ExecuteAsync(null);
        Assert.Contains(GogArchiveStrings.Get("Delete.Warning", ""), confirmation);
        Assert.Contains("Project Zomboid", confirmation);
        Assert.Contains(old.VersionLabel!, confirmation);
        Assert.DoesNotContain(replacement.VersionLabel!, confirmation);
        Assert.Contains(Path.GetFileName(fixture.PartPath(old)), confirmation);
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.Empty(api.RequestPaths);
    }

    private static async Task<(GogArchivePackageReceipt Old, GogArchivePackageReceipt Replacement)> PublishAdoptedPair(
        Fixture fixture, bool multipart = false, bool observation = true)
    {
        const string product = "1453298883";
        const string title = "Project Zomboid";
        var entry = multipart ? "setup_project_zomboid_42_22_2_95175.exe" : "project_zomboid_42_22_2_95175.sh";
        var platform = multipart ? GogInstallPlatform.Windows : GogInstallPlatform.Linux;
        var group = multipart ? "installer_windows_en" : "installer_linux_en";
        var names = multipart ? new[] { entry, Path.ChangeExtension(entry, null) + "-1.bin", Path.ChangeExtension(entry, null) + "-2.bin" } : [entry];
        foreach (var name in names)
            File.SetUnixFileMode(fixture.Root.CreateFile("Archive/" + title + "/" + name, name),
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead |
                UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var assignment = new GogArchiveAssignment(product, title, title, InstallerSets: [new(title, entry)]);
        var saved = await fixture.Store.SaveAsync(fixture.Settings, await fixture.Store.LoadAsync(fixture.Settings), assignment);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
        var path = Path.Combine(fixture.Archive, title);
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(path, LinuxFileSystemHelper.ReadEntryIdentity(path)!.Value);
        var metadata = names.Select(name =>
        {
            var bytes = Encoding.UTF8.GetBytes(name);
            return new GogArchiveFileMetadata(null, name, bytes.Length, Convert.ToHexString(MD5.HashData(bytes)));
        }).ToArray();
        var variant = new GogArchiveVariant(platform, "en", group, "42.22.2", metadata);
        var parts = names.Select(name => new GogArchivePartResult(name, GogArchivePartStatus.Verified,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))), directory.ObserveFile(name))).ToArray();
        var adopted = fixture.Store.PublishPackage(fixture.Settings, saved.Snapshot!, assignment, title, directory.Identity,
            new(new(product, title, null), variant, GogArchiveEvidence.Current, parts), () => true, default);
        Assert.Equal(GogArchiveAdoptionStatus.Saved, adopted.Status);
        var old = adopted.Receipt!;
        RemoveRecordedModes(fixture, old, 2);
        var replacement = await fixture.Publish(product, "42.23.0", "new", [old], platform, group: group,
            installerFileName: multipart ? "setup_project_zomboid_42_23_0_96015.exe" : "project_zomboid_42_23_0_96015.sh");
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
}
