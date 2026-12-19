using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task UpdateHandoff_RefreshesTheBaseGameAndTwoDlcCompletionsTogether()
    {
        using var fixture = new Fixture(recordChecks: true);
        var old = new List<GogArchivePackageReceipt>();
        foreach (var id in new[] { "11", "21", "22" })
            old.Add(await fixture.Publish(id, "1", "previous " + id, platform: GogInstallPlatform.Linux,
                parent: id == "11" ? null : "11", installerFileName: id + "-old.sh"));
        var full = fixture.Store.CheckLocalInventory(fixture.Settings, default, captureObservation: true);
        fixture.Checks.RecordLocal(full);
        var completions = new List<GogArchiveLibraryCompletion>();
        var installed = new List<GogArchivePackageReceipt>();
        foreach (var previous in old)
        {
            var id = previous.Assignment.ProductId;
            var authorization = GogArchiveInstallAuthorization.Capture(fixture.Settings, Guid.NewGuid())!;
            var next = await fixture.Publish(id, "2", "replacement " + id, platform: previous.Platform, parent: previous.Assignment.BaseProductId,
                installedRevision: previous.PackageRevision, installAuthorization: authorization, installerFileName: id + "-new.sh");
            installed.Add(next);
            Assert.False(next.InstallCleanup!.Completed);
            var proof = GogArchiveInstallCompletion.From(next, authorization)!;
            var library = new StoreInstallationReceipt(Guid.NewGuid().ToString("N"), next.PackageRevision,
                StoreInstallationReceipt.Hash(fixture.Root.GetPath("Game")));
            completions.Add(new(proof, "game", library, IsDlc: id != "11", Published: true));
        }

        var queuePath = fixture.Root.GetPath("queue", "downloads.json");
        using (var queue = new DownloadQueueStore(queuePath))
        {
            _ = queue.Load();
            queue.Save([], pendingArchiveInstalls: completions);
        }
        var handoff = new TaskCompletionSource<GogArchiveCompletionRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System);
        var listings = new List<string>();
        var store = new GogArchiveManifestStore((checkpoint, path) =>
        {
            if (checkpoint == GogArchiveManifestCheckpoint.LocalCheckDirectoryListed)
                listings.Add(path);
        }, fixture.Checks);
        using var reads = new GogArchiveManifestTests.OpenMonitor(installed.Select(fixture.PartPath));
        try
        {
            manager.Start(fixture.Settings, (_, _) => throw new InvalidOperationException("The saved installations need no download."),
                archiveHandoff: async (settings, jobs, proofs, current, prepare) =>
                {
                    var run = await store.RunCompletionCleanupAsync(settings, jobs, proofs, current, stagingReceiptReplacing: prepare);
                    handoff.TrySetResult(run);
                    return run;
                });
            var run = await handoff.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(GogArchiveCleanupRun.Finished, run.Status);
            Assert.Equal(completions, run.Installations);
        }
        finally { await manager.StopAsync(); manager.Release(); }
        Assert.All(old, receipt => Assert.False(File.Exists(fixture.PartPath(receipt))));
        Assert.All(reads.CountOpens(), file => Assert.Equal(1, file.Value));
        Assert.Equal(new[] { ".", old[0].Assignment.RelativePath }.Order(), listings.Order());
        var reopened = new GogArchiveManifestStore(checks: new GogArchiveCheckStore(fixture.Root.RootPath));
        var history = await fixture.Checks.ReadAsync(GogArchiveTarget.Capture(fixture.Settings), default);
        var preview = await reopened.PreviewReviewedCleanupAsync(fixture.Settings, default);
        var display = await reopened.ReadLocalCheckDisplayAsync(fixture.Settings, preview.Overview,
            preview.InstallerPresence, history.Local, default);
        Assert.Equal(new[] { "11", "21", "22" }, display!.Checked.Order());
        Assert.Empty(display.Stale);
        Assert.Equal(full.CheckedAt, history.Local!.CompletedAt);
        Assert.All(preview.Overview.Receipts.Where(receipt => receipt.InstallCleanup != null),
            receipt => Assert.True(receipt.InstallCleanup!.Completed));
        using var saved = new DownloadQueueStore(queuePath);
        Assert.Empty(saved.Load().PendingArchiveInstalls!);
        output.WriteLine($"Three completed installations, {listings.Count} local directory listings and one normal verification open per replacement.");
    }

    [Theory]
    [InlineData("early", false, false)]
    [InlineData("early", true, false)]
    [InlineData("archive-busy", false, false)]
    [InlineData("archive-busy-restart", false, false)]
    [InlineData("deferred", false, false)]
    [InlineData("deferred", true, false)]
    [InlineData("transfer-only", false, false)]
    [InlineData("journal-sync-failed", false, false)]
    [InlineData("rename-before-sync", false, false)]
    [InlineData("external-beleg", false, false)]
    [InlineData("external-bytes", false, false)]
    [InlineData("external-installer", false, false)]
    [InlineData("queue-sync-failed", false, false)]
    [InlineData("no-stage", false, true)]
    public async Task UpdateHandoff_CoordinatesTheQueueAndScopedArchiveCheck(string scenario, bool windows, bool unrelated)
    {
        using var fixture = new Fixture(recordChecks: true);
        using var api = new Api(["11"], ["11"]);
        api.Installer.ArchiveChecks = fixture.Checks;
        var platform = windows ? GogInstallPlatform.Windows : GogInstallPlatform.Linux;
        var platformName = GogInstallerArchive.GetPlatformName(platform);
        var old = windows
            ? await fixture.Publish("11", "1.2.1", "previous Windows version")
            : await fixture.AdoptInPlace(version: "1.2.1");
        var untouched = unrelated ? await fixture.Publish("22", "1", "unrelated") : null;
        var full = fixture.Store.CheckLocalInventory(fixture.Settings, default, captureObservation: true);
        fixture.Checks.RecordLocal(full);
        var parts = windows
            ? new[] { (Name: "game_1_2_3.exe", Data: "Windows setup"), (Name: "game_1_2_3-1.bin", Data: "Windows data") }
            : [(Name: "game_1_2_3.sh", Data: "Linux replacement")];
        api.AddProduct("11", "Game 11", [], api.Group(platformName, "en", "fixture-group", "1.2.3",
            parts.Select(part => api.Part(part.Name, part.Data)).ToArray()));
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            api.Responses[$"/files/{index + 1}/{part.Name}"] = () => new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes(part.Data))
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") }
                }
            };
        }
        await api.SignInAsync();
        var package = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveInstallerPackageAsync("11", platform));
        var revision = GogInstallerArchive.GetRevision(package);
        var target = GogArchiveTarget.Capture(fixture.Settings);
        var job = new DownloadJob(Guid.NewGuid(), "fixture", DownloadStore.Gog, DownloadKind.Update, revision, false, false, true,
            DownloadState.Completed, PayloadReady: true, Platform: platformName, StoreGameId: "11", PayloadRevision: revision,
            ArchiveTarget: target, ArchiveInstallConsent: fixture.Settings.GogCleanupConsent, ArchiveInstallApplied: true);
        var archive = await fixture.Destination("11");
        var stage = GogInstallerArchive.GetStagingDirectory(package);
        var archivePath = Path.Combine(fixture.Archive, archive.RelativePath);
        var download = await api.Installer.DownloadInstallerPackageAsync(package, stage, null, null, null, default,
            archiveDirectory: archivePath, archiveVolume: archive.Volume, registeredArchive: archive,
            protectArchiveStaging: true, queueJobId: job.Id);
        await Publish();
        GogArchivePackageReceipt? selected = null;
        GogStagingArchiveProof? captured = null;
        // The installation preflight confirms an existing package and takes a fresh local observation.
        await Publish(receipt => selected = receipt, proof => captured = proof);
        var replacement = Assert.IsType<GogArchivePackageReceipt>(selected);
        Assert.Equal(GogArchivePredecessor.From(old), Assert.Single(replacement.Replaces));
        Assert.False(replacement.InstallCleanup!.Completed);
        job = job with { InstalledArchiveGeneration = replacement.GenerationId };
        var proof = Assert.IsType<GogStagingArchiveProof>(captured);
        proof.Verify();
        var release = Assert.IsType<GogQueuedStagingRelease>(GogQueuedStagingRelease.Capture(package, job.Id, 0,
            download.StagingEvidenceId, revision, proof, fixture.Settings));
        var receiptPath = Path.Combine(archivePath, replacement.FileName);
        var payloadPaths = parts.Select(part => Path.Combine(archivePath, part.Name)).ToArray();
        var recordedPaths = payloadPaths.ToDictionary(path => path, LinuxFileSystemHelper.ReadEntryIdentity);
        var before = await fixture.Checks.ReadAsync(target, default);
        Assert.Contains("11", (await Display(fixture.Store)).Checked);
        var requests = api.RequestPaths.Count;
        var consumer = job with { Id = Guid.NewGuid(), ItemId = "consumer", State = DownloadState.Paused, InstallRequested = false,
            ArchiveInstallApplied = false, InstalledArchiveGeneration = null };
        var held = scenario is not ("early" or "no-stage" or "archive-busy" or "archive-busy-restart");
        if (scenario == "external-installer")
            File.WriteAllText(Path.Combine(archivePath, "outside.sh"), "unknown");
        if (scenario == "no-stage")
            Assert.Equal(GogStagingCleanupStatus.Removed, release.Remove(fixture.Settings).Status);
        var queuePath = fixture.Root.GetPath("queue", "queue.json");
        using (var queue = new DownloadQueueStore(queuePath))
        {
            _ = queue.Load();
            queue.Save(held ? [job, consumer] : [job], pendingArchiveJobs: [job],
                pendingGogStaging: scenario == "no-stage" ? [] : [release]);
        }

        using var opens = new GogArchiveManifestTests.OpenMonitor(payloadPaths);
        if (scenario == "archive-busy-restart")
        {
            using var competingLease = File.Open(Path.Combine(fixture.Archive, GogArchiveManifest.LeaseName), FileMode.Open, FileAccess.ReadWrite);
            Assert.True(LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(competingLease));
            var clock = new ManualSearchTimeProvider();
            var exhausted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempts = 0;
            var blocked = new DownloadManagerService(queuePath, new RecordingErrorService(), clock);
            try
            {
                blocked.Start(fixture.Settings, (_, _) => throw new InvalidOperationException("The finished job must not download again."),
                    gogStagingTransfer: async action =>
                    {
                        await api.Installer.WithInstallerTransferAsync(action);
                        attempts++;
                        clock.Advance(16_000);
                        if (attempts == 4)
                            exhausted.TrySetResult();
                    });
                await exhausted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(Directory.Exists(stage));
                Assert.Equal(release.EvidenceId, Assert.Single(ReadQueue().PendingGogStaging!).EvidenceId);
            }
            finally { await blocked.StopAsync(); blocked.Release(); }
            Assert.Equal(4, attempts);
        }
        var failed = false;
        int receiptWrites = 0;
        var writer = new GogArchiveManifestStore((checkpoint, file) =>
        {
            if (checkpoint == GogArchiveManifestCheckpoint.LocalCheckDirectoryListed)
                Assert.Contains(file, new[] { ".", archive.RelativePath });
            if (checkpoint == GogArchiveManifestCheckpoint.BeforeRename && file == replacement.FileName)
                Interlocked.Increment(ref receiptWrites);
            if (checkpoint == GogArchiveManifestCheckpoint.BeforeDirectorySync && !failed &&
                (scenario == "rename-before-sync" && file == replacement.FileName ||
                 scenario == "journal-sync-failed" && file == old.FileName))
            {
                failed = true;
                throw new IOException("synthetic archive directory sync failure");
            }
        }, fixture.Checks);

        var firstRun = await RunManager(writer, consume: false, injectQueueFailure: scenario == "queue-sync-failed",
            expectStageBeforeWrite: !held && scenario != "archive-busy");
        if (scenario is "rename-before-sync" or "journal-sync-failed" or "queue-sync-failed")
            Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, firstRun);
        else
            Assert.Equal(GogArchiveCleanupRun.Finished, firstRun);
        Assert.Equal(1, receiptWrites);
        var stageInstaller = Path.Combine(stage, parts[0].Name);

        if (held)
        {
            Assert.True(File.Exists(stageInstaller));
            var pending = Assert.Single(ReadQueue().PendingGogStaging!);
            Assert.Equal(job.Id, pending.JobId);
            if (scenario != "queue-sync-failed")
                Assert.NotNull(pending.Archive!.Replacement);
            output.WriteLine($"Queue receipt transition adds {JsonSerializer.SerializeToUtf8Bytes(pending).Length -
                JsonSerializer.SerializeToUtf8Bytes(pending with { Archive = pending.Archive! with { Replacement = null } }).Length} bytes.");
            if (scenario == "external-beleg")
            {
                var copy = receiptPath + ".external";
                File.Copy(receiptPath, copy);
                File.Move(copy, receiptPath, true);
            }
            if (scenario == "external-bytes")
            {
                var timestamps = fixture.Root.GetPath("receipt-timestamps");
                GogArchiveManifestTests.MountCommand("cp", "--preserve=timestamps", "--", receiptPath, timestamps);
                using (var stream = File.Open(receiptPath, FileMode.Open, FileAccess.ReadWrite))
                {
                    stream.Position = stream.Length - 1;
                    stream.WriteByte((byte)' ');
                }
                GogArchiveManifestTests.MountCommand("touch", "-m", "-r", timestamps, "--", receiptPath);
                using var folder = new LinuxFileSystemHelper.DirectoryHandle(archivePath, LinuxFileSystemHelper.ReadEntryIdentity(archivePath)!.Value);
                Assert.True(pending.Archive!.Replacement!.Matches(folder.ObserveFile(replacement.FileName)!.Value));
            }
            await RunManager(fixture.Store, consume: true);
            var preserve = scenario is "external-beleg" or "external-bytes";
            Assert.Equal(preserve, File.Exists(stageInstaller));
            var owner = Assert.Single(ReadQueue().Jobs, entry => entry.Id == job.Id);
            Assert.Equal(preserve, owner.GogStagingCleanupProtected);
            if (preserve)
                Assert.Equal(GogStagingProtection.ArchiveReceiptChanged, owner.GogStagingProtection);
            if (preserve)
                Assert.Equal(release.EvidenceId, Assert.Single(ReadQueue().PendingGogStaging!).EvidenceId);
            else
                Assert.Null(ReadQueue().PendingGogStaging);
        }
        else
            Assert.False(Directory.Exists(stage));
        Assert.Equal(requests, api.RequestPaths.Count);
        Assert.All(recordedPaths, pair => Assert.Equal(pair.Value, LinuxFileSystemHelper.ReadEntryIdentity(pair.Key)));
        Assert.Equal(!windows, File.Exists(fixture.PartPath(old)));
        var partOpens = opens.CountOpens().Values.Sum();
        Assert.Equal(windows ? parts.Length : 0, partOpens);
        output.WriteLine($"{scenario} / {platformName}: {partOpens} archived installer opens after preflight. Extra provider requests: {api.RequestPaths.Count - requests}.");

        var after = await fixture.Checks.ReadAsync(target, default);
        Assert.Equal(full.CheckedAt, after.Local!.CompletedAt);
        var beforeContent = Assert.Single(before.Shards.SelectMany(shard => shard.Content), row => row.Generation == replacement.GenerationId);
        var afterContent = Assert.Single(after.Shards.SelectMany(shard => shard.Content), row => row.Generation == replacement.GenerationId);
        Assert.Equal(beforeContent.ReceiptKey, afterContent.ReceiptKey);
        Assert.NotNull(afterContent.SucceededAt);
        var display = await Display(new GogArchiveManifestStore(checks: new GogArchiveCheckStore(fixture.Root.RootPath)));
        if (scenario == "external-installer")
            Assert.Contains(display.Findings, finding => finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate &&
                finding.Path == archive.RelativePath + "/outside.sh");
        else if (scenario is not ("external-beleg" or "external-bytes"))
            Assert.Contains("11", display.Checked);
        if (untouched != null)
            Assert.Equal(JsonSerializer.Serialize(before.Local!.Observation!.Directories[untouched.Assignment.RelativePath]),
                JsonSerializer.Serialize(after.Local.Observation!.Directories[untouched.Assignment.RelativePath]));

        var final = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        if (scenario != "external-bytes")
        {
            Assert.True(Assert.Single(final.Receipts, item => item.GenerationId == replacement.GenerationId).InstallCleanup!.Completed);
            var previous = Assert.Single(final.Receipts, item => item.GenerationId == old.GenerationId);
            if (!windows && scenario != "transfer-only")
            {
                Assert.False(previous.Cleanup!.OriginalApproved);
                Assert.Empty(previous.Cleanup.Steps);
            }
        }

        Task<string> Publish(Action<GogArchivePackageReceipt>? receipt = null, Action<GogStagingArchiveProof>? confirmed = null) =>
            api.Installer.ArchivePackageAsync(package, archivePath, download, default, archiveVolume: archive.Volume,
                registeredArchive: archive, installedRevision: old.PackageRevision, installAuthorization: job.ArchiveInstallAuthorization,
                publishedReceipt: receipt, confirmedStaging: confirmed, queueJobId: job.Id);

        async Task<GogArchiveLocalDisplay> Display(GogArchiveManifestStore store)
        {
            var data = await fixture.Checks.ReadAsync(target, default);
            var overview = await store.PreviewReviewedCleanupAsync(fixture.Settings, default);
            return Assert.IsType<GogArchiveLocalDisplay>(await store.ReadLocalCheckDisplayAsync(fixture.Settings, overview.Overview,
                overview.InstallerPresence, data.Local, default));
        }

        DownloadQueueStore.QueueState ReadQueue() =>
            JsonSerializer.Deserialize<DownloadQueueStore.QueueState>(File.ReadAllText(queuePath))!;

        async Task<GogArchiveCleanupRun> RunManager(GogArchiveManifestStore store, bool consume, bool injectQueueFailure = false,
            bool expectStageBeforeWrite = false)
        {
            var handoff = new TaskCompletionSource<GogArchiveCleanupRun>(TaskCreationOptions.RunContinuationsAsynchronously);
            var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var busyLease = scenario == "archive-busy"
                ? File.Open(Path.Combine(fixture.Archive, GogArchiveManifest.LeaseName), FileMode.Open, FileAccess.ReadWrite) : null;
            if (busyLease != null)
                Assert.True(LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(busyLease));
            var stagingAttempts = 0;
            var failSave = false;
            var manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System, checkpoint =>
            {
                if (failSave && checkpoint == DownloadQueueCheckpoint.BeforeDirectorySync)
                {
                    failSave = false;
                    throw new IOException("synthetic queue directory sync failure");
                }
            });
            try
            {
                manager.Start(fixture.Settings, (_, _) => throw new InvalidOperationException("The finished job must not download again."),
                    archiveHandoff: async (settings, jobs, installs, current, prepare) =>
                    {
                        if (jobs.Any(entry => entry.Id == job.Id) && expectStageBeforeWrite)
                            Assert.False(Directory.Exists(stage));
                        failSave = injectQueueFailure && jobs.Any(entry => entry.Id == job.Id);
                        var run = await store.RunCompletionCleanupAsync(settings, jobs, installs, current,
                            transferOnly: scenario == "transfer-only", stagingReceiptReplacing: prepare);
                        handoff.TrySetResult(run.Status);
                        return run;
                    }, gogStagingTransfer: async action =>
                    {
                        await api.Installer.WithInstallerTransferAsync(action);
                        if (busyLease != null && ++stagingAttempts == 1)
                        {
                            Assert.True(Directory.Exists(stage));
                            Assert.Single(ReadQueue().PendingGogStaging!);
                            busyLease.Dispose();
                        }
                        else
                            staged.TrySetResult();
                    });
                if (consume)
                {
                    Assert.True(manager.Change(consumer.Id, DownloadAction.Cancel));
                    Assert.Equal(DownloadState.Cancelled, Assert.Single(manager.Snapshot(), row => row.Job.Id == consumer.Id).Job.State);
                    await staged.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                var result = await handoff.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (busyLease != null)
                {
                    await staged.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(2, stagingAttempts);
                }
                return result;
            }
            finally { await manager.StopAsync(); manager.Release(); }
        }
    }
}
