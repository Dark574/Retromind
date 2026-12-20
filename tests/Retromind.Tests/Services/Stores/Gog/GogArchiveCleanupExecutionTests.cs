using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CleanupPrunesOnlyEmptyManagedGenerationFoldersAndKeepsTheRecordedHistory(bool manual, bool userContent)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1.0", "previous", legacyLayout: true);
        var replacement = await fixture.Publish("11", "2.0", "replacement", [old]);
        var oldFolder = Path.Combine(fixture.Archive, old.SourceDirectory);
        var versions = Path.GetDirectoryName(oldFolder)!;
        var gameFolder = Path.GetDirectoryName(versions)!;
        var custom = Directory.CreateDirectory(Path.Combine(versions, "My spare folder")).FullName;
        var userDirectory = Path.Combine(oldFolder, "User data");
        if (userContent)
            Directory.CreateDirectory(userDirectory);
        var settings = manual ? fixture.Settings.ProtectExistingInstallers() : fixture.Settings;

        if (manual)
        {
            var preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
            var candidate = Assert.Single(preview.ManualRows);
            var result = await fixture.Store.RemoveReviewedInstallerAsync(settings, preview, candidate, () => true, default);
            Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
            Assert.Equal(old.Files.Length, result.Removed.Count);
        }
        else
        {
            var job = Completion(settings, replacement, old);
            Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(settings, [job], () => true));
        }

        Assert.False(File.Exists(fixture.PartPath(old)));
        Assert.Equal(userContent, Directory.Exists(oldFolder));
        Assert.Equal(userContent, Directory.Exists(userDirectory));
        Assert.True(Directory.Exists(custom));
        Assert.True(Directory.Exists(versions));
        Assert.True(Directory.Exists(gameFolder));
        Assert.Equal("replacement", File.ReadAllText(fixture.PartPath(replacement)));
        var overview = await fixture.Store.LoadOverviewAsync(settings);
        Assert.Empty(overview.Issues);
        var retired = Assert.Single(overview.Receipts, item => item.GenerationId == old.GenerationId);
        Assert.Equal(old.Files.Length, retired.Cleanup!.Steps.Length);
        Assert.All(retired.Cleanup.Steps, step => Assert.Equal(GogArchiveCleanupStepState.Removed, step.State));
        var local = fixture.Store.CheckLocalInventory(settings, default);
        Assert.Equal(GogArchiveLocalStatus.Complete, local.Status);
        Assert.Empty(local.Findings);
        var integrity = await fixture.Store.CheckGenerationIntegrityAsync(settings, retired, null, default);
        Assert.Equal(GogArchiveIntegrityStatus.Complete, integrity.Status);
        Assert.Equal(old.Files.Length, integrity.Files.Count);
        Assert.All(integrity.Files, file => Assert.Equal(GogArchiveIntegrityFinding.Removed, file.Finding));

        var backup = await fixture.Store.CaptureBackupAsync(settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Status);
        Assert.Contains(backup.Data!.Files, file => file.Path == retired.Assignment.RelativePath + "/" + retired.FileName);
        var restore = await fixture.Store.PreviewBackupRestoreAsync(settings, backup.Data, default);
        Assert.All(restore.Entries, entry => Assert.Equal(GogArchiveRestoreState.Identical, entry.State));
        if (!userContent)
        {
            File.Move(Path.Combine(fixture.Archive, GogArchiveManifest.FileName), fixture.Root.GetPath("manifest.saved"));
            var manifestBackup = Path.Combine(fixture.Archive, GogArchiveManifest.BackupName);
            if (File.Exists(manifestBackup))
                File.Move(manifestBackup, fixture.Root.GetPath("manifest-backup.saved"));
            var recovery = await fixture.Store.PlanRecoveryAsync(settings);
            Assert.Empty(recovery.Issues);
            Assert.Equal(old.Assignment.ProductId, Assert.Single(recovery.Proposals).Assignment.ProductId);
        }
    }

    [Fact]
    public async Task AUserCreatedSubdirectoryInsideVersionsIsKeptAfterReviewedRemoval()
    {
        using var fixture = new Fixture();
        var old = await fixture.AdoptInPlace("Versions/My own directory", version: "1");
        var replacement = await fixture.Publish("11", "2", "replacement", [old], platform: GogInstallPlatform.Linux);
        var settings = fixture.Settings.ProtectExistingInstallers();
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(settings, default);
        var result = await fixture.Store.RemoveReviewedInstallerAsync(settings, preview, Assert.Single(preview.ManualRows),
            () => true, default);

        Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
        Assert.Single(result.Removed);
        var oldFolder = Path.Combine(fixture.Archive, old.SourceDirectory);
        Assert.True(Directory.Exists(oldFolder));
        Assert.Empty(Directory.GetFileSystemEntries(oldFolder));
        Assert.Equal("replacement", File.ReadAllText(fixture.PartPath(replacement)));
    }

    [Fact]
    public async Task FailureToRemoveAnEmptyGenerationFolderKeepsSuccessfulFileRemovalResults()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "previous", platform: GogInstallPlatform.Linux, legacyLayout: true);
        var replacement = await fixture.Publish("11", "2", "replacement", [old], platform: GogInstallPlatform.Linux);
        var oldFolder = Path.Combine(fixture.Archive, old.SourceDirectory);
        var versions = Path.GetDirectoryName(oldFolder)!;
        var initialMode = File.GetUnixFileMode(versions);
        var blocked = false;
        var store = new GogArchiveManifestStore((step, _) =>
        {
            if (step == GogArchiveManifestCheckpoint.CleanupResultSaved)
            {
                File.SetUnixFileMode(versions, initialMode & ~(UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
                blocked = true;
            }
        });

        try
        {
            var result = await store.RunCleanupAsync(fixture.Settings, [Completion(fixture.Settings, replacement, old)], () => true);
            Assert.Equal(GogArchiveCleanupRun.Finished, result);
            Assert.True(blocked);
            Assert.True(Directory.Exists(oldFolder));
            Assert.Empty(Directory.GetFileSystemEntries(oldFolder));
            var receipt = Find(await store.PreviewCleanupAsync(fixture.Settings), old).Previous;
            Assert.True(receipt.IsFullyRemoved);
            Assert.Equal("replacement", File.ReadAllText(fixture.PartPath(replacement)));
        }
        finally { File.SetUnixFileMode(versions, initialMode); }
    }

    [Fact]
    public async Task CleanupRequiresCompletedExactQueueGenerationAndReadsOneReplacementForMultiplePredecessors()
    {
        using var fixture = new Fixture();
        var original = await fixture.Publish("11", "1", "one");
        var middle = await fixture.Publish("11", "2", "two", [original]);
        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true));
        var replacement = await fixture.Publish("11", "3", "new", [original, middle]);
        var linux = await fixture.Publish("11", "4", "native", platform: GogInstallPlatform.Linux);
        var german = await fixture.Publish("11", "5", "deutsch", language: "de");
        fixture.Root.CreateFile("Archive/Game_11/mod.exe", "MOD");
        fixture.Root.CreateFile("Archive/Game_11/mod-1.bin", "data");
        fixture.Root.CreateFile("Archive/Game_11/user.txt", "notes");
        var proofs = new List<string>();
        var store = new GogArchiveManifestStore((phase, path) =>
        {
            if (phase == GogArchiveManifestCheckpoint.CleanupFileChecked)
                proofs.Add(path);
        });

        var oldFiles = new[] { original, middle }.SelectMany(receipt => receipt.Files.Select(file =>
            $"{receipt.SourceDirectory}/{file.RelativePath} ")).ToArray();
        var expected = fixture.PayloadSnapshot().Where(path => !oldFiles.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal))).ToArray();
        Assert.Equal(GogArchiveCleanupRun.Finished, await store.RunCleanupAsync(fixture.Settings, [], () => true));
        Assert.Equal(expected, fixture.PayloadSnapshot());
        Assert.Equal(4, proofs.Count);
        Assert.Equal(2, proofs.Count(path => path.StartsWith(replacement.SourceDirectory + "/", StringComparison.Ordinal)));
        Assert.True(File.Exists(fixture.PartPath(linux)));
        Assert.True(File.Exists(fixture.PartPath(german)));
        var overview = await store.LoadOverviewAsync(fixture.Settings);
        Assert.All(overview.Receipts.Where(receipt => receipt.GenerationId == original.GenerationId ||
            receipt.GenerationId == middle.GenerationId), receipt =>
        {
            Assert.Equal(2, receipt.Cleanup!.Steps.Length);
            Assert.All(receipt.Cleanup.Steps, step => Assert.Equal(GogArchiveCleanupStepState.Removed, step.State));
        });
        Assert.Equal(new[] { original.GenerationId, middle.GenerationId }.Order(StringComparer.Ordinal),
            overview.Receipts.Where(receipt => receipt.Cleanup?.HasRemoval == true)
                .Select(receipt => receipt.GenerationId).Order(StringComparer.Ordinal));
        var local = store.CheckLocalInventory(fixture.Settings, default);
        Assert.Equal(GogArchiveLocalStatus.Complete, local.Status);
        Assert.DoesNotContain(local.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.MissingInstaller);
    }

    [Fact]
    public async Task ActualQueueDurabilityGatesCleanupAndStoreReloadConfirmsUncertainCompletion()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "old");
        var replacement = await fixture.Publish("11", "2", "replacement", [old]);
        var plan = Completion(fixture.Settings, replacement, old).ArchiveDownload!;
        var queuePath = fixture.Root.GetPath("queue", "downloads.json");
        var beforeSync = 0;
        var cleanupCalls = 0;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System, phase =>
        {
            if (phase == DownloadQueueCheckpoint.BeforeDirectorySync && Interlocked.Increment(ref beforeSync) == 3)
                throw new IOException("Synthetic error after queue rename.");
        });
        manager.Changed += () =>
        {
            if (manager.PersistenceFailed)
                finished.TrySetResult();
        };
        manager.Start(fixture.Settings, (_, _) => Task.FromResult(new DownloadOutcome(DownloadState.Completed,
            ResolvedRevision: replacement.PackageRevision, PublishedArchiveGeneration: replacement.GenerationId)),
            archiveHandoff: async (selection, entries, installs, current, stagingReceiptReplacing) =>
            {
                if (entries.Count > 0) Interlocked.Increment(ref cleanupCalls);
                return await fixture.Store.RunCompletionCleanupAsync(selection, entries, installs, current, stagingReceiptReplacing: stagingReceiptReplacing);
            });
        try
        {
            Assert.Equal(1, manager.EnqueueArchives([plan]));
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(0, cleanupCalls);
            Assert.True(File.Exists(fixture.PartPath(replacement)));
        }
        finally { await manager.StopAsync(); manager.Release(); }

        var recovered = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System);
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        recovered.Start(fixture.Settings, (_, _) => throw new InvalidOperationException("The successful job needs no download."),
            archiveHandoff: async (selection, entries, installs, current, stagingReceiptReplacing) =>
            {
                var run = await fixture.Store.RunCompletionCleanupAsync(selection, entries, installs, current, stagingReceiptReplacing: stagingReceiptReplacing);
                processed.TrySetResult();
                return run;
            });
        try
        {
            await processed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.False(File.Exists(fixture.PartPath(old)));
            Assert.Equal(replacement.GenerationId, Assert.Single(recovered.Snapshot()).Job.PublishedArchiveGeneration);
        }
        finally { await recovered.StopAsync(); recovered.Release(); }
    }

    [Fact]
    public async Task ApprovedOriginalsAreBoundToCompleteJobsAndKeepTheirUserFiles()
    {
        using var fixture = new Fixture();
        var original = await fixture.AdoptInPlace(version: "0.9");
        var originalSet = Assert.Single(await fixture.Store.ReadOriginalsAsync(fixture.Settings));
        await fixture.Store.SeedHistoricalOriginalsAsync(fixture.Settings,
            [new(originalSet, GogOriginalDecisionKind.Approved, originalSet.ProvenVariant)]);
        Assert.True(Assert.Single(await fixture.Store.ReadOriginalsAsync(fixture.Settings)).Approved);
        var replacement = await fixture.Publish("11", "1", "new", [original], platform: GogInstallPlatform.Linux);
        var user = fixture.Root.CreateFile("Archive/My custom game/notes.txt", "external notes");
        var completion = Completion(fixture.Settings, replacement, original);

        await fixture.Store.RunCleanupAsync(fixture.Settings, [completion], () => true);
        var waiting = Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts,
            receipt => receipt.GenerationId == original.GenerationId);
        Assert.Null(waiting.Cleanup);
        Assert.True(File.Exists(fixture.PartPath(original)));
        await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true);
        Assert.True(File.Exists(fixture.PartPath(original)));
        var preview = await fixture.Store.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var row = Assert.Single(preview.ManualRows, row => row.Previous?.GenerationId == original.GenerationId);
        preview = await SeedHistoricalReviewAsync(fixture, fixture.Settings, preview, row);
        row = Assert.Single(preview.ManualRows, row => row.Previous?.GenerationId == original.GenerationId);
        Assert.Equal(GogArchiveCleanupRun.Finished, (await fixture.Store.RemoveReviewedInstallerAsync(fixture.Settings,
            preview, row, () => true, default)).Status);
        Assert.False(File.Exists(fixture.PartPath(original)));
        Assert.Equal("external notes", File.ReadAllText(user));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
    }

    [Fact]
    public async Task SharedChangedMissingAndDeniedFilesStayProtectedWhileOtherDlcAndProductJobsProceed()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "one");
        var next = await fixture.Publish("11", "2", "two", [old]);
        var dlc = await fixture.Publish("22", "1", "dlc", parent: "11");
        var dlcNext = await fixture.Publish("22", "2", "dlc updated", [dlc], parent: "11");
        var shared = await fixture.Publish("33", "1", "shared");
        var sharedNext = await fixture.Publish("33", "2", "next", [shared]);
        var sharedAssignment = new GogArchiveAssignment("44", "Shared reference", shared.Assignment.RelativePath, "33");
        await fixture.AddSharedReceipt(shared, sharedAssignment);
        var denied = await fixture.Publish("55", "1", "locked", platform: GogInstallPlatform.Linux, legacyLayout: true);
        var deniedNext = await fixture.Publish("55", "2", "updated", [denied], platform: GogInstallPlatform.Linux);
        var directory = Path.GetDirectoryName(fixture.PartPath(denied))!;
        var mode = File.GetUnixFileMode(directory);
        File.Delete(fixture.PartPath(old));
        File.WriteAllText(Path.Combine(fixture.Archive, old.SourceDirectory, old.Files[1].RelativePath), "different bytes");
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings,
                [Completion(fixture.Settings, next, old), Completion(fixture.Settings, dlcNext, dlc),
                    Completion(fixture.Settings, sharedNext, shared), Completion(fixture.Settings, deniedNext, denied)], () => true));
        }
        finally { File.SetUnixFileMode(directory, mode); }

        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        Assert.Equal(GogArchiveCleanupStepState.Missing, State(old, 0));
        Assert.Equal(GogArchiveCleanupStepState.Changed, State(old, 1));
        Assert.Equal(GogArchiveCleanupStepState.Failed, State(denied, 0));
        Assert.Equal(GogArchiveCleanupFailure.AccessDenied, overview.Receipts.Single(receipt =>
            receipt.GenerationId == denied.GenerationId).Cleanup!.Steps.Single().Failure);
        Assert.Equal(GogArchiveCleanupStepState.Removed, State(dlc, 0));
        Assert.True(File.Exists(fixture.PartPath(denied)));
        Assert.True(File.Exists(fixture.PartPath(shared)));
        Assert.False(File.Exists(fixture.PartPath(dlc)));
        Assert.Equal("different bytes", File.ReadAllText(Path.Combine(fixture.Archive, old.SourceDirectory, old.Files[1].RelativePath)));

        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true,
            retry: denied.GenerationId));
        Assert.False(File.Exists(fixture.PartPath(denied)));

        GogArchiveCleanupStepState State(GogArchivePackageReceipt receipt, int index) =>
            overview.Receipts.Single(item => item.GenerationId == receipt.GenerationId).Cleanup!.Steps.Single(step => step.Index == index).State;
    }

    [Theory]
    [InlineData(GogArchiveManifestCheckpoint.BeforeRename, false)]
    [InlineData(GogArchiveManifestCheckpoint.BeforeDirectorySync, true)]
    public async Task ResultJournalFailureAfterUnlinkStopsTheRemainingInstallerParts(
        object boundary, bool resultVisible)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "original");
        var replacement = await fixture.Publish("11", "2", "replacement", [old]);
        var armed = false;
        var fault = new GogArchiveManifestStore((step, name) =>
        {
            if (step == GogArchiveManifestCheckpoint.CleanupUnlinked)
                armed = true;
            if (armed && step == (GogArchiveManifestCheckpoint)boundary && name == old.FileName)
                throw new IOException("Simulated EIO while publishing the cleanup result.", 5);
        });
        var completion = Completion(fixture.Settings, replacement, old);

        Assert.Equal(GogArchiveCleanupRun.PersistenceFailed,
            await fault.RunCleanupAsync(fixture.Settings, [completion], () => true));
        var firstPart = fixture.PartPath(old);
        var secondPart = Path.Combine(fixture.Archive, old.SourceDirectory, old.Files[1].RelativePath);
        Assert.False(File.Exists(firstPart));
        Assert.True(await CleanupPartRetained(fixture, secondPart));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
        var reopened = new GogArchiveManifestStore();
        var visible = (await reopened.LoadOverviewAsync(fixture.Settings)).Receipts.Single(receipt => receipt.GenerationId == old.GenerationId);
        Assert.Equal(resultVisible ? GogArchiveCleanupStepState.Removed : GogArchiveCleanupStepState.Pending,
            Assert.Single(visible.Cleanup!.Steps).State);

        Assert.Equal(GogArchiveCleanupRun.Finished, await reopened.RunCleanupAsync(fixture.Settings, [], () => true));
        var journal = (await reopened.LoadOverviewAsync(fixture.Settings)).Receipts.Single(receipt => receipt.GenerationId == old.GenerationId).Cleanup!;
        Assert.Equal(resultVisible ? GogArchiveCleanupStepState.Removed : GogArchiveCleanupStepState.Uncertain,
            journal.Steps.Single(step => step.Index == 0).State);
        Assert.Equal(!resultVisible, await CleanupPartRetained(fixture, secondPart));
        Assert.True(File.Exists(fixture.PartPath(replacement)));
    }

    [Theory]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupIntentSaved), true)]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupUnlinked), false)]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupDirectorySynced), false)]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupResultSaved), true)]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupResultSaved), true, true)]
    public async Task InterruptedStepResumesAfterHistoryRotationAndDoesNotInventSuccessfulRemovals(
        string boundary, bool attributable, bool gameInstallation = false)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "one");
        var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
        var next = gameInstallation
            ? await fixture.Publish("11", "2", "two", installedRevision: old.PackageRevision, installAuthorization: authorization)
            : await fixture.Publish("11", "2", "two", [old]);
        if (gameInstallation)
        {
            var progress = new GogArchiveCleanupProgress(authorization.Operation, next.GenerationId, authorization.Consent, false,
                [new(0, GogArchiveCleanupStepState.Pending)]);
            EditReceipt(fixture, old, json => json["cleanup"] = JsonSerializer.SerializeToNode(progress, JsonOptionsForAbandonment));
            EditReceipt(fixture, next, json => json["installCleanup"]!["completed"] = true);
        }
        var root = fixture.Root.RootPath;
        using (var queue = new DownloadQueueStore(fixture.Root.GetPath("downloads.json")))
        {
            queue.Load();
            var completion = gameInstallation
                ? new DownloadJob(authorization.Operation, "game-item", DownloadStore.Gog, DownloadKind.Update,
                    next.PackageRevision, false, false, false, DownloadState.Completed, Platform: "windows", StoreGameId: "11",
                    ArchiveTarget: authorization.Target, ArchiveInstallConsent: authorization.Consent, ArchiveInstallApplied: true)
                : Completion(fixture.Settings, next, old);
            queue.Save([completion]);
        }
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(fixture.Settings));
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, WorkingDirectory = root
        };
        info.ArgumentList.Add(typeof(GogArchiveCleanupTests).Assembly.Location);
        info.ArgumentList.Add("--gog-archive-cleanup-probe");
        info.ArgumentList.Add(root);
        info.ArgumentList.Add(boundary);
        using (var child = Process.Start(info)!)
        {
            try
            {
                Assert.Equal("checkpoint", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            }
            finally
            {
                if (!child.HasExited)
                    child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.NotEqual(0, child.ExitCode);
        }
        Assert.True(await CleanupPartRetained(fixture, Path.Combine(fixture.Archive, old.SourceDirectory, old.Files[1].RelativePath)));

        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true));
        var state = (await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts
            .Single(receipt => receipt.GenerationId == old.GenerationId).Cleanup!;
        Assert.Equal(attributable ? GogArchiveCleanupStepState.Removed : GogArchiveCleanupStepState.Uncertain,
            state.Steps.Single(step => step.Index == 0).State);
        if (attributable)
            Assert.Equal(GogArchiveCleanupStepState.Removed, state.Steps.Single(step => step.Index == 1).State);
        else
        {
            Assert.DoesNotContain(state.Steps, step => step.Index == 1);
            Assert.True(await CleanupPartRetained(fixture, Path.Combine(fixture.Archive, old.SourceDirectory, old.Files[1].RelativePath)));
            Assert.True(File.Exists(fixture.PartPath(next)));
        }
    }

    [Theory]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupIntentSaved))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupUnlinked))]
    public async Task ManagedManualCleanupRecoversOnlyStillIdentifiablePendingSteps(string boundary)
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "original");
        var replacement = await fixture.Publish("11", "2", "replacement", [old]);
        var settings = fixture.Settings.ProtectExistingInstallers();
        var root = fixture.Root.RootPath;
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(settings));
        var present = boundary == nameof(GogArchiveManifestCheckpoint.CleanupIntentSaved);
        var pendingPart = Path.Combine(fixture.Archive, old.SourceDirectory, old.Files[1].RelativePath);
        var remainingPart = fixture.PartPath(old);

        await Interrupt();
        Assert.Equal(present, File.Exists(pendingPart));
        var reopened = await new GogArchiveManifestStore().RefreshReviewedCleanupAsync(settings, default);
        var cleanupRow = reopened.Rows.Single(row => row.Previous.GenerationId == old.GenerationId);
        var journal = cleanupRow.Previous.Cleanup!;
        Assert.Equal(present ? GogArchiveCleanupStepState.Pending : GogArchiveCleanupStepState.Uncertain,
            Assert.Single(journal.Steps).State);
        var installer = new GogArchiveInventoryViewModel.OverviewGenerationRow(cleanupRow.Previous) { Cleanup = cleanupRow };
        var statusKey = present ? "InstallerSet.InterruptedCleanup" : "Cleanup.Reason.UncertainOutcome";
        var status = GogArchiveStrings.Get(statusKey, statusKey);
        Assert.Contains(status, installer.InstallerStatus);
        Assert.Contains(status, installer.CleanupDetails);
        Assert.True(installer.CleanupNeedsAttention);
        Assert.True(File.Exists(remainingPart));
        if (present)
        {
            await Interrupt();
            var resumed = await fixture.Store.RefreshReviewedCleanupAsync(settings, default);
            var result = await fixture.Store.RemoveReviewedInstallerAsync(settings, resumed, Assert.Single(resumed.ManualRows),
                () => true, default);
            Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
            Assert.Equal(2, result.Removed.Count);
        }
        else
        {
            var row = reopened.Rows.Single(item => item.Previous.GenerationId == old.GenerationId);
            Assert.Equal(GogArchiveCleanupReason.UncertainOutcome, row.Reason);
            Assert.Equal(GogArchiveCleanupReason.ReplacementInUse, reopened.Rows.Single(item =>
                item.Previous.GenerationId == replacement.GenerationId).Reason);
            // Returning a captured survivor changes ctime but preserves its exact object and data.
            Assert.Equal(GogCleanupPartPresence.Changed, row.Presence![old.Files[0].RelativePath]);
            Assert.Equal(old.Files[0].FileIdentity.Identity,
                LinuxFileSystemHelper.ReadEntryIdentity(remainingPart));
            Assert.Equal(GogCleanupPartPresence.Missing, row.Presence[old.Files[1].RelativePath]);
            File.WriteAllText(pendingPart, "different file with the same name");
            var checkedAgain = await new GogArchiveManifestStore().RefreshReviewedCleanupAsync(settings, default);
            Assert.Empty(checkedAgain.ManualRows);
            var persisted = checkedAgain.Rows.Single(item => item.Previous.GenerationId == old.GenerationId);
            Assert.Equal(GogArchiveCleanupStepState.Uncertain, Assert.Single(persisted.Previous.Cleanup!.Steps).State);
            Assert.Equal(GogCleanupPartPresence.Changed, persisted.Presence![old.Files[1].RelativePath]);
            Assert.Equal("different file with the same name", File.ReadAllText(pendingPart));
            Assert.True(File.Exists(remainingPart));
            var backup = await fixture.Store.CaptureBackupAsync(settings, () => DateTimeOffset.UtcNow, default);
            Assert.Equal(MetadataArchiveBackupStatus.Complete, backup.Status);
            var receiptPath = old.Assignment.RelativePath + "/" + old.FileName;
            File.Delete(Path.Combine(fixture.Archive, receiptPath));
            var plan = await fixture.Store.PreviewBackupRestoreAsync(settings, backup.Data!, default);
            Assert.Equal(GogArchiveRestoreState.Missing, Assert.Single(plan.Entries, entry => entry.Key == receiptPath).State);
            Assert.Equal(GogArchiveRestoreStatus.Finished, (await fixture.Store.RestoreBackupAsync(settings, plan, [receiptPath], default)).Status);
            var restored = await fixture.Store.RefreshReviewedCleanupAsync(settings, default);
            var history = restored.Rows.Single(item => item.Previous.GenerationId == old.GenerationId).Previous;
            Assert.Null(history.Cleanup);
            Assert.Empty(history.RemovalHistory!.RemovedParts);
            Assert.Equal(1, Assert.Single(history.RemovalHistory.UncertainParts));
            Assert.Equal(GogArchiveCleanupReason.ReplacementInUse, restored.Rows.Single(item =>
                item.Previous.GenerationId == replacement.GenerationId).Reason);
            Assert.Empty(restored.ManualRows);
        }
        Assert.True(File.Exists(fixture.PartPath(replacement)));

        async Task Interrupt()
        {
            var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, WorkingDirectory = root
            };
            foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location,
                "--gog-archive-cleanup-probe", root, boundary, "reviewed" })
                info.ArgumentList.Add(argument);
            using var child = Process.Start(info)!;
            try { Assert.Equal("checkpoint", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10))); }
            finally
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.NotEqual(0, child.ExitCode);
        }
    }

    internal static async Task<int> RunCleanupProbeAsync(string[] args)
    {
        var root = Path.GetFullPath(args[1]);
        var settings = Path.Combine(root, "cleanup-test-selection.json");
        if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !Path.GetFileName(root).StartsWith("retromind-tests-", StringComparison.Ordinal) || !File.Exists(settings))
            return 2;
        var selection = JsonSerializer.Deserialize<DownloadSettings>(File.ReadAllText(settings));
        if (selection?.GogArchiveDirectory != "Archive")
            return 2;
        Environment.SetEnvironmentVariable("APPIMAGE", Path.Combine(root, "Retromind.AppImage"));
        if (args is [_, _, "completed-update-removal", var oldId, var newId])
            return await RunCompletedUpdateRemovalAsync(root, selection, oldId, newId);
        if (args is [_, _, "automatic-handoff"])
            return await RunAutomaticHandoffAsync(root, selection);
        if (args is [_, _, "neutral-handoff-exit", var boundaryExit])
            return await RunNeutralHandoffExitAsync(root, selection, boundaryExit);
        if (args is [_, _, "automatic-exit", var point])
            return await RunAutomaticExitAsync(root, selection, point);
        if (args is [_, _, "completed-retirement", var product, var retirementBoundary])
            return await RunCompletedRetirementProbeAsync(root, selection, product, retirementBoundary);
        if (args is [_, _, "manual-removal", var generation, var boundary])
            return await RunRemovalProbe(root, selection, generation, boundary);
        if (args is [_, _, "archive-identity", var action, var predecessor])
            return await RunArchiveIdentityProbeAsync(root, selection, action, predecessor);
        if (args is [_, _, "single-pass-fd-limit"])
            return await RunSinglePassFdLimitProbeAsync(selection);
        if (args is [_, _, "intent-durability", _, _, _])
            return await RunCleanupIntentDurabilityProbeAsync(args, root, selection);
        var reviewed = args.Length > 3 && args[3] == "reviewed";
        var reviewedPair = args.Length > 3 && args[3] == "reviewed-pair";
        var store = new GogArchiveManifestStore((phase, path) =>
        {
            if (phase.ToString() != args[2] ||
                reviewed && phase == GogArchiveManifestCheckpoint.BeforeRename && path != GogArchiveManifest.FileName)
                return;
            Console.WriteLine("checkpoint");
            Console.ReadLine();
        });
        if (reviewedPair)
        {
            var preview = await store.PreviewReviewedCleanupAsync(selection, default);
            var row = Assert.Single(preview.Rows, row => row.CanCheck);
            var prepared = await store.PrepareCleanupAsync(selection, preview, row, default);
            using var proof = Assert.IsType<GogArchiveManualCleanupProof>(prepared.ManualProof);
            return (await store.RemoveCheckedGenerationAsync(selection, preview, proof,
                () => true, default)).Status == GogArchiveCleanupRun.Finished ? 0 : 1;
        }
        if (reviewed)
        {
            var preview = await store.PreviewReviewedCleanupAsync(selection, default);
            return (await store.RemoveReviewedInstallerAsync(selection, preview, Assert.Single(preview.ManualRows),
                () => true, default)).Status == GogArchiveCleanupRun.Finished ? 0 : 1;
        }
        using var queue = new DownloadQueueStore(Path.Combine(root, "downloads.json"));
        var jobs = queue.Load().Jobs;
        return await store.RunCleanupAsync(selection, jobs, () => true) == GogArchiveCleanupRun.Finished ? 0 : 1;
    }

    [Fact]
    public async Task FailedProgressWriteStopsIndependentSetsBeforeTheirFirstUnlink()
    {
        using var fixture = new Fixture();
        var first = await fixture.Publish("11", "1", "one");
        var next = await fixture.Publish("11", "2", "two", [first]);
        var other = await fixture.Publish("22", "1", "old");
        var otherNext = await fixture.Publish("22", "2", "new", [other]);
        var before = fixture.PayloadSnapshot();
        var store = new GogArchiveManifestStore((phase, name) =>
        {
            if (phase == GogArchiveManifestCheckpoint.BeforeRename && name == first.FileName)
                throw new IOException("Synthetic metadata write error.");
        });
        Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, await store.RunCleanupAsync(fixture.Settings,
            [Completion(fixture.Settings, next, first), Completion(fixture.Settings, otherNext, other)], () => true));
        Assert.Equal(before, fixture.PayloadSnapshot());
    }

    [Fact]
    public async Task ReplacementDamageCurrentConsentAndCooperativeUsePreventFurtherDeletion()
    {
        using var fixture = new Fixture();
        var old = await fixture.Publish("11", "1", "one");
        var next = await fixture.Publish("11", "2", "two", [old]);
        var proof = Completion(fixture.Settings, next, old);
        using (GogArchiveManifestStore.HoldArchiveInstallerUse((await fixture.Destination("11")).Volume))
            Assert.Equal(GogArchiveCleanupRun.Busy, await fixture.Store.RunCleanupAsync(fixture.Settings, [proof], () => true));

        var keepAll = fixture.Settings.ProtectExistingInstallers();
        var manager = new DownloadManagerService(fixture.Root.GetPath("queue", "downloads.json"), new RecordingErrorService(), TimeProvider.System);
        manager.Start(fixture.Settings, (_, _) => throw new InvalidOperationException("No downloads are queued."));
        try
        {
            Assert.True(manager.CanRunArchiveCleanup(fixture.Settings));
            var store = new GogArchiveManifestStore((phase, _) =>
            {
                if (phase == GogArchiveManifestCheckpoint.CleanupIntentSaved)
                    manager.UpdateSettings(keepAll);
            });
            Assert.Equal(GogArchiveCleanupRun.Protected,
                await store.RunCleanupAsync(fixture.Settings, [proof], () => manager.CanRunArchiveCleanup(fixture.Settings)));
            Assert.False(manager.CanRunArchiveCleanup(fixture.Settings));
        }
        finally { await manager.StopAsync(); manager.Release(); }
        Assert.True(File.Exists(fixture.PartPath(old)));
        Assert.Equal(GogArchiveCleanupRun.Protected, await fixture.Store.RunCleanupAsync(keepAll, [proof], () => true));

        File.WriteAllText(fixture.PartPath(next), "replacement damaged between runs");
        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings, [], () => true));
        Assert.True(File.Exists(fixture.PartPath(old)));
        var blocked = Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts,
            receipt => receipt.GenerationId == old.GenerationId);
        Assert.Equal(GogArchiveCleanupBlock.Replacement, blocked.Cleanup!.Block);
    }

    [Fact]
    public async Task RestoredPredecessorDoesNotRestoreCleanupProgressOrPermission()
    {
        using var fixture = new Fixture();
        var original = await fixture.AdoptInPlace();
        var next = await fixture.Publish("11", "2", "replacement", [original], platform: GogInstallPlatform.Linux);
        var completion = Completion(fixture.Settings, next, original);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [completion], () => true);
        var capture = await fixture.Store.CaptureBackupAsync(fixture.Settings, () => DateTimeOffset.UtcNow, default);
        Assert.Equal(MetadataArchiveBackupStatus.Complete, capture.Status);
        File.Delete(Path.Combine(fixture.Archive, original.Assignment.RelativePath, original.FileName));
        var draft = await fixture.Store.PreviewBackupRestoreAsync(fixture.Settings, capture.Data!, default);
        Assert.Equal(GogArchiveRestoreOutcome.Restored, Assert.Single((await fixture.Store.RestoreBackupAsync(fixture.Settings,
            draft, [Assert.Single(draft.Entries, entry => entry.CanSelect).Key], default)).Entries).Outcome);
        await fixture.Store.RunCleanupAsync(fixture.Settings, [completion], () => true);
        var restored = Assert.Single((await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts,
            receipt => receipt.GenerationId == original.GenerationId);
        Assert.Equal(GogArchiveReceiptOrigin.Restored, restored.Origin);
        Assert.Null(restored.Cleanup);
        Assert.True(File.Exists(fixture.PartPath(original)));
    }

    [Fact]
    public async Task PrivateMount_SameExt4ArchiveCanResumeAndCopiedMarkerCannotAuthorizeReplacementVolume()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var fixture = new Fixture(useMount: true);
        Assert.NotNull(fixture.Settings.GogCleanupFileSystem);
        var old = await fixture.Publish("11", "1", "one");
        var next = await fixture.Publish("11", "2", "two", [old]);
        var proof = Completion(fixture.Settings, next, old);
        var originalId = GogArchiveVolume.Validate(fixture.Settings).MountId;
        using var held = new LinuxFileSystemHelper.DirectoryHandle(fixture.Archive,
            LinuxFileSystemHelper.ReadEntryIdentity(fixture.Archive)!.Value);
        fixture.Unmount(lazy: true);

        var copy = fixture.Root.CreateDirectory("Different backing");
        File.Copy(fixture.Root.GetPath("Disk", GogArchiveVolume.MarkerName), Path.Combine(copy, GogArchiveVolume.MarkerName));
        File.WriteAllText(Path.Combine(copy, "user.txt"), "preserve");
        GogArchiveManifestTests.MountCommand("mount", "--bind", copy, fixture.Archive);
        try
        {
            Assert.False(GogArchiveVolume.Validate(fixture.Settings).HasCleanupConsent(fixture.Settings));
            Assert.Null(GogArchiveVolume.ConfirmWithRetention(fixture.Settings).ConfirmedGogCleanupConsent);
            Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable,
                await fixture.Store.RunCleanupAsync(fixture.Settings, [proof], () => true));
            Assert.Equal("preserve", File.ReadAllText(Path.Combine(copy, "user.txt")));
            Assert.Equal(2, Directory.GetFileSystemEntries(copy).Length);
        }
        finally { GogArchiveManifestTests.MountCommand("umount", fixture.Archive); }

        fixture.Remount();
        Assert.NotEqual(originalId, GogArchiveVolume.Validate(fixture.Settings).MountId);
        Assert.Equal(fixture.Settings, GogArchiveVolume.ConfirmWithRetention(fixture.Settings));
        Assert.Equal(GogArchiveCleanupRun.Finished, await fixture.Store.RunCleanupAsync(fixture.Settings, [proof], () => true));
        Assert.False(File.Exists(fixture.PartPath(old)));
    }

    private static DownloadJob Completion(DownloadSettings selection, GogArchivePackageReceipt replacement,
        params GogArchivePackageReceipt[] previous)
    {
        var assignment = replacement.Assignment;
        var product = new GogArchiveProduct(assignment.ProductId, assignment.ProductTitle!, assignment.BaseProductId);
        var plan = new GogArchiveDownload(GogArchiveTarget.Capture(selection), new string('A', 64), product, null,
            assignment.RelativePath, replacement.Platform, replacement.Language!, replacement.GroupId!, replacement.PackageRevision,
            previous.Select(receipt => receipt.GenerationId).ToImmutableArray(), GogArchiveDownloadReason.UpdateVariant,
            selection.GogCleanupConsent);
        return new(Guid.NewGuid(), "archive-" + assignment.ProductId, DownloadStore.Gog, DownloadKind.OfflineInstaller,
            replacement.PackageRevision, false, false, false, DownloadState.Completed,
            Platform: GogInstallerArchive.GetPlatformName(replacement.Platform), StoreGameId: assignment.ProductId,
            ArchiveTarget: plan.Target, ArchiveDownload: plan, PublishedArchiveGeneration: replacement.GenerationId);
    }
}
