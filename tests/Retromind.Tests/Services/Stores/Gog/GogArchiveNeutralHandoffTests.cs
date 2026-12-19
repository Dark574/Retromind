using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private static DownloadJob NeutralJob(Fixture f, GogArchivePackageReceipt receipt, Guid operation,
        bool pin = true, bool retry = false, GogOriginalScope? originals = null) =>
        new(operation, "installed-" + receipt.Assignment.ProductId, DownloadStore.Gog, DownloadKind.Update,
            receipt.PackageRevision, false, false, false, DownloadState.Completed, PayloadReady: true,
            Platform: GogInstallerArchive.GetPlatformName(receipt.Platform), StoreGameId: receipt.Assignment.ProductId,
            PayloadRevision: receipt.PackageRevision, ArchiveTarget: GogArchiveTarget.Capture(f.Settings),
            ArchiveInstallConsent: f.Settings.GogCleanupConsent, ArchiveInstallApplied: true,
            InstalledArchiveGeneration: pin ? receipt.GenerationId : null, GogArchivePendingAfterInstall: retry,
            OriginalScope: originals);

    private static void SeedHandoffs(Fixture f, DownloadJob[] pending, DownloadJob[]? jobs = null,
        GogArchiveLibraryCompletion[]? proofs = null)
    {
        using var queue = new DownloadQueueStore(f.Root.GetPath("downloads.json"));
        queue.Load();
        queue.Save(jobs ?? [], pendingArchiveJobs: pending, pendingArchiveInstalls: proofs);
    }

    private static DownloadQueueStore.QueueState ReadHandoffs(Fixture f)
    {
        using var queue = new DownloadQueueStore(f.Root.GetPath("downloads.json"));
        return queue.Load();
    }

    private static void MarkHistoricalRemoval(Fixture f, GogArchivePackageReceipt previous,
        GogArchivePackageReceipt replacement, Guid operation)
    {
        foreach (var path in PartPaths(f, previous)) File.Delete(path);
        var journal = new GogArchiveCleanupProgress(operation, replacement.GenerationId, f.Settings.GogCleanupConsent!.Value,
            false, [.. previous.Files.Select((_, index) => new GogArchiveCleanupStep(index, GogArchiveCleanupStepState.Removed))]);
        EditReceipt(f, previous, json => json["cleanup"] = JsonSerializer.SerializeToNode(journal,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private static DownloadSettings RotateCleanup(Fixture f) => GogArchiveVolume.Validate(f.Settings).AllowFutureCleanup(f.Settings);

    private static async Task<GogArchivePackageReceipt> ReadHandoffReceipt(Fixture f, GogArchivePackageReceipt receipt) =>
        Assert.Single((await f.Store.LoadOverviewAsync(f.Settings)).Receipts, r => r.GenerationId == receipt.GenerationId);

    [Theory]
    [InlineData("Foundation", "1446930743", "alpha 1.12.0.19", "alpha 1.12.0.20", 1, false)]
    [InlineData("Project Zomboid", "1453298883", "42.22.2", "42.23.0", 0, true)]
    [InlineData("Wartales", "1272361289", "1.0.49946", "1.0.49997", 6, false)]
    public async Task NeutralHandoff_ReferenceCasesSurviveAProcessRestart(string product, string id, string previousVersion,
        string version, int binParts, bool linux)
    {
        using var f = new Fixture();
        var platform = linux ? GogInstallPlatform.Linux : GogInstallPlatform.Windows;
        var old = await f.Publish(id, previousVersion, "previous " + product, platform: platform, binParts: binParts, legacyLayout: true);
        var operation = Guid.NewGuid();
        var redundant = product == "Wartales";
        var next = await f.Publish(id, version, "new " + product, [old], platform: platform, binParts: binParts,
            legacyLayout: !redundant, withCleanupConsent: !redundant, combinedInstallation: redundant ? null : operation);
        RemoveRecordedModes(f, old, 3);
        if (!redundant) RemoveRecordedModes(f, next, 3);
        MarkHistoricalRemoval(f, old, next, operation);
        var retry = product == "Foundation";
        var job = NeutralJob(f, next, operation, pin: linux, retry: retry);
        var before = File.ReadAllBytes(ReceiptPath(f, old));
        SeedHandoffs(f, [job], retry ? [job] : []);
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(RotateCleanup(f)));
        using var monitor = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, next).ToArray());
        await RunHandoffProcess(f);
        var state = ReadHandoffs(f);
        Assert.Empty(state.PendingArchiveJobs!);
        if (retry) Assert.False(Assert.Single(state.Jobs).GogArchivePendingAfterInstall);
        var completed = await ReadHandoffReceipt(f, next);
        Assert.Equal(next.GenerationId, completed.GenerationId);
        if (redundant)
        {
            Assert.Null(completed.InstallCleanup);
            Assert.Null(completed.OriginalPublication);
        }
        else
        {
            Assert.True(completed.InstallCleanup!.Completed);
            Assert.True(completed.CleanupAuthorityRetired);
        }
        Assert.Equal(before, File.ReadAllBytes(ReceiptPath(f, old)));
        var snapshot = File.ReadAllBytes(ReceiptPath(f, next));
        await RunHandoffProcess(f);
        Assert.Equal(snapshot, File.ReadAllBytes(ReceiptPath(f, next)));
        Assert.All(monitor.CountOpens(), file => Assert.Equal(0, file.Value));
        Assert.All(PartPaths(f, old), path => Assert.False(File.Exists(path)));
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task NeutralHandoff_RogueTraderHistoricalOriginalClaimsAndNewerSourcesStayIndependent()
    {
        using var f = new Fixture();
        const string product = "1347700224";
        var names = Enumerable.Range(1, 10).Select(i => $"setup_original_{i}.exe").ToArray();
        foreach (var name in names)
        {
            f.Root.CreateFile("Archive/Game/" + name, "original " + name);
            f.Root.CreateFile("Archive/Game/" + Path.GetFileNameWithoutExtension(name) + "-1.bin", "data " + name);
        }
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings, await f.Store.LoadAsync(f.Settings),
            new(product, "Rogue Trader", "Game", InstallerSets: [.. names.Select(n => new GogArchiveInstallerReference("Game", n))],
                DirectoryWide: true))).Status);
        var sets = await f.Store.ReadOriginalsAsync(f.Settings);
        await f.Store.SaveOriginalsAsync(f.Settings, sets.Select(s => new GogOriginalSelection(s, GogOriginalDecisionKind.Approved, OriginalVariant)).ToArray());
        var operation = Guid.NewGuid();
        var scope = Assert.IsType<GogOriginalScope>(GogArchiveManifestStore.CaptureOriginalScope(f.Settings, operation, [product]));
        Assert.Equal(10, scope.Claims.Length);
        var previous = await f.Publish(product, "Windows 1.7.1.2340 Release", "earlier", binParts: 8, legacyLayout: true);
        var auth = GogArchiveInstallAuthorization.Capture(f.Settings, operation)! with { OriginalScope = scope, Completion = GogOriginalCompletion.QueuedInstallation };
        var old = await f.Publish(product, "Windows 1.7.1.6 Release", "old base", binParts: 8,
            installedRevision: previous.PackageRevision, installAuthorization: auth, legacyLayout: true);
        RemoveRecordedModes(f, previous, 3);
        RemoveRecordedModes(f, old, 3);
        MarkHistoricalRemoval(f, previous, old, operation);
        Assert.Equal(10, old.OriginalPublication!.Originals.Length);
        var latest = await f.Publish(product, "Windows 1.7.2.2442 Release", "new base", binParts: 8);
        var dlcs = new List<GogArchivePackageReceipt>();
        for (var i = 1; i <= 9; i++)
        {
            var id = (9000 + i).ToString();
            var a = await f.Publish(id, "1", "old dlc " + i, parent: product);
            var b = await f.Publish(id, "2", "second dlc " + i, [a], parent: product);
            var c = await f.Publish(id, "3", "current dlc " + i, [b], parent: product);
            MarkHistoricalRemoval(f, a, b, operation);
            MarkHistoricalRemoval(f, b, c, operation);
            dlcs.AddRange([a, b, c]);
        }
        var revocation = (await f.Store.ReadOriginalsAsync(f.Settings)).Single(s => s.Key.Installer.FileName == names[0]);
        await f.Store.SaveOriginalsAsync(f.Settings, [new(revocation, GogOriginalDecisionKind.Revoked)]);
        var decisionPath = Path.Combine(f.Archive, ".retromind-gog-original-decisions-v1.json");
        var decisionsBefore = File.ReadAllBytes(decisionPath);
        var unaffected = dlcs.Append(latest).Append(previous).ToDictionary(r => ReceiptPath(f, r), r => File.ReadAllBytes(ReceiptPath(f, r)));
        var stagingJob = Guid.NewGuid();
        var staging = GogInstallerArchive.GetQueuedStagingDirectory(product, "windows", latest.PackageRevision, stagingJob, 0);
        Directory.CreateDirectory(staging);
        foreach (var part in latest.Files)
            File.Copy(Path.Combine(f.Archive, latest.SourceDirectory, part.RelativePath), Path.Combine(staging, part.RelativePath));
        GogInstallerPayload.RememberArchiveRetry(staging, latest.PackageRevision);
        var stagingIdentity = StoreDirectoryDeletionHelper.CaptureDirectory(staging);
        using (var directory = new LinuxFileSystemHelper.DirectoryHandle(staging, stagingIdentity.Entry))
        {
            var evidence = GogStagingEvidence.Begin(directory, latest.PackageRevision, stagingJob) with
            {
                PayloadRevision = latest.PackageRevision,
                Parts = latest.Files.ToDictionary(part => part.RelativePath,
                    part => directory.ObserveFile(part.RelativePath)!.Value, StringComparer.Ordinal),
                ArchiveReservation = directory.ObserveFile(GogInstallerPayload.ArchiveRetryName)
            };
            evidence.Save(stagingIdentity, directory, null, null);
            Assert.True(Assert.IsType<GogStagingEvidence>(GogStagingEvidence.Read(directory)?.Evidence).MatchesParts(directory));
        }
        var stagingFiles = Directory.GetFiles(staging).ToDictionary(path => path, File.ReadAllBytes);
        var library = f.Root.CreateFile("Games/RogueTrader/version", latest.VersionLabel!);
        var job = NeutralJob(f, old, operation, originals: scope);
        SeedHandoffs(f, [job]);
        var settings = RotateCleanup(f);
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(settings));
        using (var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, old).Concat(PartPaths(f, latest)).Concat(stagingFiles.Keys).ToArray()))
        {
            await RunHandoffProcess(f);
            Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
        }
        var completed = await ReadHandoffReceipt(f, old);
        Assert.True(completed.InstallCleanup!.Completed);
        Assert.True(completed.CleanupAuthorityRetired);
        Assert.True(completed.OriginalPublication!.QueueCompleted);
        Assert.Equal(old.OriginalPublication.Originals.ToArray(), completed.OriginalPublication.Originals.ToArray());
        Assert.Equal(decisionsBefore, File.ReadAllBytes(decisionPath));
        Assert.All(unaffected, pair => Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key)));
        Assert.Equal(latest.VersionLabel, File.ReadAllText(library));
        Assert.All(stagingFiles, pair => Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key)));
        Assert.All(names, name => Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + name))));
        Assert.Empty(ReadHandoffs(f).PendingArchiveJobs!);
        var manager = new DownloadManagerService(f.Root.GetPath("downloads.json"), new RecordingErrorService(), TimeProvider.System);
        manager.Start(settings, (_, _) => throw new InvalidOperationException());
        try
        {
            var plan = new GogArchiveManifestStore.RemovalIndex(await ReadRemovalOverview(f))
                .Prepare(settings, product, old.GenerationId, manager.GetArchiveUse);
            Assert.Equal(ArchiveUse.None, plan.Use);
            Assert.True(plan.CanPlan, plan.Block.ToString());
        }
        finally { await manager.StopAsync(); manager.Release(); }
        // Even explicitly replaying the old settings cannot reactivate the retired authority.
        await f.Store.RunCleanupAsync(f.Settings, [], () => true);
        Assert.All(PartPaths(f, old).Concat(PartPaths(f, latest)), path => Assert.True(File.Exists(path)));
        Assert.All(names, name => Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + name))));
    }

    [Theory]
    [InlineData("keep-all")]
    [InlineData("missing")]
    [InlineData("rotated")]
    public async Task NeutralHandoff_PublishedDlcProofRetiresAuthorityButLeavesUnconfirmedProofs(string mode)
    {
        using var f = new Fixture();
        await f.Publish("11", "1", "base");
        var previous = await f.Publish("22", "1", "old dlc", parent: "11");
        var auth = GogArchiveInstallAuthorization.Capture(f.Settings, Guid.NewGuid())!;
        var next = await f.Publish("22", "2", "dlc", parent: "11", installedRevision: previous.PackageRevision, installAuthorization: auth);
        var unmatchedPrevious = await f.Publish("33", "1", "another old dlc", parent: "11");
        var unmatched = await f.Publish("33", "2", "another dlc", [unmatchedPrevious], parent: "11", combinedInstallation: Guid.NewGuid());
        var unmatchedBefore = File.ReadAllBytes(ReceiptPath(f, unmatched));
        var proof = new GogArchiveLibraryCompletion(GogArchiveInstallCompletion.From(next, auth)!, "installed",
            new(Guid.NewGuid().ToString("N"), next.PackageRevision, new string('A', 64)), IsDlc: true, Published: true);
        var other = proof with { Published = false, Archive = proof.Archive with { Operation = Guid.NewGuid() } };
        var settings = mode switch
        {
            "keep-all" => f.Settings.ProtectExistingInstallers(),
            "missing" => f.Settings with { GogCleanupExplicitConfirmation = null },
            _ => RotateCleanup(f)
        };
        SeedHandoffs(f, [], proofs: [proof, other]);
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(settings));
        using var monitor = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, previous).Concat(PartPaths(f, next)).ToArray());
        await RunHandoffProcess(f);
        Assert.Equal(other, Assert.Single(ReadHandoffs(f).PendingArchiveInstalls!));
        var completed = await ReadHandoffReceipt(f, next);
        Assert.True(completed.InstallCleanup!.Completed);
        Assert.True(completed.CleanupAuthorityRetired);
        Assert.False((await ReadHandoffReceipt(f, unmatched)).InstallCleanup!.Completed);
        Assert.Equal(unmatchedBefore, File.ReadAllBytes(ReceiptPath(f, unmatched)));
        Assert.Equal(GogArchiveCleanupRun.Finished, await f.Store.RunCleanupAsync(f.Settings, [], () => true));
        Assert.All(monitor.CountOpens(), file => Assert.Equal(0, file.Value));
        Assert.All(PartPaths(f, previous), path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeutralHandoff_PreparedOriginalOperationRemainsRetiredAfterReplay(bool alreadyTransferred)
    {
        using var f = new Fixture();
        var scope = await ApproveParts(f, twice: true);
        var receipt = await f.Publish("11", "current", "new");
        var applied = new StoreInstallationReceipt(Guid.NewGuid().ToString("N"), receipt.PackageRevision, new string('A', 64));
        var prepared = new GogPreparedOriginalInstall(f.Settings.GogCleanupConsent!.Value, receipt.GenerationId,
            receipt.VerifiedUtc, scope, applied);
        var job = NeutralJob(f, receipt, Guid.NewGuid(), pin: false) with
        {
            ArchiveInstallApplied = false, ArchiveInstallConsent = null, PreparedOriginals = prepared
        };
        if (alreadyTransferred)
            Assert.Single((await f.Store.RunCompletionCleanupAsync(f.Settings, [job], [], () => true, transferOnly: true)).Jobs);
        var decisions = File.ReadAllBytes(Path.Combine(f.Archive, ".retromind-gog-original-decisions-v1.json"));
        var settings = RotateCleanup(f);
        var original = f.Root.GetPath("Archive/Game/" + OriginalExe);
        using var monitor = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, receipt).Append(original).ToArray());
        Assert.Single((await f.Store.RunCompletionCleanupAsync(settings, [job], [], () => true)).Jobs);
        var batch = Assert.Single((await ReadHandoffReceipt(f, receipt)).PreparedPublications);
        Assert.Equal(scope.Operation, batch.Operation);
        Assert.True(batch.CleanupAuthorityRetired);
        Assert.Equal(alreadyTransferred ? 2 : 0, batch.Originals.Length);
        Assert.Single((await f.Store.RunCompletionCleanupAsync(f.Settings, [job], [], () => true)).Jobs);
        Assert.True(File.Exists(original));
        Assert.Equal(decisions, File.ReadAllBytes(Path.Combine(f.Archive, ".retromind-gog-original-decisions-v1.json")));
        Assert.All(monitor.CountOpens(), file => Assert.Equal(0, file.Value));
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("revision")]
    [InlineData("operation")]
    [InlineData("payload")]
    [InlineData("missing-file")]
    [InlineData("changed-file")]
    [InlineData("target")]
    [InlineData("publication")]
    public async Task NeutralHandoff_UnconfirmedPublicationKeepsItsCompletion(string scenario)
    {
        using var f = new Fixture();
        var previous = await f.Publish("11", "1", "old");
        var operation = Guid.NewGuid();
        var next = await f.Publish("11", "2", "new", [previous], combinedInstallation: operation);
        var job = NeutralJob(f, next, operation);
        job = scenario switch
        {
            "generation" => job with { InstalledArchiveGeneration = new string('A', 64) },
            "revision" => job with { Revision = new string('B', 64) },
            "operation" => job with { Id = Guid.NewGuid() },
            "payload" => job with { PayloadRevision = new string('C', 64) },
            "target" => job with { ArchiveTarget = job.ArchiveTarget! with { Directory = "wrong" } },
            _ => job
        };
        if (scenario == "missing-file") File.Delete(f.PartPath(next));
        if (scenario == "changed-file") File.WriteAllText(f.PartPath(next), "changed");
        if (scenario == "publication") File.Delete(ReceiptPath(f, next));
        var result = await f.Store.RunCompletionCleanupAsync(RotateCleanup(f), [job], [], () => true);
        Assert.Empty(result.Jobs);
        if (scenario != "publication") Assert.False((await ReadHandoffReceipt(f, next)).InstallCleanup!.Completed);
        Assert.All(PartPaths(f, previous), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task NeutralHandoff_BusyArchiveAndFailedReceiptSyncLeaveTheJobRepeatable()
    {
        using var f = new Fixture();
        var previous = await f.Publish("11", "1", "old");
        var operation = Guid.NewGuid();
        var next = await f.Publish("11", "2", "new", [previous], combinedInstallation: operation);
        var job = NeutralJob(f, next, operation);
        var settings = f.Settings.ProtectExistingInstallers();
        using (var lease = File.Open(Path.Combine(f.Archive, GogArchiveManifest.LeaseName), FileMode.Open, FileAccess.ReadWrite))
        {
            Assert.True(Retromind.Helpers.LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(lease));
            var busy = await f.Store.RunCompletionCleanupAsync(settings, [job], [], () => true);
            Assert.Equal(GogArchiveCleanupRun.Busy, busy.Status);
            Assert.Empty(busy.Jobs);
        }
        var interrupted = new GogArchiveManifestStore((phase, _) =>
        {
            if (phase == GogArchiveManifestCheckpoint.BeforeDirectorySync) throw new IOException("injected sync failure");
        });
        Assert.Empty((await interrupted.RunCompletionCleanupAsync(settings, [job], [], () => true)).Jobs);
        Assert.Single((await f.Store.RunCompletionCleanupAsync(settings, [job], [], () => true)).Jobs);
        Assert.True((await ReadHandoffReceipt(f, next)).CleanupAuthorityRetired);
        Assert.All(PartPaths(f, previous), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task NeutralHandoff_RepeatedUpdateCyclesDoNotAccumulateCompletedJobs()
    {
        using var root = new Fixture();
        var previous = await root.Publish("11", "1", "version 1");
        var settings = root.Settings;
        var publications = new List<GogArchivePackageReceipt> { previous };
        for (var version = 2; version <= 4; version++)
        {
            using var f = new Fixture(root: root.Root, confirmed: settings);
            var operation = Guid.NewGuid();
            var next = await f.Publish("11", version.ToString(), "version " + version, [previous], combinedInstallation: operation);
            publications.Add(next);
            SeedHandoffs(f, [NeutralJob(f, next, operation)]);
            settings = version % 2 == 0 ? f.Settings.ProtectExistingInstallers() : RotateCleanup(f);
            f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(settings));
            await RunHandoffProcess(f);
            Assert.Empty(ReadHandoffs(f).PendingArchiveJobs!);
            Assert.True((await ReadHandoffReceipt(f, next)).CleanupAuthorityRetired);
            previous = next;
        }
        Assert.All(publications.SelectMany(p => PartPaths(root, p)), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task PrivateMount_NeutralHandoffOnlyAcceptsTheConfirmedRemountedArchive()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var f = new Fixture(useMount: true);
        var previous = await f.Publish("11", "1", "old", legacyLayout: true);
        var operation = Guid.NewGuid();
        var next = await f.Publish("11", "2", "new", [previous], combinedInstallation: operation, legacyLayout: true);
        RemoveRecordedModes(f, next, 3);
        var job = NeutralJob(f, next, operation);
        var settings = f.Settings.ProtectExistingInstallers();
        GogArchiveManifestTests.MountCommand("umount", f.Archive);
        try
        {
            Assert.Empty((await f.Store.RunCompletionCleanupAsync(settings, [job], [], () => true)).Jobs);
            var foreign = f.Root.CreateDirectory("Foreign");
            GogArchiveManifestTests.MountCommand("mount", "--bind", foreign, f.Archive);
            try { Assert.Empty((await f.Store.RunCompletionCleanupAsync(settings, [job], [], () => true)).Jobs); }
            finally { GogArchiveManifestTests.MountCommand("umount", f.Archive); }
        }
        finally { GogArchiveManifestTests.MountCommand("mount", "--bind", f.Root.GetPath("Disk"), f.Archive); }
        Assert.Single((await f.Store.RunCompletionCleanupAsync(settings, [job], [], () => true)).Jobs);
        Assert.True((await ReadHandoffReceipt(f, next)).CleanupAuthorityRetired);
        Assert.All(PartPaths(f, previous), path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData("BeforeFileSync")]
    [InlineData("BeforeRename")]
    [InlineData("AfterRename")]
    [InlineData("BeforeDirectorySync")]
    [InlineData("Synced")]
    [InlineData("queue-BeforeDirectorySync")]
    [InlineData("queue-Synced")]
    public async Task NeutralHandoff_ReceiptAndQueueProcessExitCanBeResumed(string boundary)
    {
        using var f = new Fixture();
        var previous = await f.Publish("11", "1", "old");
        var operation = Guid.NewGuid();
        var next = await f.Publish("11", "2", "new", [previous], combinedInstallation: operation);
        SeedHandoffs(f, [NeutralJob(f, next, operation)]);
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(RotateCleanup(f)));
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
            f.Root.RootPath, "neutral-handoff-exit", boundary }) info.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(info, TimeSpan.FromSeconds(60));
        Assert.True(code == 73, stdout + stderr);
        // The atomic queue may already contain the new snapshot after a rename.
        if (ReadHandoffs(f).PendingArchiveJobs!.Count != 0) await RunHandoffProcess(f);
        Assert.Empty(ReadHandoffs(f).PendingArchiveJobs!);
        var completed = await ReadHandoffReceipt(f, next);
        Assert.True(completed.InstallCleanup!.Completed);
        Assert.True(completed.CleanupAuthorityRetired);
        await f.Store.RunCleanupAsync(f.Settings, [], () => true);
        Assert.All(PartPaths(f, previous).Concat(PartPaths(f, next)), path => Assert.True(File.Exists(path)));
    }

    private static async Task<int> RunNeutralHandoffExitAsync(string root, DownloadSettings settings, string boundary)
    {
        var store = new GogArchiveManifestStore((phase, _) =>
        {
            if (phase.ToString() == boundary) Environment.Exit(73);
        });
        var manager = new DownloadManagerService(Path.Combine(root, "downloads.json"), new RecordingErrorService(), TimeProvider.System,
            checkpoint => { if ("queue-" + checkpoint == boundary) Environment.Exit(73); });
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Start(settings, (_, _) => throw new InvalidOperationException(), archiveHandoff: async (selection, jobs, proofs, current, prepare) =>
        {
            var result = await store.RunCompletionCleanupAsync(selection, jobs, proofs, current, stagingReceiptReplacing: prepare);
            done.TrySetResult();
            return result;
        });
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(20)); }
        finally { await manager.StopAsync(); manager.Release(); }
        return 2;
    }
}
