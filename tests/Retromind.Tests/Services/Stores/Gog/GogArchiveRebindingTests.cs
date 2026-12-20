using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData("renamed", false)]
    [InlineData("elsewhere/Archive", false)]
    [InlineData("copied", true)]
    public async Task RebindingPreservesVerifiedPackagesAndCleanupHistoryAcrossArchiveRelocation(string relative, bool copy)
    {
        using var f = new Fixture();
        var oldApproval = await ApproveParts(f, twice: true);
        var before = (await f.Store.ReadOriginalsAsync(f.Settings)).Last();
        await f.Store.SaveOriginalsAsync(f.Settings, [new(before, GogOriginalDecisionKind.Revoked)]);
        var revokedRevision = (await f.Store.ReadOriginalsAsync(f.Settings)).Single(set => set.Key == before.Key).Decision!.Revision;
        var previous = await f.Publish("11", "1", "previous");
        var current = await f.Publish("11", "2", "current", [previous]);
        var expansion = await f.Publish("12", "1", "DLC", parent: "11");
        Assert.Equal(GogArchiveCleanupRun.Finished, await f.Store.RunCleanupAsync(f.Settings, [Completion(f.Settings, current, previous)], () => true));
        Assert.False(File.Exists(f.PartPath(previous)));

        var target = f.Root.GetPath(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (copy)
            CopyArchiveForRebinding(f.Archive, target);
        else
            Directory.Move(f.Archive, target);
        var settings = ConfirmRebindingTarget(f, relative);
        Assert.Null(settings.GogCleanupConsent);
        Assert.Equal(GogInstallerRetention.KeepAll, settings.GogRetention);
        var check = await f.Store.CheckIntegrityAsync(settings, new HashSet<string>(), null, default);
        Assert.Equal(2, check.Files.Count(file => file.Finding == GogArchiveIntegrityFinding.Removed));
        Assert.Equal(copy ? 4 : 0, check.Files.Count(file => file.Finding == GogArchiveIntegrityFinding.IdentityChanged));
        if (!copy)
        {
            Assert.Null(check.Rebinding);
            Assert.Equal(4, check.Files.Count(file => file.Finding == GogArchiveIntegrityFinding.Match));
            return;
        }

        var plan = Assert.IsType<GogArchiveRebindingPlan>(check.Rebinding);
        Assert.Equal(2, plan.Generations.Count);
        var files = plan.Generations.SelectMany(candidate => candidate.Receipt.Files.Select(part =>
            Path.Combine(target, candidate.Receipt.SourceDirectory, part.RelativePath))).ToArray();
        using (var monitor = new GogArchiveManifestTests.OpenMonitor(files))
        {
            var applied = await f.Store.RebindVerifiedInstallersAsync(settings, plan, () => true, null, default);
            Assert.Equal(GogArchiveIntegrityStatus.Complete, applied.Status);
            Assert.Equal(2, applied.Updated.Count);
            Assert.False(monitor.HasActivity());
        }

        var overview = await f.Store.LoadOverviewAsync(settings);
        Assert.Empty(overview.Issues);
        foreach (var original in new[] { current, expansion })
        {
            var rebound = Assert.Single(overview.Receipts, item => item.GenerationId == original.GenerationId);
            Assert.Equal(original.Assignment, rebound.Assignment);
            Assert.Equal(original.PayloadRevision, rebound.PayloadRevision);
            Assert.Equal(original.PackageRevision, rebound.PackageRevision);
            Assert.Equal(original.VerifiedUtc, rebound.VerifiedUtc);
            Assert.Equal(original.Evidence, rebound.Evidence);
            Assert.Equal(original.Origin, rebound.Origin);
            Assert.Equal(original.Files.Select(file => file.Sha256), rebound.Files.Select(file => file.Sha256));
            Assert.Null(rebound.CleanupConsent);
            Assert.Null(rebound.DownloadCompletion);
            Assert.Equal(LinuxFileSystemHelper.ReadEntryIdentity(Path.Combine(target, rebound.SourceDirectory)), rebound.SourceIdentity);
            Assert.True(await f.Store.HasQueuedInstallerAsync(settings, original.Assignment.ProductId, "Game",
                original.Platform, original.PackageRevision, original.PackageRevision));
        }
        var history = await f.Store.PreviewReviewedCleanupAsync(settings, default);
        Assert.Contains(previous.GenerationId, history.RemovedGenerations);
        Assert.False(File.Exists(Path.Combine(target, previous.SourceDirectory, previous.Files[0].RelativePath)));
        Assert.True(Directory.Exists(Path.Combine(target, previous.Assignment.RelativePath)));
        var decisions = (await f.Store.ReadOriginalsAsync(settings)).Where(set => set.Decision != null).ToArray();
        Assert.Equal(2, decisions.Length);
        Assert.All(decisions, set => Assert.Equal(GogOriginalDecisionKind.Revoked, set.Decision!.Kind));
        Assert.Equal(revokedRevision, decisions.Single(set => set.Key == before.Key).Decision!.Revision);
        var volume = GogArchiveVolume.Validate(settings);
        var newConsent = volume.AllowFutureCleanup(settings);
        Assert.Null(HistoricalScope(newConsent, oldApproval.Operation, ["11"]));
        Assert.All(check.Files.Where(file => file.Finding != GogArchiveIntegrityFinding.Removed), file =>
            Assert.True(File.Exists(Path.Combine(target, file.RelativePath))));
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("absent")]
    [InlineData("extra-part")]
    [InlineData("shared")]
    [InlineData("hardlink")]
    public async Task RebindingOffersOnlyCompleteUnsharedInstallerSets(string problem)
    {
        using var f = new Fixture();
        var bad = await f.Publish("11", "1", "original");
        var good = await f.Publish("12", "1", "another installer", parent: "11");
        if (problem == "shared")
            await f.AddSharedReceipt(bad, new("13", "Other DLC", bad.Assignment.RelativePath, "11"));
        var copy = f.Root.GetPath("copy");
        CopyArchiveForRebinding(f.Archive, copy);
        var directory = Path.Combine(copy, bad.SourceDirectory);
        var part = Path.Combine(directory, "setup-1.bin");
        if (problem == "damaged") File.WriteAllText(part, "part modified");
        if (problem == "absent") File.Delete(part);
        if (problem == "extra-part") File.WriteAllText(Path.Combine(directory, "setup-2.bin"), "unknown payload");
        if (problem == "hardlink")
        {
            using var link = Process.Start(new ProcessStartInfo("ln") { ArgumentList = { part, f.Root.GetPath("outside.bin") } })!;
            Assert.True(link.WaitForExit(3000) && link.ExitCode == 0);
        }
        var settings = ConfirmRebindingTarget(f, "copy");

        var check = await f.Store.CheckIntegrityAsync(settings, new HashSet<string>(), null, default);
        var plan = Assert.IsType<GogArchiveRebindingPlan>(check.Rebinding);
        Assert.Equal(good.GenerationId, Assert.Single(plan.Generations).Receipt.GenerationId);
        var scoped = await f.Store.CheckGenerationIntegrityAsync(settings, bad, null, default);
        Assert.Null(scoped.Rebinding);
        if (problem == "damaged") Assert.Contains(scoped.Files, file => file.Finding == GogArchiveIntegrityFinding.Damaged);
        if (problem == "absent") Assert.Contains(scoped.Files, file => file.Finding == GogArchiveIntegrityFinding.Missing);
        if (problem == "hardlink") Assert.Contains(scoped.Files, file => file.Finding == GogArchiveIntegrityFinding.Unreadable);
    }

    [Fact]
    public async Task RebindingAnAdoptedHistoricalReceiptKeepsItsRestrictedEvidence()
    {
        using var f = new Fixture();
        using var api = new Api(["11"], ["11"]);
        api.AddProduct("11", "Game", []);
        await api.SignInAsync();
        const string name = "setup_historical.sh";
        var path = f.Root.CreateFile("Archive/Game/Old/" + name, "legacy");
        var legacy = new GogInstallerPayload(1, new string('A', 64),
            [new(name, 6, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))]);
        f.Root.CreateFile($"Archive/Game/Old/.retromind-gog-11-linux-{legacy.PackageRevision}", "");
        f.Root.CreateFile($"Archive/Game/Old/.retromind-gog-payload-v1-{legacy.PackageRevision}.json", JsonSerializer.Serialize(legacy));
        var manifest = await GogArchiveManifestTests.Save(f.Store, f.Settings, await f.Store.LoadAsync(f.Settings), new("11", "Game", "Game"));
        var historical = Assert.Single((await api.Inventory.ScanAsync(f.Settings)).Directories.SelectMany(dir => dir.Packages),
            package => package.Evidence == GogArchiveEvidence.Historical);
        var receipt = GogArchiveAdoptionTests.Saved(await GogArchiveAdoptionTests.Adopt(api,
            new(f.Store, f.Settings, manifest), new("Game/Old", historical)));
        api.RequestPaths.Clear();

        CopyArchiveForRebinding(f.Archive, f.Root.GetPath("copy"));
        var settings = ConfirmRebindingTarget(f, "copy");
        var check = await f.Store.CheckGenerationIntegrityAsync(settings, receipt, null, default);
        var plan = Assert.IsType<GogArchiveRebindingPlan>(check.Rebinding);
        var result = await f.Store.RebindVerifiedInstallersAsync(settings, plan, () => true, null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Complete, result.Status);
        var rebound = Assert.Single((await f.Store.LoadOverviewAsync(settings)).Receipts);
        Assert.Equal(receipt.GenerationId, rebound.GenerationId);
        Assert.Equal(receipt.VerifiedUtc, rebound.VerifiedUtc);
        Assert.Equal(GogArchiveReceiptEvidence.Historical, rebound.Evidence);
        Assert.Equal(GogArchiveManagement.HistoricalRestricted, rebound.Management);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task GenerationRebindingRequiresConfirmationAndDoesNotHashTheInstallerTwice()
    {
        using var f = new Fixture();
        using var api = new Api([], [], signedIn: false);
        var receipt = await f.Publish("11", "1", "installer", withChecksum: false);
        var copy = f.Root.GetPath("copy");
        CopyArchiveForRebinding(f.Archive, copy);
        var settings = ConfirmRebindingTarget(f, "copy");
        var confirm = false;
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => settings, () => Task.FromResult<string?>(null),
            _ => Task.FromResult(confirm), f.Store);
        await model.LoadAssignments.ExecuteAsync(null);
        await model.CheckInstallerIntegrity.ExecuteAsync(null);
        var panel = Assert.IsType<GogArchiveInventoryViewModel.IntegrityPanel>(model.InstallerIntegrity);
        Assert.True(panel.CanRebind);
        var path = Path.Combine(copy, receipt.Assignment.RelativePath, receipt.FileName);
        var original = File.ReadAllBytes(path);
        await model.RebindIntegrity.ExecuteAsync(panel);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.True(panel.CanRebind);

        confirm = true;
        var files = receipt.Files.Select(part => Path.Combine(copy, receipt.SourceDirectory, part.RelativePath)).ToArray();
        using var monitor = new GogArchiveManifestTests.OpenMonitor(files);
        await model.RebindIntegrity.ExecuteAsync(panel);
        Assert.False(monitor.HasActivity());
        Assert.False(panel.CanRebind);
        Assert.Empty(panel.Issues);
        Assert.Empty(api.RequestPaths);
        var rebound = Assert.Single((await f.Store.LoadOverviewAsync(settings)).Receipts);
        Assert.Equal(GogArchiveReceiptEvidence.LocalDownload, rebound.Evidence);
        Assert.Equal(GogArchiveManagement.HistoricalRestricted, rebound.Management);
        Assert.Null(rebound.Files[0].ProviderMd5);
    }

    [Fact]
    public async Task RebindingRejectsInstallerChangesImmediatelyBeforePublishingTheReceipt()
    {
        using var f = new Fixture();
        var receipt = await f.Publish("11", "1", "installer");
        var copy = f.Root.GetPath("copy");
        CopyArchiveForRebinding(f.Archive, copy);
        var settings = ConfirmRebindingTarget(f, "copy");
        var check = await f.Store.CheckGenerationIntegrityAsync(settings, receipt, null, default);
        var plan = Assert.IsType<GogArchiveRebindingPlan>(check.Rebinding);
        var path = Path.Combine(copy, receipt.SourceDirectory, receipt.Files[0].RelativePath);
        var receiptPath = Path.Combine(copy, receipt.Assignment.RelativePath, receipt.FileName);
        var original = File.ReadAllBytes(receiptPath);
        var store = new GogArchiveManifestStore((step, name) =>
        {
            if (step == GogArchiveManifestCheckpoint.BeforeRename && name == receipt.FileName)
                File.WriteAllText(path, "different");
        });
        var result = await store.RebindVerifiedInstallersAsync(settings, plan, () => true, null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Changed, result.Status);
        Assert.Empty(result.Updated);
        Assert.Equal(original, File.ReadAllBytes(receiptPath));
        Assert.Equal("different", File.ReadAllText(path));
    }

    [Fact]
    public async Task RebindingReplacementKeepsCompletedOriginalRemovalWithoutItsOldAuthority()
    {
        using var f = new Fixture();
        var scope = await ApproveParts(f);
        var replacement = await f.Publish("11", "1", "replacement", originalOrder: scope);
        replacement = await SeedHistoricalOriginalIntentAsync(f, replacement);
        Assert.Equal(GogArchiveCleanupRun.Finished, await f.Store.RunCleanupAsync(f.Settings, [ArchiveProof(f, replacement, scope)], () => true));
        Assert.False(File.Exists(f.Root.GetPath("Archive", "Game", OriginalExe)));
        CopyArchiveForRebinding(f.Archive, f.Root.GetPath("copy"));
        var settings = ConfirmRebindingTarget(f, "copy");
        var check = await f.Store.CheckIntegrityAsync(settings, new HashSet<string>(), null, default);
        var plan = Assert.IsType<GogArchiveRebindingPlan>(check.Rebinding);
        var result = await f.Store.RebindVerifiedInstallersAsync(settings, plan, () => true, null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Complete, result.Status);
        var receipt = Assert.Single((await f.Store.LoadOverviewAsync(settings)).Receipts);
        Assert.Equal(replacement.GenerationId, receipt.GenerationId);
        Assert.Null(receipt.OriginalPublication);
        Assert.Null(receipt.CleanupConsent);
        var original = Assert.Single(receipt.RemovalHistory!.Originals);
        Assert.True(original.IsComplete);
        Assert.Contains(OriginalBin, original.Files);
        Assert.Contains(OriginalExe, original.Files);
        Assert.Contains(new GogOriginalKey("11", new("Game", OriginalExe)),
            (await f.Store.PreviewReviewedCleanupAsync(settings, default)).RemovedOriginals);
    }

    [Fact]
    public async Task ReboundDownloadCanBeReplacedByANewCompletedOrderWithNewConsent()
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1", "previous", platform: GogInstallPlatform.Linux);
        var current = await f.Publish("11", "2", "current", [old], platform: GogInstallPlatform.Linux);
        var copy = f.Root.GetPath("copy");
        CopyArchiveForRebinding(f.Archive, copy);
        var settings = ConfirmRebindingTarget(f, "copy");
        var check = await f.Store.CheckIntegrityAsync(settings, new HashSet<string>(), null, default);
        var rebound = await f.Store.RebindVerifiedInstallersAsync(settings, check.Rebinding!, () => true, null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Complete, rebound.Status);
        var currentPath = Path.Combine(copy, current.SourceDirectory, "setup.sh");
        Assert.True(File.Exists(currentPath));

        var volume = GogArchiveVolume.Validate(settings);
        settings = volume.AllowFutureCleanup(settings);
        var staged = f.Root.CreateFile("incoming/setup.sh", "new installer");
        var bytes = Encoding.UTF8.GetBytes("new installer");
        var package = new GogInstallerPackage("11", GogInstallPlatform.Linux, "Game 11", "3",
            [new GogInstallerDownloadFile("", "setup.sh", bytes.Length)
                { Checksum = new(bytes.Length, Convert.ToHexString(MD5.HashData(bytes))) }])
            { Language = "en", GroupId = "fixture-group" };
        var destination = await f.Store.ResolveDestinationAsync(settings, volume, new("11", "Game 11", null), null, default);
        var order = new GogArchiveDownload(GogArchiveTarget.Capture(settings), new string('A', 64), destination.Product,
            null, destination.RelativePath, package.Platform, "en", "fixture-group", GogInstallerArchive.GetRevision(package),
            [current.GenerationId], GogArchiveDownloadReason.UpdateVariant, settings.GogCleanupConsent, PublicationBased: true);
        var published = await f.Store.PublishDownloadAsync(destination, package, new(Path.GetDirectoryName(staged)!, staged, [staged]),
            order, null, default);
        var replacement = Assert.Single((await f.Store.LoadOverviewAsync(settings)).Receipts,
            receipt => receipt.SourceDirectory == Path.GetRelativePath(copy, published));
        Assert.True(File.Exists(currentPath));
        Assert.Equal(GogArchiveCleanupRun.Finished,
            await f.Store.RunCleanupAsync(settings, [Completion(settings, replacement, current)], () => true));
        // Rebinding removes historical edges. The two retained variants are ambiguous,
        // even with a newly authorized download. Current manual removal remains possible.
        Assert.True(File.Exists(currentPath));
        Assert.Null(replacement.CleanupConsent);
        Assert.True(File.Exists(Path.Combine(copy, old.SourceDirectory, "setup.sh")));
        Assert.Equal("new installer", File.ReadAllText(Path.Combine(published, "setup.sh")));
    }

    [Fact]
    public async Task RebindingCanRestartAfterCancellationBetweenDurableInstallerSets()
    {
        using var f = new Fixture();
        await f.Publish("11", "1", "installer");
        await f.Publish("12", "1", "expansion", parent: "11");
        CopyArchiveForRebinding(f.Archive, f.Root.GetPath("copy"));
        var settings = ConfirmRebindingTarget(f, "copy");
        var check = await f.Store.CheckIntegrityAsync(settings, new HashSet<string>(), null, default);
        using var stop = new CancellationTokenSource();
        var plan = Assert.IsType<GogArchiveRebindingPlan>(check.Rebinding);
        var store = new GogArchiveManifestStore((step, name) =>
        {
            if (step == GogArchiveManifestCheckpoint.Synced && name == plan.Generations[0].Receipt.FileName)
                stop.Cancel();
        });
        var partial = await store.RebindVerifiedInstallersAsync(settings, plan, () => true, null, stop.Token);
        Assert.Equal(GogArchiveIntegrityStatus.Cancelled, partial.Status);
        Assert.Single(partial.Updated);

        var restarted = new GogArchiveManifestStore();
        var remaining = await restarted.CheckIntegrityAsync(settings, new HashSet<string>(), null, default);
        var pending = Assert.IsType<GogArchiveRebindingPlan>(remaining.Rebinding);
        Assert.DoesNotContain(Assert.Single(pending.Generations).Receipt.GenerationId, partial.Updated);
        var completed = await restarted.RebindVerifiedInstallersAsync(settings, pending, () => true, null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Complete, completed.Status);
        var finished = await restarted.CheckIntegrityAsync(settings, new HashSet<string>(), null, default);
        Assert.Null(finished.Rebinding);
        Assert.All(finished.Files, file => Assert.Equal(GogArchiveIntegrityFinding.Match, file.Finding));
    }

    [Fact]
    public async Task CopiedArchiveWithoutItsMarkerDoesNotGetANewIdentity()
    {
        using var f = new Fixture();
        await f.Publish("11", "1", "installer");
        CopyArchiveForRebinding(f.Archive, f.Root.GetPath("copy"));
        var marker = f.Root.GetPath("copy", GogArchiveVolume.MarkerName);
        File.Delete(marker);
        var error = Assert.Throws<GogArchiveMarkerMissingException>(() => ConfirmRebindingTarget(f, "copy"));
        Assert.Contains("marker", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(marker));
        File.Copy(f.Root.GetPath("Archive", GogArchiveVolume.MarkerName), marker);
        Assert.Equal(GogArchiveVolume.Validate(f.Settings).ArchiveId, GogArchiveVolume.Validate(ConfirmRebindingTarget(f, "copy")).ArchiveId);
    }

    [Fact]
    public async Task PrivateMount_RebindingChecksCopiedInstallerOnADifferentFilesystemAndRejectsAnUnmount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var f = new Fixture();
        var receipt = await f.Publish("11", "1", "installer");
        var external = f.Root.CreateDirectory("External");
        GogArchiveRebindingPlan plan;
        DownloadSettings settings;
        GogArchiveManifestTests.MountCommand("mount", "-t", "tmpfs", "-o", "size=8m", "none", external);
        try
        {
            CopyArchiveForRebinding(f.Archive, Path.Combine(external, "copy"));
            settings = ConfirmRebindingTarget(f, "External/copy");
            var checkedSet = await f.Store.CheckGenerationIntegrityAsync(settings, receipt, null, default);
            plan = Assert.IsType<GogArchiveRebindingPlan>(checkedSet.Rebinding);
            var oldDevice = receipt.SourceIdentity!.Value;
            var newDevice = Assert.Single(plan.Generations).Source;
            Assert.NotEqual((oldDevice.DeviceMajor, oldDevice.DeviceMinor), (newDevice.DeviceMajor, newDevice.DeviceMinor));
            var result = await f.Store.RebindVerifiedInstallersAsync(settings, plan, () => true, null, default);
            Assert.Equal(GogArchiveIntegrityStatus.Complete, result.Status);
            Assert.True(await f.Store.HasQueuedInstallerAsync(settings, "11", "Game", receipt.Platform,
                receipt.PackageRevision, receipt.PackageRevision));
        }
        finally { GogArchiveManifestTests.MountCommand("umount", external); }
        Assert.False(Directory.Exists(Path.Combine(external, "copy")));
        CopyArchiveForRebinding(f.Archive, Path.Combine(external, "copy"));
        var stale = await f.Store.RebindVerifiedInstallersAsync(settings, plan, () => true, null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Changed, stale.Status);
        Assert.Empty(stale.Updated);
        Assert.False(await f.Store.HasQueuedInstallerAsync(settings, "11", "Game", receipt.Platform,
            receipt.PackageRevision, receipt.PackageRevision));
    }

    private static DownloadSettings ConfirmRebindingTarget(Fixture f, string relative) => GogArchiveVolume.ConfirmWithRetention(
        f.Settings.ProtectExistingInstallers() with { GogArchiveDirectory = relative, GogArchiveIdentity = null });

    private static void CopyArchiveForRebinding(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)));
    }
}
