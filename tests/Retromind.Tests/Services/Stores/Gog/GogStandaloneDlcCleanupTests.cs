using Retromind.Services;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Fact]
    public async Task StandaloneDlcBlocksReviewedRemovalUntilTheInstallationResultIsSaved()
    {
        using var fixture = new Fixture(enableCleanup: false);
        const string script = "#!/bin/sh\nexit 0\n";
        var old = await fixture.Publish("12", "1.0", script, platform: GogInstallPlatform.Linux,
            parent: "11", legacyLayout: true);
        var replacement = await fixture.Publish("12", "2.0", script + "# new\n", [old], GogInstallPlatform.Linux,
            parent: "11", withCleanupConsent: false);
        var path = fixture.Root.GetPath("queue", "queue.json");
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        var store = new GogArchiveManifestStore(installerDirectoryInUse: manager.IsGogArchiveSourceInUse);
        var (preview, checkedProof) = await CheckPair(store, fixture.Settings, old);
        using var removal = checkedProof;
        var part = GogArchiveManifestStore.CaptureLocalArchiveComponent(old, "Add-on", "1.0");
        var scope = StoreInstallationReceipt.Hash("test library");
        var directory = "Library/Games/Game";
        var target = new GogArchiveInstallTarget("games", directory, true, directory, scope, true, scope, ParentLanguage: "en");
        var plan = new GogPreparedInstallPlan(3, part with
        {
            ArchiveCompatibilityApproval = GogArchiveDlcChoice.StandaloneBinding(part, scope)
        }, Scope: scope, Target: StoreInstallationReceipt.Hash(directory), Local: target);
        var receipt = new StoreInstallationReceipt(Guid.NewGuid().ToString("N"), part.Revision, plan.Target!);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            manager.Start(fixture.Settings, async (execution, ct) =>
            {
                var checkpoint = execution.CheckpointGogComponent!;
                if (execution.Job.GogPlan!.Decision == GogInstallDecision.Save)
                {
                    Assert.True(execution.BeginInstallation());
                    Assert.True(checkpoint(part.Product, GogInstallComponentState.Applied, receipt));
                    return new(DownloadState.Completed, PayloadReady: true);
                }

                using var sources = await store.OpenLocalArchiveFamilyAsync(fixture.Settings, plan, plan.Components.ToArray(), ct);
                Assert.True(execution.BeginInstallation());
                Assert.True(checkpoint(part.Product, GogInstallComponentState.Started, attempt: new(receipt.Token, scope)));
                running.TrySetResult();
                await finish.Task.WaitAsync(ct);
                Assert.True(checkpoint(part.Product, GogInstallComponentState.AppliedPendingSave, receipt));
                return new(DownloadState.RepairRequired, DownloadReason.SavePending, PayloadReady: true);
            });
            var id = Guid.NewGuid();
            var key = new ArchivePackageKey(DownloadStore.Gog, old.ArchiveId, "12", old.GenerationId);
            using (var reserved = manager.ReserveRemoval(key))
            {
                Assert.NotNull(reserved);
                Assert.Null(manager.ReserveRemoval(key));
                Assert.False(manager.EnqueueLocalArchiveInstallation(id, "installed", plan, GogArchiveTarget.Capture(fixture.Settings)));
            }
            Assert.True(manager.EnqueueLocalArchiveInstallation(id, "installed", plan, GogArchiveTarget.Capture(fixture.Settings)));
            await running.Task.WaitAsync(deadline.Token);
            var index = new GogArchiveManifestStore.RemovalIndex(preview);
            ArchiveRemovalPlan Preview() => index.Prepare(fixture.Settings, "12", old.GenerationId, manager.GetArchiveUse);
            Assert.Equal(ArchiveUse.Installation, Preview().Use);
            Assert.Null(manager.ReserveRemoval(Preview().Key));
            Assert.Equal(GogArchiveCleanupRun.Busy,
                (await store.RemoveCheckedGenerationAsync(fixture.Settings, preview, removal, () => true, deadline.Token)).Status);

            finish.TrySetResult();
            await WaitForAsync(DownloadState.RepairRequired);
            Assert.Equal(DownloadReason.SavePending, manager.Snapshot().Single().Job.Reason);
            var queueBytes = File.ReadAllBytes(path);
            Assert.Equal(ArchiveUse.SavePending, Preview().Use);
            Assert.Null(manager.ReserveRemoval(Preview().Key));
            Assert.Equal(queueBytes, File.ReadAllBytes(path));
            Assert.True(manager.IsGogArchiveSourceInUse(part.Archive!.Archive, part.Archive.Directory));
            Assert.Equal(GogArchiveCleanupRun.Protected,
                (await store.RemoveCheckedGenerationAsync(fixture.Settings, preview, removal, () => true, deadline.Token)).Status);
            Assert.All(PartPaths(fixture, old), file => Assert.True(File.Exists(file)));

            Assert.True(manager.DecideGogRecovery(id, GogInstallDecision.Save));
            await WaitForAsync(DownloadState.Completed);
            Assert.False(manager.IsGogArchiveSourceInUse(part.Archive.Archive, part.Archive.Directory));
            Assert.Null(manager.Snapshot().Single().Job.ArchiveInstallAuthorization);
            Assert.Equal(ArchiveRemovalBlock.None, Preview().Block);
            Assert.All(PartPaths(fixture, old), file => Assert.True(File.Exists(file)));
            Assert.Equal(GogArchiveCleanupRun.Finished,
                (await store.RemoveCheckedGenerationAsync(fixture.Settings, preview, removal, () => true, deadline.Token)).Status);
            Assert.All(PartPaths(fixture, old), file => Assert.False(File.Exists(file)));
            Assert.All(PartPaths(fixture, replacement), file => Assert.True(File.Exists(file)));
        }
        finally
        {
            finish.TrySetResult();
            await manager.StopAsync();
            manager.Release();
        }

        async Task WaitForAsync(DownloadState state)
        {
            while (manager.Snapshot().Single().Job.State != state)
                await Task.Delay(20, deadline.Token);
        }
    }
}
