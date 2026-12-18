using System.Diagnostics;
using System.Text.Json;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    private static DownloadJob PreparedUpdate(Fixture f, GogArchivePackageReceipt next) =>
        new(Guid.NewGuid(), "installed", DownloadStore.Gog, DownloadKind.Update, next.PackageRevision,
            false, false, false, DownloadState.InstallationPending, PayloadReady: true, Platform: "windows",
            StoreGameId: next.Assignment.ProductId, PayloadRevision: next.PackageRevision,
            ArchiveTarget: GogArchiveTarget.Capture(f.Settings), ArchiveInstallConsent: f.Settings.GogCleanupConsent);

    [Theory]
    [InlineData("provider", true)]
    [InlineData("payload", true)]
    [InlineData("different-revision", false)]
    [InlineData("different-payload", false)]
    [InlineData("paused", false)]
    public async Task Removal_UnregisteredOriginalRespectsLegacyPendingSourceIdentity(string scenario, bool allowed)
    {
        using var f = new Fixture();
        var (old, next) = await Diplomacy(f, false);
        var job = PreparedUpdate(f, next);
        using (var queue = new DownloadQueueStore(f.Root.GetPath("queue", "queue.json")))
        {
            queue.Load();
            queue.Save([scenario switch
            {
                "payload" => job with { PayloadRevision = next.PayloadRevision },
                "different-revision" => job with { Revision = old.PackageRevision, PayloadRevision = old.PayloadRevision },
                "different-payload" => job with { PayloadRevision = old.PayloadRevision },
                "paused" => job with { State = DownloadState.Paused },
                _ => job
            }], isPaused: true);
        }
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        var original = new ArchivePackageKey(DownloadStore.Gog, next.ArchiveId, next.Assignment.ProductId, Guid.NewGuid().ToString("N"));
        Assert.Null(q.Manager.ReserveRemoval(original));
        using var reserved = q.Manager.ReserveRemoval(original, [], [], next);
        Assert.Equal(allowed, reserved != null);
    }

    [Fact]
    public async Task Removal_DiplomacyCompletedUpdateWithoutArchiveOperationSurvivesProcessRestart()
    {
        using var f = new Fixture();
        var (old, next) = await Diplomacy(f, true);
        var installed = f.Root.CreateFile("Games/Diplomacy/version", old.VersionLabel!);
        var job = PreparedUpdate(f, next);
        var path = f.Root.GetPath("queue", "queue.json");
        using (var queue = new DownloadQueueStore(path))
        {
            queue.Load();
            queue.Save([job]);
        }
        await using (var q = new RemovalQueue(f.Root.RootPath, f.Settings))
        {
            Assert.Equal(DownloadState.InstallationPending, Assert.Single(q.Manager.Snapshot()).Job.State);
            File.WriteAllText(installed, next.VersionLabel!);
            q.Manager.CompleteInstalledUpdate(new(job.ItemId, job.Store, job.StoreGameId!, job.Revision, job.Platform!,
                Receipt: new(Guid.NewGuid().ToString("N"), job.Revision, new string('B', 64))), librarySaved: true);
            var completed = Assert.Single(q.Manager.Snapshot()).Job;
            Assert.True(completed.HasArchiveInstallCompletion);
            Assert.Null(completed.InstalledArchiveGeneration);
            Assert.True(q.Manager.Change(job.Id, DownloadAction.Remove));
            Assert.Empty(q.Manager.Snapshot());
        }

        using (var queue = new DownloadQueueStore(path))
        {
            var state = queue.Load();
            Assert.Empty(state.Jobs);
            var pending = Assert.Single(state.PendingArchiveJobs!);
            Assert.Equal(job with { State = DownloadState.Completed, ArchiveInstallApplied = true }, pending);
        }
        var survivor = File.ReadAllBytes(ReceiptPath(f, next));
        using var monitor = new GogArchiveManifestTests.OpenMonitor(PartPaths(f, old).Concat(PartPaths(f, next)));
        f.Root.CreateFile("cleanup-test-selection.json", JsonSerializer.Serialize(f.Settings));
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { typeof(GogArchiveCleanupTests).Assembly.Location, "--gog-archive-cleanup-probe",
            f.Root.RootPath, "completed-update-removal", old.GenerationId, next.GenerationId }) info.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(info, TimeSpan.FromSeconds(60));
        Assert.True(code == 0, stdout + stderr);
        Assert.All(PartPaths(f, old), p => Assert.False(File.Exists(p)));
        Assert.False(File.Exists(ReceiptPath(f, old)));
        Assert.All(PartPaths(f, next), p => Assert.True(File.Exists(p)));
        Assert.Equal(survivor, File.ReadAllBytes(ReceiptPath(f, next)));
        Assert.Equal(next.VersionLabel, File.ReadAllText(installed));
        Assert.All(monitor.CountOpens(), file => Assert.Equal(0, file.Value));

        // The next regular handoff can retire the proof without writing cleanup authority.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(f.Settings, (_, _) => throw new InvalidOperationException(), archiveHandoff:
            async (settings, jobs, proofs, current, prepare) =>
            {
                var run = await f.Store.RunCompletionCleanupAsync(settings, jobs, proofs, current,
                    transferOnly: true, stagingReceiptReplacing: prepare);
                done.TrySetResult();
                return run;
            });
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally { await manager.StopAsync(); manager.Release(); }
        using var reopened = new DownloadQueueStore(path);
        Assert.Empty(reopened.Load().PendingArchiveJobs ?? []);
        Assert.Equal(survivor, File.ReadAllBytes(ReceiptPath(f, next)));
    }

    private static async Task<int> RunCompletedUpdateRemovalAsync(string root, DownloadSettings settings, string oldId, string newId)
    {
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        await using var q = new RemovalQueue(root, settings);
        Assert.False(q.Manager.PersistenceFailed);
        Assert.Empty(q.Manager.Snapshot());
        using var vm = new GogArchiveInventoryViewModel(api.Inventory, () => settings, () => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException(), new GogArchiveManifestStore(), removalQueue: q.Manager,
            confirmDeletion: _ => Task.FromResult(true));
        await vm.LoadAssignments.ExecuteAsync(null);
        vm.TitleSearch = "Diplomacy";
        foreach (var id in new[] { newId, oldId })
        {
            vm.SelectedOverviewGeneration = vm.SelectedInstallerSets.Single(r => r.Key == id);
            await vm.RemovalReady;
            Assert.True(vm.RemoveReviewedInstaller.CanExecute(null), vm.RemovalHint);
        }
        await vm.RemoveReviewedInstaller.ExecuteAsync(null);
        await vm.RemovalReady;
        Assert.Equal(newId, Assert.Single(vm.SelectedInstallerSets).Key);
        Assert.True(vm.RemoveReviewedInstaller.CanExecute(null), vm.RemovalHint);
        Assert.Empty(api.RequestPaths);
        return 0;
    }

    [Fact]
    public async Task Removal_ArchiveOperationProtectsItsPredecessorAndNamesTheOutstandingLibrarySave()
    {
        using var f = new Fixture();
        var old = await f.Publish("11", "1", "previous");
        var auth = GogArchiveInstallAuthorization.Capture(f.Settings, Guid.NewGuid())!;
        var next = await f.Publish("11", "2", "replacement", installedRevision: old.PackageRevision, installAuthorization: auth);
        var completion = GogArchiveInstallCompletion.From(next, auth)!;
        var proof = new GogArchiveLibraryCompletion(completion, "game",
            new(Guid.NewGuid().ToString("N"), next.PackageRevision, new string('B', 64)), false);
        using (var queue = new DownloadQueueStore(f.Root.GetPath("queue", "queue.json")))
        {
            queue.Load();
            queue.Save([], pendingArchiveInstalls: [proof]);
        }
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        Assert.False(q.Manager.PersistenceFailed);
        var index = new GogArchiveManifestStore.RemovalIndex(await ReadRemovalOverview(f));
        Assert.Equal(ArchiveUse.SavePending, index.Prepare(f.Settings, "11", next.GenerationId, q.Manager.GetArchiveUse).Use);
        Assert.Equal(ArchiveRemovalBlock.PendingPublication,
            index.Prepare(f.Settings, "11", old.GenerationId, q.Manager.GetArchiveUse).Block);
    }

    [Fact]
    public async Task Removal_HandoffPreservesCombinedAndUnmatchedInstallationProofs()
    {
        using var f = new Fixture();
        var (old, next) = await Diplomacy(f, false);
        var proof = PreparedUpdate(f, next) with { State = DownloadState.Completed, ArchiveInstallApplied = true };
        var other = proof with { Id = Guid.NewGuid(), Revision = new string('C', 64) };
        var download = Completion(f.Settings, next, old);
        var path = f.Root.GetPath("queue", "queue.json");
        using (var queue = new DownloadQueueStore(path))
        {
            queue.Load();
            queue.Save([download with
            {
                State = DownloadState.Paused, PublishedArchiveGeneration = null,
                ArchiveDownload = download.ArchiveDownload! with { CleanupInstallation = proof.Id }
            }], pendingArchiveJobs: [proof, other]);
        }
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        var done = new TaskCompletionSource<GogArchiveCompletionRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Start(f.Settings, (_, _) => throw new InvalidOperationException(), archiveHandoff:
            async (settings, jobs, proofs, current, prepare) =>
            {
                var run = await f.Store.RunCompletionCleanupAsync(settings, jobs, proofs, current,
                    transferOnly: true, stagingReceiptReplacing: prepare);
                done.TrySetResult(run);
                return run;
            });
        try
        {
            var result = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(proof, Assert.Single(result.Jobs));
            var index = new GogArchiveManifestStore.RemovalIndex(await ReadRemovalOverview(f));
            var plan = index.Prepare(f.Settings, old.Assignment.ProductId, old.GenerationId, manager.GetArchiveUse);
            Assert.Equal(ArchiveUse.Paused, plan.Use);
        }
        finally { await manager.StopAsync(); manager.Release(); }
        using var reopened = new DownloadQueueStore(path);
        Assert.Equal([proof, other], reopened.Load().PendingArchiveJobs!);
    }

    [Theory]
    [InlineData("paused", "Paused")]
    [InlineData("failed", "Recovery")]
    [InlineData("product", "Paused")]
    [InlineData("pending", "PendingInstallation")]
    [InlineData("retry", "ArchiveRetry")]
    [InlineData("history", "None")]
    [InlineData("save", "SavePending")]
    [InlineData("save-metadata", "None")]
    [InlineData("retry-plan", "ArchiveRetry")]
    [InlineData("generation", "Completion")]
    [InlineData("corrupt", "QueueUnavailable")]
    [InlineData("staging", "None")]
    [InlineData("staging-proof", "Staging")]
    [InlineData("staging-revision", "Staging")]
    public async Task Removal_OnlyProtectSourcesStillNeededAfterRestart(string scenario, string expected)
    {
        using var f = new Fixture();
        var (old, next) = await Diplomacy(f, false);
        var job = PreparedUpdate(f, next);
        var part = GogArchiveManifestStore.CaptureLocalArchiveComponent(next, "Diplomacy", "1.0.223");
        var plan = new GogPreparedInstallPlan(1, part);
        var path = f.Root.GetPath("queue", "queue.json");
        if (scenario == "corrupt")
            f.Root.CreateFile("queue/queue.json", "{");
        else
        {
            using var queue = new DownloadQueueStore(path);
            queue.Load();
            if (scenario == "generation")
                queue.Save([], isPaused: true, pendingArchiveJobs: [job with { State = DownloadState.Completed,
                    ArchiveInstallApplied = true, InstalledArchiveGeneration = next.GenerationId }]);
            else if (scenario.StartsWith("staging", StringComparison.Ordinal))
            {
                var stamp = next.Files[0].FileIdentity;
                var bound = scenario == "staging-proof";
                var proof = new GogQueuedStagingArchive(job.ArchiveTarget!, next.SourceDirectory, next.SourceIdentity!.Value,
                    next.Files.ToDictionary(p => p.RelativePath, p => p.FileIdentity),
                    bound ? Path.Combine(next.SourceDirectory, next.FileName) : null, bound ? stamp : null);
                queue.Save([], isPaused: true, pendingGogStaging: [new(job.Id, job.StoreGameId!, job.Platform!, job.Revision,
                    job.PayloadRevision!, 0, Guid.NewGuid(), stamp, scenario == "staging" ? null : proof)]);
            }
            else
            {
                var prepared = job with { GogPlan = plan, PayloadRevision = part.Payload };
                queue.Save([scenario switch
                {
                    "paused" => prepared with { State = DownloadState.Paused },
                    "failed" => prepared with { State = DownloadState.Failed, Reason = DownloadReason.OperationFailed },
                    "product" => job with { State = DownloadState.Paused },
                    "pending" => prepared,
                    "retry" => job with { State = DownloadState.Completed, GogArchivePendingAfterInstall = true },
                    "retry-plan" => prepared with { State = DownloadState.Completed, GogArchivePendingAfterInstall = true },
                    "save" or "save-metadata" => (scenario == "save" ? prepared : job) with
                    {
                        State = DownloadState.Completed, Reason = DownloadReason.SavePending,
                        PendingInstallation = new(Guid.NewGuid().ToString("N"), job.Revision, new string('B', 64))
                    },
                    _ => prepared with { State = DownloadState.Completed }
                }], isPaused: true);
            }
        }
        await using var q = new RemovalQueue(f.Root.RootPath, f.Settings);
        Assert.Equal(scenario == "corrupt", q.Manager.PersistenceFailed);
        var index = new GogArchiveManifestStore.RemovalIndex(await ReadRemovalOverview(f));
        ArchiveRemovalPlan Preview(GogArchivePackageReceipt r) =>
            index.Prepare(f.Settings, r.Assignment.ProductId, r.GenerationId, q.Manager.GetArchiveUse);
        var use = Enum.Parse<ArchiveUse>(expected);
        Assert.Equal(use, Preview(next).Use);
        Assert.Equal(use == ArchiveUse.None, Preview(next).CanPlan);
        Assert.Equal(scenario is "product" or "corrupt" ? use : ArchiveUse.None, Preview(old).Use);
    }
}
