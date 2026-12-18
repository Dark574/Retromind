using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    // A surviving part after interruption may be in the private workspace. Check
    // the actual object against the durable journal, including its recorded identity.
    private static async Task<bool> CleanupPartRetained(Fixture fixture, string path)
    {
        if (File.Exists(path)) return true;
        var name = Path.GetFileName(path);
        var relative = Path.GetRelativePath(fixture.Archive, Path.GetDirectoryName(path)!);
        var overview = await fixture.Store.LoadOverviewAsync(fixture.Settings);
        var workspaces = overview.Receipts.SelectMany(r =>
            r.OriginalPublications().SelectMany(p => p.Originals)
                .Where(o => o.Generation == null && o.Installer.Directory == relative)
                .Select(o => o.Progress?.Workspace)
                .Concat(r.SourceDirectory == relative ? [r.Cleanup?.Workspace] : [])).OfType<GogCleanupWorkspace>();
        foreach (var workspace in workspaces)
        {
            var part = workspace.Progress.Parts.SingleOrDefault(p => p.Name == name && p.State != RemovalStep.Removed);
            var folder = Path.Combine(fixture.Archive, workspace.Progress.Folder);
            if (part == null || !File.Exists(Path.Combine(folder, name))) continue;
            var identity = ReadEntryIdentity(folder);
            Assert.Equal(workspace.Progress.Workspace, identity);
            using var dir = new DirectoryHandle(folder, identity!.Value);
            var stamp = dir.ObserveFile(name)!.Value;
            Assert.True(ArchiveRemovalExecutor.SameAfterMove(part.Original, stamp));
            if (part.Captured != null) Assert.Equal(part.Captured, stamp);
            return true;
        }
        return false;
    }

    [Fact]
    public async Task AutomaticCleanup_VerifiesLastPartBeforeAnyIrreversibleRemoval()
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1.0", "previous");
        var next = await f.Publish("11", "2.0", "replacement", [old]);
        var paths = PartPaths(f, old).ToArray();
        File.WriteAllText(paths[^1], "changed last part");
        using var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, next).Concat(paths));
        await f.Store.RunCleanupAsync(f.Settings, [Completion(f.Settings, next, old)], () => true);
        Assert.All(paths, path => Assert.True(File.Exists(path)));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
        var receipt = Find(await f.Store.PreviewCleanupAsync(f.Settings), old).Previous;
        Assert.False(receipt.IsFullyRemoved);
        Assert.Contains(receipt.Cleanup!.Steps, step => step.State == GogArchiveCleanupStepState.Changed);
        Assert.All(opens.CountOpens(), file => Assert.InRange(file.Value, 0, 1));
    }

    [Theory]
    [InlineData("1.0", "new content")]
    [InlineData("2.0", "new content")]
    [InlineData("3.0", "old content")]
    public async Task AutomaticCleanup_KnownDowngradeEquivalentVersionAndRenamedPayloadStayProtected(string version, string contents)
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "2.0", "old content", platform: GogInstallPlatform.Linux,
            installerFileName: "old.sh");
        var next = await f.Publish("11", version, contents, [old], platform: GogInstallPlatform.Linux,
            installerFileName: "new.sh");
        await f.Store.RunCleanupAsync(f.Settings, [Completion(f.Settings, next, old)], () => true);
        Assert.True(File.Exists(f.PartPath(old)));
        Assert.True(File.Exists(f.PartPath(next)));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
    }

    [Fact]
    public async Task AutomaticCleanup_RevokedCapturedSetIsReturnedWithoutAnotherUnlink()
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1.0", "old");
        var next = await f.Publish("11", "2.0", "new", [old]);
        var store = new GogArchiveManifestStore((eventName, _) =>
        {
            if (eventName == GogArchiveManifestCheckpoint.RemovalPrepared)
                throw new OperationCanceledException();
        });
        Assert.Equal(GogArchiveCleanupRun.Protected,
            await store.RunCleanupAsync(f.Settings, [Completion(f.Settings, next, old)], () => true));
        Assert.All(PartPaths(f, old), path => Assert.False(File.Exists(path)));
        foreach (var path in PartPaths(f, old)) Assert.True(await CleanupPartRetained(f, path));
        // A manifest edit cannot detach the owner of captured files.
        Assert.Equal(GogArchiveManifestWriteStatus.Blocked, (await f.Store.RemoveAsync(f.Settings,
            await f.Store.LoadAsync(f.Settings), old.Assignment.ProductId)).Status);
        var protectedSettings = f.Settings.ProtectExistingInstallers();
        await store.RefreshReviewedCleanupAsync(protectedSettings, default);
        Assert.All(PartPaths(f, old), path => Assert.True(File.Exists(path)));
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        var result = Find(await store.PreviewCleanupAsync(protectedSettings), old).Previous;
        Assert.Null(result.Cleanup!.Workspace);
        Assert.False(result.IsFullyRemoved);
    }

    [Theory]
    [InlineData(nameof(GogArchiveManifestCheckpoint.RemovalMove))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.RemovalMoved))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.RemovalCaptured))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.RemovalPrepared))]
    [InlineData(nameof(GogArchiveManifestCheckpoint.CleanupResultSaved))]
    public async Task AutomaticCleanup_ResumesWorkspaceAfterProcessExit(string point)
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1.0", "previous");
        var next = await f.Publish("11", "2.0", "replacement", [old]);
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(f.Settings));
        using (var queue = new DownloadQueueStore(f.Root.GetPath("downloads.json")))
        {
            queue.Load();
            queue.Save([Completion(f.Settings, next, old)]);
        }
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
            f.Root.RootPath, "automatic-exit", point }) info.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(info, TimeSpan.FromSeconds(60));
        Assert.True(code == 73, stdout + stderr);
        var before = (await f.Store.LoadOverviewAsync(f.Settings)).Receipts.Single(r => r.GenerationId == old.GenerationId);
        var workspace = Assert.IsType<GogCleanupWorkspace>(before.Cleanup!.Workspace);
        Assert.True(await CleanupPartRetained(f, PartPaths(f, old).Last()));
        var remaining = workspace.Progress.Parts.Where(p => p.State != RemovalStep.Removed).Select(p =>
        {
            var source = Path.Combine(f.Archive, old.SourceDirectory, p.Name);
            return File.Exists(source) ? source : Path.Combine(f.Archive, workspace.Progress.Folder, p.Name);
        }).Concat(PartPaths(f, next)).ToArray();
        using var opens = new GogArchiveManifestTests.OpenMonitor(remaining);
        Assert.Equal(GogArchiveCleanupRun.Finished, await new GogArchiveManifestStore().RunCleanupAsync(f.Settings, [], () => true));
        Assert.All(opens.CountOpens(), file => Assert.Equal(1, file.Value));
        Assert.All(PartPaths(f, old), path => Assert.False(File.Exists(path)));
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        var result = Find(await f.Store.PreviewCleanupAsync(f.Settings), old).Previous;
        Assert.True(result.IsFullyRemoved);
        Assert.Null(result.Cleanup!.Workspace);
    }

    [Fact]
    public async Task AutomaticCleanup_ClosesConfirmedResultsAfterWorkspaceRemovalAndRevocation()
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1.0", "previous");
        var next = await f.Publish("11", "2.0", "replacement", [old]);
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(f.Settings));
        using (var queue = new DownloadQueueStore(f.Root.GetPath("downloads.json")))
        {
            queue.Load();
            queue.Save([Completion(f.Settings, next, old)]);
        }
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
            f.Root.RootPath, "automatic-exit", nameof(GogArchiveManifestCheckpoint.CleanupWorkspaceClosed) }) info.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(info, TimeSpan.FromSeconds(60));
        Assert.True(code == 73, stdout + stderr);
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        Assert.All(PartPaths(f, old), path => Assert.False(File.Exists(path)));
        File.WriteAllText(f.PartPath(next), "replacement changed after the confirmed removal");
        using var opens = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, next));
        var preview = await f.Store.RefreshReviewedCleanupAsync(f.Settings.ProtectExistingInstallers(), default);
        var result = Find(preview, old).Previous;
        Assert.True(result.IsFullyRemoved);
        Assert.Null(result.Cleanup!.Workspace);
        Assert.All(opens.CountOpens(), file => Assert.Equal(0, file.Value));
    }

    [Fact]
    public async Task PrivateMount_AutomaticCleanup_CapturedWorkspaceResumesAfterConfirmedRemount()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var f = new Fixture(useMount: true);
        var old = await f.Publish("11", "1.0", "previous");
        var next = await f.Publish("11", "2.0", "replacement", [old]);
        var interrupted = new GogArchiveManifestStore((eventName, _) =>
        {
            if (eventName == GogArchiveManifestCheckpoint.RemovalPrepared) throw new OperationCanceledException();
        });
        Assert.Equal(GogArchiveCleanupRun.Protected,
            await interrupted.RunCleanupAsync(f.Settings, [Completion(f.Settings, next, old)], () => true));
        foreach (var path in PartPaths(f, old)) Assert.True(await CleanupPartRetained(f, path));
        RemountWithSpare(f);
        Assert.True(GogArchiveVolume.Validate(f.Settings).HasCleanupConsent(f.Settings));
        Assert.Equal(GogArchiveCleanupRun.Finished, await f.Store.RunCleanupAsync(f.Settings, [], () => true));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        Assert.All(PartPaths(f, old), path => Assert.False(File.Exists(path)));
        Assert.All(PartPaths(f, next), path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task AutomaticCleanup_UpdateHandoffsAndTwoSuccessiveUpdatesSurviveProcessRestarts()
    {
        using var f = new Fixture();
        var original = await f.Publish("1347700224", "1.0", "version A", platform: GogInstallPlatform.Linux);
        var installed = f.Root.CreateFile("Games/RogueTrader/version", original.VersionLabel!);
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(f.Settings));
        var queuePath = f.Root.GetPath("downloads.json");
        using var api = new GogArchiveInventoryTests.Fixture([original.Assignment.ProductId], [original.Assignment.ProductId]);
        var futureOperation = Guid.NewGuid();
        api.AddProduct(original.Assignment.ProductId, "Rogue Trader", [],
            api.Group("linux", "en", "fixture-group", "3.0", api.Part("setup.sh", "version 3.0")));
        api.Responses["/files/1/setup.sh"] = () => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes("version 3.0"))
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream") }
            }
        };
        await api.SignInAsync();
        var futurePackage = Assert.IsType<GogInstallerPackage>(await api.Installer.ResolveInstallerPackageAsync(
            original.Assignment.ProductId, GogInstallPlatform.Linux));
        var staging = GogInstallerArchive.GetStagingDirectory(futurePackage, futureOperation);
        var futureFiles = await api.Installer.DownloadInstallerPackageAsync(futurePackage, staging, null, null, null, default,
            queueJobId: futureOperation, prepareForInstallation: true);
        var futureRevision = GogInstallerArchive.GetRevision(futurePackage);
        var futurePart = Assert.IsType<GogPreparedInstallComponent>(GogPreparedInstallSource.CaptureStaging(
            futurePackage, futureFiles, futureFiles.LocalPayload?.Revision ?? futureRevision, 0));
        var future = new DownloadJob(futureOperation, "installed", DownloadStore.Gog, DownloadKind.Update,
            futureRevision, false, false, false, DownloadState.Paused, PayloadReady: true, Platform: "linux",
            StoreGameId: original.Assignment.ProductId, PayloadRevision: futurePart.Payload,
            ArchiveTarget: GogArchiveTarget.Capture(f.Settings), ArchiveInstallConsent: f.Settings.GogCleanupConsent,
            GogPlan: new(1, futurePart));
        var requests = api.RequestPaths.Count;
        var previous = original;
        foreach (var version in new[] { "2.0", "3.0" })
        {
            var operation = version == "3.0" ? futureOperation : Guid.NewGuid();
            if (version == "3.0")
            {
                using var queue = new DownloadQueueStore(queuePath);
                Assert.Contains(queue.Load().Jobs, j => j.Id == futureOperation && j.GogPlan?.Base.Staging == futurePart.Staging);
                using var staged = GogPreparedInstallSource.OpenStaging(futurePart);
                Assert.Equal("version 3.0", File.ReadAllText(staged.Files.EntryFilePath));
            }
            var auth = GogArchiveInstallAuthorization.Capture(f.Settings, operation)!;
            var replacement = await f.Publish(original.Assignment.ProductId, version, "version " + version,
                platform: original.Platform, installedRevision: previous.PackageRevision, installAuthorization: auth);
            Assert.False(replacement.InstallCleanup!.Completed);
            var job = new DownloadJob(operation, "installed", DownloadStore.Gog, DownloadKind.Update,
                replacement.PackageRevision, false, false, false, DownloadState.InstallationPending,
                PayloadReady: true, Platform: "linux", StoreGameId: replacement.Assignment.ProductId,
                PayloadRevision: replacement.PayloadRevision, ArchiveTarget: auth.Target, ArchiveInstallConsent: auth.Consent);
            if (version == "3.0")
            {
                Assert.Equal(future.Revision, replacement.PackageRevision);
                job = future with { State = DownloadState.InstallationPending };
            }
            // The newer package is also a paused offline installation source. Its
            // precise binding must not keep the separately identified predecessor alive.
            var part = GogArchiveManifestStore.CaptureLocalArchiveComponent(replacement, "Rogue Trader", version);
            var consumer = job with { Id = Guid.NewGuid(), ItemId = "consumer", State = DownloadState.Paused,
                GogPlan = new(1, part), PayloadRevision = part.Payload, ArchiveInstallConsent = null };
            using (var queue = new DownloadQueueStore(queuePath))
            {
                queue.Load();
                queue.Save(version == "2.0" ? [job, consumer, future] : [job, consumer]);
            }
            var manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System);
            manager.Start(f.Settings, (_, _) => throw new InvalidOperationException("No download expected."));
            try
            {
                File.WriteAllText(installed, version);
                manager.CompleteInstalledUpdate(new(job.ItemId, job.Store, job.StoreGameId!, job.Revision, job.Platform!,
                    Receipt: new(Guid.NewGuid().ToString("N"), job.Revision, new string('B', 64)),
                    ArchiveGeneration: replacement.GenerationId), librarySaved: true);
                Assert.True(manager.Change(job.Id, DownloadAction.Remove));
                Assert.Equal(version == "2.0" ? 2 : 1, manager.Snapshot().Length);
                Assert.Contains(manager.Snapshot(), row => row.Job.Id == consumer.Id);
            }
            finally { await manager.StopAsync(); manager.Release(); }

            using (var queue = new DownloadQueueStore(queuePath))
            {
                var state = queue.Load();
                Assert.Equal(operation, Assert.Single(state.PendingArchiveJobs!).Id);
                Assert.Equal(replacement.GenerationId, state.PendingArchiveJobs![0].InstalledArchiveGeneration);
            }
            await RunHandoffProcess(f);
            Assert.All(PartPaths(f, previous), path => Assert.False(File.Exists(path)));
            Assert.All(PartPaths(f, replacement), path => Assert.True(File.Exists(path)));
            Assert.Equal(version, File.ReadAllText(installed));
            Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
            using (var queue = new DownloadQueueStore(queuePath))
            {
                var state = queue.Load();
                Assert.Empty(state.PendingArchiveJobs ?? []);
                Assert.Equal(version == "2.0" ? 2 : 1, state.Jobs.Count);
                Assert.Contains(state.Jobs, j => j.Id == consumer.Id);
            }
            var overview = await f.Store.LoadOverviewAsync(f.Settings);
            Assert.True(overview.Receipts.Single(r => r.GenerationId == previous.GenerationId).IsFullyRemoved);
            Assert.True(overview.Receipts.Single(r => r.GenerationId == replacement.GenerationId).InstallCleanup!.Completed);
            previous = replacement;
        }
        Assert.Equal(requests, api.RequestPaths.Count);
    }

    [Fact]
    public async Task AutomaticCleanup_FamilyOnlyCompletesDurablyAppliedComponents()
    {
        using var f = new Fixture();
        var old = new List<GogArchivePackageReceipt>();
        var next = new List<GogArchivePackageReceipt>();
        var completions = new List<GogArchiveLibraryCompletion>();
        foreach (var id in new[] { "11", "12", "13", "14", "15" })
        {
            var parent = id == "11" ? null : "11";
            var predecessor = await f.Publish(id, "1.0", "old " + id, platform: GogInstallPlatform.Linux,
                parent: parent, installerFileName: id + "-old.sh");
            old.Add(predecessor);
            if (id == "13") continue; // unchanged and reused DLC
            var auth = GogArchiveInstallAuthorization.Capture(f.Settings, Guid.NewGuid())!;
            var replacement = await f.Publish(id, "2.0", "new " + id, platform: GogInstallPlatform.Linux,
                parent: parent, installedRevision: predecessor.PackageRevision, installAuthorization: auth,
                installerFileName: id + "-new.sh");
            next.Add(replacement);
            if (id is "14" or "15") continue; // failed and explicitly skipped: no successful component receipt
            var proof = GogArchiveInstallCompletion.From(replacement, auth)!;
            completions.Add(new(proof, "installed", new(Guid.NewGuid().ToString("N"),
                replacement.PackageRevision, new string('C', 64)), parent != null, Published: true));
        }
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(f.Settings));
        var path = f.Root.GetPath("downloads.json");
        using (var queue = new DownloadQueueStore(path))
        {
            queue.Load();
            queue.Save([], pendingArchiveInstalls: completions);
        }
        await RunHandoffProcess(f);
        foreach (var receipt in old)
            Assert.Equal(receipt.Assignment.ProductId is not ("11" or "12"), File.Exists(f.PartPath(receipt)));
        Assert.All(next, receipt => Assert.True(File.Exists(f.PartPath(receipt))));
        Assert.Empty(Directory.GetDirectories(f.Archive, ".retromind-removal-*"));
        using var reopened = new DownloadQueueStore(path);
        Assert.Empty(reopened.Load().PendingArchiveInstalls ?? []);
    }

    private static async Task RunHandoffProcess(Fixture fixture)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
            fixture.Root.RootPath, "automatic-handoff" }) info.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(info, TimeSpan.FromSeconds(60));
        Assert.True(code == 0, stdout + stderr);
    }

    private static async Task<int> RunAutomaticHandoffAsync(string root, DownloadSettings settings)
    {
        var manager = new DownloadManagerService(Path.Combine(root, "downloads.json"), new RecordingErrorService(), TimeProvider.System);
        var store = new GogArchiveManifestStore(installerDirectoryInUse: manager.IsGogArchiveSourceInUse,
            reserveCleanup: manager.ReserveRemoval);
        var finished = new TaskCompletionSource<GogArchiveCompletionRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Start(settings, (_, _) => throw new InvalidOperationException("No download expected."),
            archiveHandoff: async (selection, jobs, installations, current, prepare) =>
            {
                var run = await store.RunCompletionCleanupAsync(selection, jobs, installations, current,
                    stagingReceiptReplacing: prepare);
                finished.TrySetResult(run);
                return run;
            });
        try
        {
            var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(GogArchiveCleanupRun.Finished, result.Status);
        }
        finally { await manager.StopAsync(); manager.Release(); }
        return 0;
    }

    private static async Task<int> RunAutomaticExitAsync(string root, DownloadSettings settings, string point)
    {
        using var queue = new DownloadQueueStore(Path.Combine(root, "downloads.json"));
        var jobs = queue.Load().Jobs;
        var store = new GogArchiveManifestStore((eventName, _) =>
        {
            if (eventName.ToString() == point) Environment.Exit(73);
        });
        await store.RunCleanupAsync(settings, jobs, () => true);
        return 2;
    }
}
