using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData("ordinary")]
    [InlineData("linux")]
    [InlineData("historical-v2")]
    [InlineData("historical-v3")]
    [InlineData("windows")]
    [InlineData("external-change")]
    [InlineData("ambiguous-bin")]
    [InlineData("community-patch")]
    [InlineData("revoked-original")]
    [InlineData("excluded-original")]
    [InlineData("older-archive")]
    [InlineData("legacy-local-evidence")]
    [InlineData("first-installation")]
    public async Task ImportedCleanupRequiresACompletedNewerProviderReplacementAndPreservesProtectedSets(string scenario)
    {
        using var root = new Fixture();
        var enable = scenario is not ("ordinary" or "older-archive");
        var settings = enable ? root.Settings with { GogImportedCleanupConsent = Guid.NewGuid() } : root.Settings;
        using var fixture = new Fixture(root: root.Root, confirmed: settings, enableCleanup: false, recordChecks: true);
        var windows = scenario is "windows" or "external-change" or "ambiguous-bin";
        var platform = windows ? GogInstallPlatform.Windows : GogInstallPlatform.Linux;
        var old = await AdoptForImportedCleanup(fixture, "11", null, platform);
        var main = fixture.PartPath(old);
        var oldPaths = old.Files.Select(part => Path.Combine(fixture.Archive, old.SourceDirectory, part.RelativePath)).ToArray();
        if (scenario.StartsWith("historical", StringComparison.Ordinal))
            WriteHistoricalFixture(fixture, old, scenario == "historical-v2" ? 2 : 3);
        if (scenario == "legacy-local-evidence")
        {
            // A historical package records local SHA-256 but has no provider checksum.
            var path = ReceiptPath(fixture, old);
            File.Delete(path);
            using var dir = new LinuxFileSystemHelper.DirectoryHandle(Path.GetDirectoryName(main)!,
                LinuxFileSystemHelper.ReadEntryIdentity(Path.GetDirectoryName(main)!)!.Value);
            var part = old.Files[0];
            var payload = new GogInstallerPayload(1, new string('A', 64), [new(part.RelativePath, part.Size, part.Sha256)]);
            payload.Write(Path.GetDirectoryName(main)!);
            var historical = new GogArchivePackageResult(new("11", "Game 11", null),
                new(GogInstallPlatform.Linux, "en", "fixture-group", "1.2.1",
                    [new(null, part.RelativePath, part.Size, null)]), GogArchiveEvidence.Historical,
                [new(part.RelativePath, GogArchivePartStatus.Verified, part.Sha256, dir.ObserveFile(part.RelativePath))],
                LegacyRevision: payload.PackageRevision, LegacyPayloadRevision: payload.Revision, CheckedAt: DateTimeOffset.UtcNow);
            Assert.Equal(GogArchiveAdoptionStatus.Saved, fixture.Store.PublishPackage(settings, await fixture.Store.LoadAsync(settings),
                old.Assignment, old.SourceDirectory, dir.Identity, historical, () => true, default).Status);
        }
        var operation = Guid.NewGuid();
        var auth = GogArchiveInstallAuthorization.Capture(settings, operation)!;
        using var sourceOpens = scenario.StartsWith("historical", StringComparison.Ordinal)
            ? new GogArchiveManifestTests.OpenMonitor(oldPaths) : null;
        var next = await fixture.Publish("11", "1.2.3", "replacement", platform: platform,
            installedRevision: scenario == "first-installation" ? null : old.PackageRevision, installAuthorization: auth,
            installerFileName: windows ? "game_new.exe" : "game_new.sh");
        if (sourceOpens != null)
            Assert.False(sourceOpens.HasActivity());
        if (scenario is "revoked-original" or "excluded-original")
        {
            var set = Assert.Single(await fixture.Store.ReadOriginalsAsync(settings));
            await fixture.Store.SaveOriginalsAsync(settings,
                [new(set, scenario == "revoked-original" ? GogOriginalDecisionKind.Revoked : GogOriginalDecisionKind.Excluded)]);
        }
        if (scenario == "external-change")
            File.AppendAllText(oldPaths[1], "changed");
        var extra = scenario switch
        {
            "community-patch" => fixture.Root.CreateFile("Archive/" + old.SourceDirectory + "/community-patch.sh", "keep"),
            "ambiguous-bin" => fixture.Root.CreateFile("Archive/" + old.SourceDirectory + "/setup_11-2.bin", "keep"),
            _ => null
        };
        if (scenario == "older-archive")
            settings = settings with { GogImportedCleanupConsent = Guid.NewGuid() };

        var completed = FinishedImportedJob(settings, next, operation);
        if (scenario != "legacy-local-evidence")
            Assert.True(await fixture.Store.CompleteInstallCleanupAsync(settings, auth, "11", next.PackageRevision));
        Assert.All(oldPaths, path => Assert.True(File.Exists(path)));
        if (scenario is "external-change" or "revoked-original" or "excluded-original" or "ordinary")
        {
            using var watch = new GogArchiveManifestTests.OpenMonitor(oldPaths);
            var manual = Plan(fixture, await ReadRemovalOverview(fixture), old);
            Assert.True(manual.CanPlan);
            Assert.False(watch.HasActivity());
        }
        var run = await fixture.Store.RunCompletionCleanupAsync(settings, [completed], [], () => true);
        Assert.Equal(GogArchiveCleanupRun.Finished, run.Status);
        Assert.True(File.Exists(fixture.PartPath(next)));
        var remove = scenario is "linux" or "historical-v2" or "historical-v3" or "windows" or "community-patch";
        Assert.All(oldPaths, path => Assert.Equal(!remove, File.Exists(path)));
        if (sourceOpens != null)
            Assert.Equal(1, Assert.Single(sourceOpens.CountOpens()).Value);
        if (extra != null)
            Assert.True(File.Exists(extra));
        if (remove)
        {
            var recorded = Assert.Single((await fixture.Store.LoadOverviewAsync(settings)).Receipts, item => item.GenerationId == old.GenerationId);
            Assert.Equal(settings.GogImportedCleanupConsent, recorded.Cleanup!.ImportedConsent);
            Assert.False(recorded.Cleanup.OriginalApproved);
            Assert.All(recorded.Cleanup.Steps, step => Assert.Equal(GogArchiveCleanupStepState.Removed, step.State));
            Assert.True(Directory.Exists(Path.GetDirectoryName(main)));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ImportedCleanupCapturesPermissionAtEnqueueAndDoesNotRegrantOnFirstStart(bool enabledAtEnqueue, bool reactivate)
    {
        using var root = new Fixture();
        var enabled = root.Settings with { GogImportedCleanupConsent = Guid.NewGuid() };
        using var fixture = new Fixture(root: root.Root, confirmed: enabled, enableCleanup: false);
        var old = await AdoptForImportedCleanup(fixture, "11", null, GogInstallPlatform.Linux);
        var queuePath = fixture.Root.GetPath("queue", "downloads.json");
        using (var queue = new DownloadQueueStore(queuePath))
        {
            _ = queue.Load();
            queue.Save([], isPaused: true);
        }
        var completed = new TaskCompletionSource<GogArchiveCompletionRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(queuePath, errors, TimeProvider.System);
        var atStart = reactivate ? enabled with { GogImportedCleanupConsent = Guid.NewGuid() } : enabled;
        using var publisher = new Fixture(root: root.Root, confirmed: atStart, enableCleanup: false);
        try
        {
            manager.Start(enabledAtEnqueue ? enabled : root.Settings, async (execution, _) =>
            {
                var job = execution.Job;
                Assert.Equal(enabledAtEnqueue ? enabled.GogImportedCleanupConsent : null, job.ArchiveImportedCleanupConsent);
                Assert.True(execution.BeginInstallation());
                var next = await publisher.Publish("11", "1.2.3", "replacement", platform: GogInstallPlatform.Linux,
                    installedRevision: old.PackageRevision, installAuthorization: job.ArchiveInstallAuthorization,
                    installerFileName: "game_new.sh");
                var installed = new InstalledGameVersion(job.ItemId, job.Store, "11", next.PackageRevision, "linux",
                    Receipt: InstalledProof(next.PackageRevision), ArchiveGeneration: next.GenerationId);
                manager.SetPublishedInstallations([installed]);
                manager.RequestArchiveCleanup();
                return new DownloadOutcome(DownloadState.Completed, ResolvedRevision: next.PackageRevision, Installation: installed);
            }, archiveHandoff: async (settings, jobs, proofs, current, prepare) =>
            {
                var run = await fixture.Store.RunCompletionCleanupAsync(settings, jobs, proofs, current, stagingReceiptReplacing: prepare);
                if (manager.Snapshot().Any(row => row.Job.State == DownloadState.Completed))
                    completed.TrySetResult(run);
                return run;
            });
            Assert.True(await manager.EnqueueAsync("game", DownloadStore.Gog, DownloadKind.Update, platform: "linux", storeGameId: "11"));
            manager.UpdateSettings(atStart);
            manager.ToggleQueuePause();
            Assert.Equal(GogArchiveCleanupRun.Finished, (await completed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        }
        finally { await manager.StopAsync(); manager.Release(); }

        Assert.Empty(errors.WarningsAndErrors);
        Assert.Equal(!enabledAtEnqueue || reactivate, File.Exists(fixture.PartPath(old)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedCleanupCompletesOnlyTheIndividuallySuccessfulGameAndDlcInstallations(bool failedDlc)
    {
        using var root = new Fixture();
        var settings = root.Settings with { GogImportedCleanupConsent = Guid.NewGuid() };
        using var fixture = new Fixture(root: root.Root, confirmed: settings, enableCleanup: false);
        var old = new List<GogArchivePackageReceipt>();
        var confirmations = new List<GogArchiveLibraryCompletion>();
        foreach (var id in new[] { "11", "21", "22" })
        {
            var parent = id == "11" ? null : "11";
            var previous = await AdoptForImportedCleanup(fixture, id, parent, GogInstallPlatform.Linux);
            old.Add(previous);
            var auth = GogArchiveInstallAuthorization.Capture(settings, Guid.NewGuid())!;
            var next = await fixture.Publish(id, "1.2.3", "replacement " + id, platform: GogInstallPlatform.Linux, parent: parent,
                installedRevision: previous.PackageRevision, installAuthorization: auth, installerFileName: id + "-new.sh");
            if (id != "22" || !failedDlc)
                confirmations.Add(new(GogArchiveInstallCompletion.From(next, auth)!, "game", InstalledProof(next.PackageRevision),
                    IsDlc: parent != null, Published: true));
        }
        var run = await fixture.Store.RunCompletionCleanupAsync(settings, [], confirmations, () => true);
        Assert.Equal(GogArchiveCleanupRun.Finished, run.Status);
        Assert.Equal(confirmations, run.Installations);
        Assert.All(old, receipt => Assert.Equal(failedDlc && receipt.Assignment.ProductId == "22", File.Exists(fixture.PartPath(receipt))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportedCleanupDistinguishesTheUpdateSearchAndManualInstallerPicker(bool picker)
    {
        using var root = new Fixture();
        var settings = root.Settings with { GogImportedCleanupConsent = Guid.NewGuid() };
        using var fixture = new Fixture(root: root.Root, confirmed: settings, enableCleanup: false);
        var old = await AdoptForImportedCleanup(fixture, "11", null, GogInstallPlatform.Linux);
        const string filename = "game_new.sh";
        const string contents = "replacement";
        var package = new GogInstallerPackage("11", GogInstallPlatform.Linux, "Game 11", "1.2.3",
            [new GogInstallerDownloadFile("", filename, contents.Length)
                { Checksum = new(contents.Length, Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(contents)))) }])
            { Language = "en", GroupId = "fixture-group" };
        var plan = new GogArchiveDownload(GogArchiveTarget.Capture(settings), new string('A', 64),
            new("11", "Game 11", null), null, old.Assignment.RelativePath, package.Platform, "en", "fixture-group",
            GogInstallerArchive.GetRevision(package), [old.GenerationId],
            picker ? GogArchiveDownloadReason.ManualVariantUpdate : GogArchiveDownloadReason.UpdateVariant,
            CleanupConsent: picker ? null : settings.GogCleanupConsent);
        var completion = new TaskCompletionSource<GogArchiveCompletionRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queueDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new DownloadManagerService(fixture.Root.GetPath("queue", "downloads.json"), new RecordingErrorService(), TimeProvider.System);
        try
        {
            manager.Start(settings, async (execution, _) =>
            {
                var accepted = execution.Job.ArchiveDownload!;
                Assert.Equal(picker ? null : settings.GogImportedCleanupConsent, accepted.ImportedCleanupConsent);
                var receipt = await fixture.Publish("11", "1.2.3", contents, platform: package.Platform,
                    installerFileName: filename, orderOverride: accepted);
                Assert.Equal(GogArchivePredecessor.From(old), Assert.Single(receipt.Replaces));
                Assert.Equal(picker ? null : settings.GogImportedCleanupConsent, receipt.ImportedCleanupConsent);
                return new DownloadOutcome(DownloadState.Completed, ResolvedRevision: receipt.PackageRevision,
                    PublishedArchiveGeneration: receipt.GenerationId);
            }, archiveHandoff: async (current, jobs, proofs, stillCurrent, prepare) =>
            {
                var run = await fixture.Store.RunCompletionCleanupAsync(current, jobs, proofs, stillCurrent, stagingReceiptReplacing: prepare);
                if (jobs.Count > 0)
                    completion.TrySetResult(run);
                return run;
            });
            manager.Changed += () =>
            {
                if (manager.Snapshot().Any(row => row.Job.State == DownloadState.Completed))
                    queueDone.TrySetResult();
            };
            Assert.Equal(1, manager.EnqueueArchives([plan]));
            await queueDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (!picker)
                Assert.Equal(GogArchiveCleanupRun.Finished, (await completion.Task.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        }
        finally { await manager.StopAsync(); manager.Release(); }
        Assert.Equal(picker, File.Exists(fixture.PartPath(old)));
    }

    [Fact]
    public async Task ImportedCleanupDoesNotReusePermissionAtTheSamePathOnAnotherArchive()
    {
        using var root = new Fixture();
        var settings = root.Settings with { GogImportedCleanupConsent = Guid.NewGuid() };
        using var fixture = new Fixture(root: root.Root, confirmed: settings, enableCleanup: false);
        var old = await AdoptForImportedCleanup(fixture, "11", null, GogInstallPlatform.Linux);
        var auth = GogArchiveInstallAuthorization.Capture(settings, Guid.NewGuid())!;
        await fixture.Publish("11", "1.2.3", "replacement", platform: old.Platform,
            installedRevision: old.PackageRevision, installAuthorization: auth, installerFileName: "game_new.sh");
        var detached = fixture.Root.GetPath("Detached");
        Directory.Move(fixture.Archive, detached);
        Directory.CreateDirectory(fixture.Archive);
        var foreign = GogArchiveVolume.ConfirmWithRetention(settings);
        Assert.Null(foreign.ConfirmedGogImportedCleanupConsent);
        Assert.Null(foreign.ConfirmedGogCleanupConsent);
        Assert.Equal(GogArchiveCleanupRun.VolumeUnavailable, await fixture.Store.RunCleanupAsync(settings, [], () => true));
        Assert.True(File.Exists(Path.Combine(detached, old.SourceDirectory, old.Files[0].RelativePath)));
    }

    [Fact]
    public async Task ImportedCleanupSwitchOffInterruptsAJobEvenAfterItsIntentWasSaved()
    {
        using var root = new Fixture();
        var settings = root.Settings with { GogImportedCleanupConsent = Guid.NewGuid() };
        using var fixture = new Fixture(root: root.Root, confirmed: settings, enableCleanup: false);
        var old = await AdoptForImportedCleanup(fixture, "11", null, GogInstallPlatform.Linux);
        var auth = GogArchiveInstallAuthorization.Capture(settings, Guid.NewGuid())!;
        var next = await fixture.Publish("11", "1.2.3", "replacement", platform: old.Platform,
            installedRevision: old.PackageRevision, installAuthorization: auth, installerFileName: "game_new.sh");
        var manager = new DownloadManagerService(fixture.Root.GetPath("queue", "downloads.json"), new RecordingErrorService(), TimeProvider.System);
        try
        {
            manager.Start(settings, (_, _) => throw new InvalidOperationException("No downloads are queued."));
            var store = new GogArchiveManifestStore((checkpoint, _) =>
            {
                if (checkpoint == GogArchiveManifestCheckpoint.CleanupIntentSaved)
                    manager.UpdateSettings(settings with { GogImportedCleanupConsent = null });
            });
            var result = await store.RunCompletionCleanupAsync(settings, [FinishedImportedJob(settings, next, auth.Operation)], [],
                () => manager.CanRunArchiveCleanup(settings));
            Assert.Equal(GogArchiveCleanupRun.Protected, result.Status);
            Assert.True(manager.CanRunArchiveCleanup(settings with { GogImportedCleanupConsent = null }));
        }
        finally { await manager.StopAsync(); manager.Release(); }
        Assert.True(File.Exists(fixture.PartPath(old)));
        var journal = Assert.Single((await fixture.Store.LoadOverviewAsync(settings)).Receipts,
            receipt => receipt.GenerationId == old.GenerationId).Cleanup!;
        Assert.Equal(GogArchiveCleanupStepState.Pending, Assert.Single(journal.Steps).State);
    }

    [Fact]
    public async Task ImportedCleanupNeverSkipsPastAFailedPartOnAutomaticRestart()
    {
        using var root = new Fixture();
        var settings = root.Settings with { GogImportedCleanupConsent = Guid.NewGuid() };
        using var fixture = new Fixture(root: root.Root, confirmed: settings, enableCleanup: false);
        var old = await AdoptForImportedCleanup(fixture, "11", null, GogInstallPlatform.Windows);
        var auth = GogArchiveInstallAuthorization.Capture(settings, Guid.NewGuid())!;
        var next = await fixture.Publish("11", "1.2.3", "replacement", platform: old.Platform,
            installedRevision: old.PackageRevision, installAuthorization: auth, installerFileName: "game_new.exe");
        var interrupted = new GogArchiveManifestStore((checkpoint, _) =>
        {
            if (checkpoint == GogArchiveManifestCheckpoint.CleanupIntentSaved)
                throw new IOException("Synthetic interruption.");
        });
        Assert.Equal(GogArchiveCleanupRun.PersistenceFailed, (await interrupted.RunCompletionCleanupAsync(settings,
            [FinishedImportedJob(settings, next, auth.Operation)], [], () => true)).Status);
        var path = ReceiptPath(fixture, old);
        var json = JsonNode.Parse(File.ReadAllBytes(path))!;
        var step = json["cleanup"]!["steps"]![0]!.AsObject();
        Assert.Equal("setup_11-1.bin", old.Files[step["index"]!.GetValue<int>()].RelativePath);
        step["state"] = (int)GogArchiveCleanupStepState.Failed;
        step["failure"] = (int)GogArchiveCleanupFailure.Unlink;
        step.Remove("reviewedStamp");
        File.WriteAllText(path, json.ToJsonString());

        var restarted = new GogArchiveManifestStore();
        Assert.Equal(GogArchiveCleanupRun.Finished, await restarted.RunCleanupAsync(settings, [], () => true));
        Assert.All(old.Files, part => Assert.True(File.Exists(Path.Combine(fixture.Archive, old.SourceDirectory, part.RelativePath))));
        Assert.Equal(GogArchiveCleanupRun.Finished, await restarted.RunCleanupAsync(settings, [], () => true, retry: old.GenerationId));
        Assert.All(old.Files, part => Assert.False(File.Exists(Path.Combine(fixture.Archive, old.SourceDirectory, part.RelativePath))));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task ImportedCleanupResumesItsDurableIntentOnlyWhileTheGrantAndMediumStillMatch(bool revoke, bool remount, bool afterUnlink)
    {
        if (remount && Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1")
            return;
        using var root = new Fixture(useMount: remount);
        var settings = root.Settings with { GogImportedCleanupConsent = Guid.NewGuid() };
        using var fixture = new Fixture(root: root.Root, confirmed: settings, enableCleanup: false);
        var old = await AdoptForImportedCleanup(fixture, "11", null, GogInstallPlatform.Linux);
        WriteHistoricalFixture(fixture, old, 3);
        var operation = Guid.NewGuid();
        var auth = GogArchiveInstallAuthorization.Capture(settings, operation)!;
        var next = await fixture.Publish("11", "1.2.3", "replacement", platform: GogInstallPlatform.Linux,
            installedRevision: old.PackageRevision, installAuthorization: auth, installerFileName: "game_new.sh");
        fixture.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(settings));
        using (var queue = new DownloadQueueStore(fixture.Root.GetPath("downloads.json")))
        {
            _ = queue.Load();
            queue.Save([FinishedImportedJob(settings, next, operation)]);
        }
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, WorkingDirectory = fixture.Root.RootPath
        };
        var checkpoint = afterUnlink ? GogArchiveManifestCheckpoint.CleanupUnlinked : GogArchiveManifestCheckpoint.CleanupIntentSaved;
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
                     fixture.Root.RootPath, checkpoint.ToString() })
            start.ArgumentList.Add(argument);
        using (var process = Process.Start(start)!)
        {
            try { Assert.Equal("checkpoint", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15))); }
            finally
            {
                if (!process.HasExited)
                    process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        Assert.Equal(!afterUnlink, File.Exists(fixture.PartPath(old)));
        var pending = Assert.Single((await fixture.Store.LoadOverviewAsync(settings)).Receipts, item => item.GenerationId == old.GenerationId);
        Assert.Equal(GogArchiveCleanupStepState.Pending, Assert.Single(pending.Cleanup!.Steps).State);
        Assert.NotNull(pending.Cleanup.Steps[0].ReviewedStamp);
        if (remount)
        {
            root.Unmount();
            root.Remount();
            Assert.True(GogArchiveVolume.Validate(settings).HasCleanupConsent(settings));
        }
        var resumed = revoke ? settings with { GogImportedCleanupConsent = Guid.NewGuid() } : settings;
        Assert.Equal(GogArchiveCleanupRun.Finished, await new GogArchiveManifestStore().RunCleanupAsync(resumed, [], () => true));
        Assert.Equal(revoke, File.Exists(fixture.PartPath(old)));
        Assert.True(File.Exists(fixture.PartPath(next)));
        if (afterUnlink)
        {
            var updated = Assert.Single((await fixture.Store.LoadOverviewAsync(resumed)).Receipts, item => item.GenerationId == old.GenerationId);
            Assert.Equal(GogArchiveCleanupStepState.Uncertain, Assert.Single(updated.Cleanup!.Steps).State);
        }
    }

    private static StoreInstallationReceipt InstalledProof(string revision) =>
        new(Guid.NewGuid().ToString("N"), revision, StoreInstallationReceipt.Hash("fixture install path"));

    private static DownloadJob FinishedImportedJob(DownloadSettings selection, GogArchivePackageReceipt receipt, Guid operation) =>
        new(operation, "game", DownloadStore.Gog, DownloadKind.Update, receipt.PackageRevision, false, false, false, DownloadState.Completed,
            Platform: GogInstallerArchive.GetPlatformName(receipt.Platform), StoreGameId: receipt.Assignment.ProductId,
            ArchiveTarget: GogArchiveTarget.Capture(selection), ArchiveInstallConsent: selection.GogCleanupConsent,
            ArchiveInstallApplied: true, InstalledArchiveGeneration: receipt.GenerationId,
            ArchiveImportedCleanupConsent: selection.ConfirmedGogImportedCleanupConsent);

    private static void WriteHistoricalFixture(Fixture fixture, GogArchivePackageReceipt receipt, int schema)
    {
        var path = ReceiptPath(fixture, receipt);
        var json = JsonNode.Parse(File.ReadAllBytes(path))!;
        json["schemaVersion"] = schema;
        json.AsObject().Remove("importCleanupConsent");
        foreach (var part in json["files"]!.AsArray())
            part!["fileIdentity"]!.AsObject().Remove("mode");
        File.WriteAllText(path, json.ToJsonString());
    }

    private static async Task<GogArchivePackageReceipt> AdoptForImportedCleanup(Fixture fixture, string product,
        string? parent, GogInstallPlatform platform)
    {
        const string folder = "Game";
        var installer = "setup_" + product + (platform == GogInstallPlatform.Windows ? ".exe" : ".sh");
        var assignment = new GogArchiveAssignment(product, "Game " + product, folder, parent,
            InstallerSets: parent == null ? default : [new(folder, installer)]);
        var names = platform == GogInstallPlatform.Windows ? new[] { installer, "setup_" + product + "-1.bin" } : [installer];
        foreach (var name in names)
            fixture.Root.CreateFile("Archive/" + folder + "/" + name, "original " + name);
        var saved = await fixture.Store.SaveAsync(fixture.Settings, await fixture.Store.LoadAsync(fixture.Settings), assignment);
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, saved.Status);
        var path = Path.Combine(fixture.Archive, folder);
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(path, LinuxFileSystemHelper.ReadEntryIdentity(path)!.Value);
        var metadata = names.Select(name =>
        {
            var bytes = Encoding.UTF8.GetBytes("original " + name);
            return new GogArchiveFileMetadata(null, name, bytes.Length, Convert.ToHexString(MD5.HashData(bytes)));
        }).ToArray();
        var variant = new GogArchiveVariant(platform, "en", "fixture-group", "1.2.1", metadata);
        var package = new GogArchivePackageResult(new(product, assignment.ProductTitle!, parent), variant, GogArchiveEvidence.Current,
            names.Select(name => new GogArchivePartResult(name, GogArchivePartStatus.Verified,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("original " + name))), directory.ObserveFile(name))).ToArray(),
            CheckedAt: DateTimeOffset.UtcNow);
        var adopted = fixture.Store.PublishPackage(fixture.Settings, saved.Snapshot!, assignment, folder, directory.Identity, package,
            () => true, default);
        Assert.Equal(GogArchiveAdoptionStatus.Saved, adopted.Status);
        return adopted.Receipt!;
    }
}
