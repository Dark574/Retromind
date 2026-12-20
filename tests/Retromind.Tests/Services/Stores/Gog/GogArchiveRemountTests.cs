using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task PrivateMount_LocalArchiveFamilyAcceptsTheConfirmedRemountAndRejectsAnotherMedium()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        const string script = "#!/bin/sh\nexit 0\n";
        var old = await fixture.Publish("11", "1.0", script, platform: GogInstallPlatform.Linux, installerFileName: "base.sh");
        var addon = await fixture.Publish("12", "1.0", script, platform: GogInstallPlatform.Linux, parent: "11");
        var file = ReceiptPath(fixture, old);
        var json = JsonNode.Parse(File.ReadAllBytes(file))!.AsObject();
        json["schemaVersion"] = 3;
        json.Remove("layout");
        json["files"]![0]!["fileIdentity"]!.AsObject().Remove("mode");
        File.WriteAllText(file, json.ToJsonString());
        old = Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts, item => item.Assignment.ProductId == "11");
        Assert.Equal(3, old.SchemaVersion);
        Assert.Equal(GogArchivePackageReceipt.ArchiveLifecycleSchema, addon.SchemaVersion);
        var plan = new GogPreparedInstallPlan(2, GogArchiveManifestStore.CaptureLocalArchiveComponent(old, "Game", "1.0"),
            [GogArchiveManifestStore.CaptureLocalArchiveComponent(addon, "DLC", "1.0")]);
        var components = plan.Components.ToArray();
        RemountWithSpare(fixture);
        using (var sources = await fixture.Store.OpenLocalArchiveFamilyAsync(fixture.Settings, plan, components, default))
        {
            sources.Verify();
            Assert.NotEqual(old.Files[0].FileIdentity.Identity.MountId, sources["11"].Source.Stamp.Identity.MountId);
        }
        fixture.Unmount();
        var missing = await Assert.ThrowsAsync<GogArchiveVolumeException>(() =>
            fixture.Store.OpenLocalArchiveFamilyAsync(fixture.Settings, plan, components, default));
        Assert.Equal(Retromind.Services.Downloads.DownloadReason.ArchiveVolumeMissing, missing.Reason);
        var foreign = fixture.Root.CreateDirectory("Foreign");
        GogArchiveManifestTests.MountCommand("mount", "--bind", foreign, fixture.Archive);
        try
        {
            var different = await Assert.ThrowsAsync<GogArchiveVolumeException>(() =>
                fixture.Store.OpenLocalArchiveFamilyAsync(fixture.Settings, plan, components, default));
            Assert.Equal(Retromind.Services.Downloads.DownloadReason.ArchiveVolumeDifferent, different.Reason);
            Assert.Empty(Directory.GetFiles(foreign, "*", SearchOption.AllDirectories));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", fixture.Archive); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateMount_HistoricalPairCanBeReviewedAndRemovedAfterProcessRestart(bool adopted)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        Assert.Equal(GogInstallerRetention.KeepAll, fixture.Settings.GogRetention);
        Assert.Null(fixture.Settings.GogCleanupExplicitConfirmation);
        Assert.Null(fixture.Settings.GogCleanupFileSystem);
        Assert.NotNull(fixture.Settings.GogArchiveIdentity);
        using (var directory = new LinuxFileSystemHelper.DirectoryHandle(fixture.Archive,
            LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value))
            Assert.NotNull(directory.ReadExtFileSystemBinding());
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(fixture.Settings));
        await RunProbe("create", adopted ? "adopted" : "managed");

        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        var replacement = Assert.Single(overview.Receipts, item => !item.Replaces.IsEmpty);
        var old = Assert.Single(overview.Receipts, item => item.GenerationId == Assert.Single(replacement.Replaces).GenerationId);
        Assert.Equal(adopted ? GogArchiveReceiptOrigin.Adopted : GogArchiveReceiptOrigin.Downloaded, old.Origin);
        Assert.Equal(2, old.SchemaVersion);
        Assert.Equal(GogArchivePackageReceipt.ArchiveLifecycleSchema, replacement.SchemaVersion);
        Assert.All(old.Files.Concat(replacement.Files), part => Assert.False(part.RecordedFileIdentity.HasMode));
        var extras = new[] { "setup_dlc.exe", "setup_dlc-1.bin", "manual.pdf", "mod-installer.exe" };
        var folder = adopted ? old.SourceDirectory : old.Assignment.RelativePath;
        var foreign = extras.Select(name => fixture.Root.CreateFile("Archive/" + folder + "/" + name, name)).ToArray();
        var replacementReceipt = File.ReadAllBytes(ReceiptPath(fixture, replacement));
        var archiveChecks = new GogArchiveCheckStore(fixture.Root.RootPath);
        var local = fixture.Store.CheckLocalInventory(fixture.Settings, default, captureObservation: true);
        Assert.Equal(GogArchiveLocalStatus.Complete, local.Status);
        archiveChecks.RecordLocal(local);
        var (oldPreview, oldProof) = await CheckPair(fixture.Store, fixture.Settings, old);
        using var proof = oldProof;
        var recordedMount = old.SourceIdentity!.Value.MountId;

        fixture.Unmount(lazy: true);
        fixture.Remount();
        var first = LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value;
        var rejected = await fixture.Store.RemoveCheckedGenerationAsync(fixture.Settings, oldPreview, proof, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, rejected.Status);
        Assert.Empty(rejected.Removed);
        Assert.All(PartPaths(fixture, old), file => Assert.True(File.Exists(file)));
        output.WriteLine($"First ext4 remount: recorded mount {recordedMount}, current mount {first.MountId}.");

        if (first.MountId == recordedMount)
        {
            // Occupy the just-freed normal mount number so the genuine remount differs from the receipt.
            RemountWithSpare(fixture);
        }
        var observed = LinuxFileSystemHelper.ReadEntryIdentity(Path.Combine(fixture.Archive, old.SourceDirectory))!.Value;
        Assert.NotEqual(recordedMount, observed.MountId);
        Assert.Equal(old.SourceIdentity.Value, observed with { MountId = recordedMount });
        output.WriteLine($"Restart with changed mount: recorded mount {recordedMount}, current mount {observed.MountId}.");

        await RunProbe("restore-checks", old.Assignment.ProductId);
        await RunProbe("remove", old.GenerationId, old);
        await RunProbe("verify", old.GenerationId);
        Assert.All(PartPaths(fixture, old), file => Assert.False(File.Exists(file)));
        Assert.All(PartPaths(fixture, replacement), file => Assert.True(File.Exists(file)));
        Assert.All(foreign, file => Assert.Equal(Path.GetFileName(file), File.ReadAllText(file)));
        Assert.Equal(replacementReceipt, File.ReadAllBytes(ReceiptPath(fixture, replacement)));
        Assert.Equal(adopted, Directory.Exists(Path.Combine(fixture.Archive, old.SourceDirectory)));
        Assert.False(File.Exists(Path.Combine(fixture.Archive, GogArchiveManifestStore.OriginalsFile)));

        async Task RunProbe(string action, string predecessor, GogArchivePackageReceipt? expected = null)
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                RedirectStandardInput = true, WorkingDirectory = fixture.Root.RootPath
            };
            foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location,
                "--gog-archive-cleanup-probe", fixture.Root.RootPath, "archive-identity", action, predecessor })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            try
            {
                if (action == "remove")
                {
                    Assert.Equal("verified", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
                    Assert.All(PartPaths(fixture, expected!), file => Assert.True(File.Exists(file)));
                    await process.StandardInput.WriteLineAsync("confirm removal");
                }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.True(process.ExitCode == 0, await errors);
            }
            finally
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateMount_PendingManualRemovalUsesTheReviewedMountAndStillRequiresDurableIntent(bool adopted)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        var (old, replacement) = adopted ? await PublishAdoptedPair(fixture) : await PublishPair(fixture);
        RemountWithSpare(fixture);
        var failSync = true;
        var fault = new CleanupIntentFault(ReceiptPath(fixture, old), () => failSync, interrupt: false);
        var store = new GogArchiveManifestStore(fault.Checkpoint);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (preview, checkedProof) = await CheckPair(store, fixture.Settings, old);
            using var proof = checkedProof;
            var result = await store.RemoveCheckedGenerationAsync(fixture.Settings, preview, proof, () => true, default);
            Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, result.Status);
            Assert.Empty(result.Removed);
            Assert.All(PartPaths(fixture, old), file => Assert.True(File.Exists(file)));
            var reopened = await store.RefreshReviewedCleanupAsync(fixture.Settings, default);
            var pending = Assert.Single(Find(reopened, old).Previous.Cleanup!.Steps);
            Assert.Equal(GogArchiveCleanupStepState.Pending, pending.State);
            Assert.NotEqual(old.SourceIdentity!.Value.MountId, pending.ReviewedStamp!.Value.Identity.MountId);
        }
        failSync = false;
        var (retry, checkedAgain) = await CheckPair(store, fixture.Settings, old);
        using var retryProof = checkedAgain;
        Assert.Equal(GogArchiveCleanupRun.Finished,
            (await store.RemoveCheckedGenerationAsync(fixture.Settings, retry, retryProof, () => true, default)).Status);
        Assert.All(PartPaths(fixture, old), file => Assert.False(File.Exists(file)));
        Assert.All(PartPaths(fixture, replacement), file => Assert.True(File.Exists(file)));
    }

    [Fact]
    public async Task PrivateMount_HistoricalRemountDoesNotAdmitACurrentSubmount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        var (old, _) = await PublishAdoptedPair(fixture);
        RemountWithSpare(fixture);
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var folder = Path.Combine(fixture.Archive, old.SourceDirectory);
        GogArchiveManifestTests.MountCommand("mount", "--bind", folder, folder);
        try
        {
            var check = await fixture.Store.CheckCleanupAsync(fixture.Settings, preview, Find(preview, old));
            Assert.Null(check.ManualProof);
            Assert.Equal(0, check.CheckedBytes);
            Assert.All(PartPaths(fixture, old), file => Assert.True(File.Exists(file)));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", folder); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateMount_HistoricalRemountStillChecksEachPart(bool explicitZero)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        var (old, _) = await PublishPair(fixture);
        RemountWithSpare(fixture);
        var changed = PartPaths(fixture, old).Last();
        if (explicitZero)
            EditReceipt(fixture, old, json => json["files"]![old.Files.Length - 1]!["fileIdentity"]!["mode"] = 0);
        else
            File.AppendAllText(changed, "new bytes");
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var check = await fixture.Store.CheckCleanupAsync(fixture.Settings, preview, Find(preview, old));
        Assert.Equal(explicitZero ? GogArchiveCleanupCheckIssue.ModeChanged : GogArchiveCleanupCheckIssue.StampChanged, check.CheckIssue);
        Assert.Null(check.ManualProof);
        Assert.Equal(0, check.CheckedBytes);
        Assert.All(PartPaths(fixture, old), file => Assert.True(File.Exists(file)));
    }

    [Fact]
    public async Task PrivateMount_LegacyProofPinsItsMountUntilItIsDiscarded()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var fixture = new Fixture(useMount: true, enableCleanup: false);
        var (old, _) = await PublishPair(fixture);
        var (preview, checkedProof) = await CheckPair(fixture.Store, fixture.Settings, old);
        using var proof = checkedProof;
        var recorded = LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value;
        using var legacy = proof with
        {
            UniqueMount = null,
            LegacyMountPin = new LinuxFileSystemHelper.DirectoryHandle(fixture.Archive, recorded)
        };
        Assert.True(legacy.MatchesMount(legacy.LegacyMountPin));
        fixture.Unmount(lazy: true);
        fixture.Remount();
        Assert.NotEqual(recorded.MountId, LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value.MountId);
        var rejected = await fixture.Store.RemoveCheckedGenerationAsync(fixture.Settings, preview, legacy, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, rejected.Status);
        legacy.Dispose();
        Assert.True(legacy.LegacyMountPin.IsClosed);
        Assert.All(PartPaths(fixture, old), file => Assert.True(File.Exists(file)));
    }

    private static void RemountWithSpare(Fixture fixture)
    {
        var before = LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value.MountId;
        fixture.Unmount();
        var spacer = fixture.Root.CreateDirectory("spare-mount");
        GogArchiveManifestTests.MountCommand("mount", "--bind", spacer, spacer);
        try { fixture.Remount(); }
        finally { GogArchiveManifestTests.MountCommand("umount", spacer); }
        Assert.NotEqual(before, LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value.MountId);
    }

    private static async Task<int> RunArchiveIdentityProbeAsync(string root, DownloadSettings settings, string action, string predecessor)
    {
        if (action == "create")
        {
            using var fixture = new Fixture(enableCleanup: false, root: new TemporaryDirectory(root), confirmed: settings);
            if (predecessor == "adopted")
                await PublishAdoptedPair(fixture);
            else
                await PublishPair(fixture);
            return 0;
        }

        var store = new GogArchiveManifestStore();
        var preview = await store.PreviewReviewedCleanupAsync(settings, default);
        if (action == "restore-checks")
        {
            var state = await new GogArchiveCheckStore(root).ReadAsync(GogArchiveTarget.Capture(settings), default);
            Assert.NotEqual(state.Local!.Observation!.Binding.Directory.MountId, preview.Overview.CheckBinding!.Directory.MountId);
            var display = await store.ReadLocalCheckDisplayAsync(settings, preview.Overview, preview.InstallerPresence, state.Local, default);
            Assert.Contains(predecessor, display!.Checked);
            Assert.Empty(display.Stale);
            Assert.False(display.Historical);
            return 0;
        }
        var row = Assert.Single(preview.Rows, item => item.Previous.GenerationId == predecessor);
        var old = row.Previous;
        if (action == "verify")
        {
            Assert.Contains(predecessor, preview.RemovedGenerations);
            Assert.True(old.IsFullyRemoved);
            Assert.All(old.Cleanup!.Steps, step => Assert.Equal(GogArchiveCleanupStepState.Removed, step.State));
            Assert.Null(old.CleanupConsent);
            var inventory = store.CheckLocalInventory(settings, default);
            Assert.Equal(GogArchiveLocalStatus.Complete, inventory.Status);
            Assert.DoesNotContain(inventory.Findings, finding => finding.Kind is
                GogArchiveLocalFindingKind.ChangedInstaller or GogArchiveLocalFindingKind.MissingInstaller);
            return 0;
        }
        if (action != "remove") return 2;
        var check = await store.PrepareCleanupAsync(settings, preview, row, default);
        Assert.Equal(GogArchiveCleanupStatus.Pending, check.Status);
        Assert.Equal(0, check.CheckedBytes);
        using var proof = Assert.IsType<GogArchiveManualCleanupProof>(check.ManualProof);
        Console.WriteLine("verified");
        if (Console.ReadLine() != "confirm removal") return 2;
        var result = await store.RemoveCheckedGenerationAsync(settings, preview, proof, () => true, default);
        Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
        Assert.Equal(old.Files.Length, result.Removed.Count);
        Assert.Equal(old.Files.Sum(part => part.Size) + row.Replacement!.Files.Sum(part => part.Size), result.CheckedBytes);
        return 0;
    }
}
