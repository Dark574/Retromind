using System.Text.Json;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData("queued")]
    [InlineData("paused before start")]
    [InlineData("paused after start")]
    [InlineData("interrupted")]
    [InlineData("legacy paused")]
    [InlineData("completed")]
    public async Task OriginalApprovalIsCapturedAtFirstExecutionAndSurvivesRestart(string scenario)
    {
        using var f = new Fixture();
        var path = f.Root.GetPath("queue", "downloads.json");
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A persisted pre-E8.6c job still follows its original first-start policy.
        var legacy = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update, "", false, false, false,
            DownloadState.Queued, StoreGameId: "11", ArchiveTarget: GogArchiveTarget.Capture(f.Settings),
            ArchiveInstallConsent: f.Settings.GogCleanupConsent, AwaitingFirstStart: true);
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([legacy], isPaused: true);
        }
        manager.Start(f.Settings, async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new DownloadOutcome(DownloadState.Queued);
        });
        Guid id;
        try
        {
            var queued = Assert.Single(manager.Snapshot()).Job;
            id = queued.Id;
            Assert.True(queued.AwaitingFirstStart);
            if (scenario is "paused after start" or "interrupted")
            {
                manager.ToggleQueuePause();
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(Assert.Single(manager.Snapshot()).Job.AwaitingFirstStart);
            }
            if (scenario.StartsWith("paused", StringComparison.Ordinal))
                Assert.True(manager.Change(id, DownloadAction.Pause));
        }
        finally { await manager.StopAsync(); manager.Release(); }

        if (scenario is "legacy paused" or "completed")
        {
            // Previous releases persisted neither a start flag nor partial byte counts.
            var stored = ReadQueueJob(path);
            using var store = new DownloadQueueStore(path);
            store.Load();
            store.Save([stored with { AwaitingFirstStart = false, State = scenario == "completed" ?
                DownloadState.Completed : DownloadState.Paused }], isPaused: true);
        }
        var approval = await ApproveParts(f);
        var observed = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Start(f.Settings, (execution, _) =>
        {
            observed.TrySetResult(ReadQueueJob(path));
            return Task.FromResult(new DownloadOutcome(DownloadState.InstallationPending));
        });
        try
        {
            if (scenario == "completed")
            {
                Assert.False(manager.Change(id, DownloadAction.Start));
                Assert.Null(ReadQueueJob(path).OriginalScope);
                Assert.False(observed.Task.IsCompleted);
                return;
            }
            if (scenario.Contains("paused", StringComparison.Ordinal))
                Assert.True(manager.Change(id, DownloadAction.Resume));
            if (manager.IsQueuePaused) manager.ToggleQueuePause();
            var job = await observed.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.False(job.AwaitingFirstStart);
            Assert.Equal(DownloadState.Downloading, job.State);
            if (scenario is "queued" or "paused before start")
                Assert.Equal(Assert.Single(approval.Claims), Assert.Single(job.OriginalScope!.Claims));
            else Assert.Null(job.OriginalScope);
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstArchiveStartBindsLateApprovalsToTheSelectedGameUpdate(bool combined)
    {
        using var f = new Fixture();
        var path = f.Root.GetPath("queue", "downloads.json");
        var revision = new string('B', 64);
        var legacy = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update, revision, false, false, false,
            DownloadState.Queued, StoreGameId: "11", ArchiveTarget: GogArchiveTarget.Capture(f.Settings),
            ArchiveInstallConsent: f.Settings.GogCleanupConsent, AwaitingFirstStart: true);
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save(combined ? [legacy] : [], isPaused: true);
        }
        var plan = new GogArchiveDownload(GogArchiveTarget.Capture(f.Settings), new string('A', 64),
            new("11", "Game 11", null), null, "Game", OriginalVariant.Platform, OriginalVariant.Language!,
            OriginalVariant.Group!, revision, [], GogArchiveDownloadReason.ArchiveOffer);
        var started = new TaskCompletionSource<GogArchiveDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(f.Settings, (work, _) =>
        {
            if (work.Job.ArchiveDownload is { } order) started.SetResult(order);
            return Task.FromResult(new DownloadOutcome(work.Job.ArchiveDownload == null
                ? DownloadState.InstallationPending : DownloadState.Completed));
        });
        try
        {
            Guid? partner = null;
            if (combined)
            {
                partner = manager.Snapshot().Single().Job.Id;
            }
            Assert.Equal(1, manager.EnqueueArchives([plan], combined ? new HashSet<(string, string, string)> { ("game", "11", revision) } : null));
            var approval = await ApproveParts(f);
            manager.ToggleQueuePause();
            var order = await started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.True(order.IsValid);
            Assert.Equal(partner, order.CleanupInstallation);
            Assert.Equal(f.Settings.GogCleanupConsent, order.CleanupConsent);
            Assert.Equal(Assert.Single(approval.Claims), Assert.Single(order.OriginalScope!.Claims));
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReloadingAWaitingOrPausedJobCannotAddNewCleanupConsent(bool archive, bool pauseJob)
    {
        using var f = new Fixture();
        await ApproveParts(f);
        var path = f.Root.GetPath("queue", "downloads.json");
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([], isPaused: true);
        }
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(f.Settings.ProtectExistingInstallers(),
            (_, _) => throw new InvalidOperationException("The queue is paused."));
        Guid id;
        try
        {
            if (archive)
            {
                var plan = new GogArchiveDownload(GogArchiveTarget.Capture(f.Settings), new string('A', 64),
                    new("11", "Game 11", null), null, "Game", OriginalVariant.Platform, OriginalVariant.Language!,
                    OriginalVariant.Group!, new string('B', 64), [], GogArchiveDownloadReason.ArchiveOffer);
                Assert.Equal(1, manager.EnqueueArchives([plan]));
            }
            else
                Assert.True(await manager.EnqueueAsync("game", DownloadStore.Gog, DownloadKind.Update, storeGameId: "11"));
            var job = Assert.Single(manager.Snapshot()).Job;
            id = job.Id;
            Assert.Equal(archive, job.AwaitingFirstStart);
            Assert.Null(job.ArchiveFirstStartConsent);
            if (pauseJob)
                Assert.True(manager.Change(id, DownloadAction.Pause));
        }
        finally { await manager.StopAsync(); manager.Release(); }

        var started = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Start(f.Settings, (work, _) =>
        {
            started.SetResult(work.Job);
            return Task.FromResult(new DownloadOutcome(DownloadState.InstallationPending));
        });
        try
        {
            if (pauseJob)
                Assert.True(manager.Change(id, DownloadAction.Resume));
            manager.ToggleQueuePause();
            var job = await started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.False(job.AwaitingFirstStart);
            Assert.Null(job.ArchiveInstallConsent);
            Assert.Null(job.ArchiveDownload?.CleanupConsent);
            Assert.Null(job.ArchiveDownload?.OriginalScope);
            Assert.Null(job.OriginalScope);
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingInstallationCannotUseAConsentGrantedAfterEnqueue(bool previousConsent)
    {
        using var f = new Fixture();
        await ApproveParts(f);
        var replacement = await f.Publish("11", "replacement", "current bytes");
        var renewed = GogArchiveVolume.Validate(f.Settings).AllowFutureCleanup(f.Settings.ProtectExistingInstallers());
        var job = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update,
            replacement.PackageRevision, false, false, false, DownloadState.InstallationPending,
            PayloadReady: true, StoreGameId: "11", PayloadRevision: replacement.PayloadRevision,
            ArchiveTarget: GogArchiveTarget.Capture(renewed),
            ArchiveInstallConsent: previousConsent ? f.Settings.ConfirmedGogCleanupConsent : null);
        Assert.NotEqual(job.ArchiveInstallConsent, renewed.ConfirmedGogCleanupConsent);
        Assert.Equal(default, GogArchiveManifestStore.CapturePreparedInstallation(renewed, job, []));
        Assert.True(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalExe)));
    }

    [Theory]
    [InlineData("successful")]
    [InlineData("dlc")]
    [InlineData("declined")]
    [InlineData("failed")]
    [InlineData("revoked")]
    [InlineData("revoked before start")]
    [InlineData("revoked during installation")]
    [InlineData("changed group")]
    [InlineData("lost payload")]
    [InlineData("save pending")]
    [InlineData("unavailable approvals")]
    public async Task PreparedInstallationUsesOnlyItsOwnPinnedReplacementAndDurableSuccess(string scenario)
    {
        using var f = new Fixture();
        var parent = scenario == "dlc" ? "22" : null;
        var scope = await ApproveParts(f, parent: parent);
        var set = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings));
        await f.Store.SaveOriginalsAsync(f.Settings, [new(set, GogOriginalDecisionKind.Revoked)]);
        var replacement = await f.Publish("11", "replacement", "current bytes", parent: parent);
        var path = f.Root.GetPath("queue", "downloads.json");
        // An already prepared job may capture a separate original approval under its existing consent.
        var job = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update,
            replacement.PackageRevision, false, false, false, DownloadState.InstallationPending,
            PayloadReady: true, StoreGameId: "11", PayloadRevision: replacement.PayloadRevision,
            ArchiveTarget: GogArchiveTarget.Capture(f.Settings), ArchiveInstallConsent: f.Settings.GogCleanupConsent);
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([job], isPaused: true);
        }
        set = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings));
        if (scenario != "revoked before start")
            await f.Store.SaveOriginalsAsync(f.Settings, [new(set, GogOriginalDecisionKind.Approved, OriginalVariant)]);
        DownloadJob captured;
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Start(f.Settings, async (_, ct) =>
        {
            reached.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new DownloadOutcome(DownloadState.Queued);
        });
        try
        {
            Assert.True(manager.Change(job.Id, DownloadAction.Install));
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            captured = ReadQueueJob(path);
            Assert.Equal(scenario != "revoked before start", captured.PreparedOriginals != null);
            Assert.Equal(f.Settings.GogCleanupConsent, captured.ArchiveInstallConsent);
            if (captured.PreparedOriginals is { } prepared)
            {
                Assert.Equal(replacement.GenerationId, prepared.Generation);
                Assert.NotEqual(scope.Claims[0].Revision, prepared.Scope.Claims.Single().Revision);
            }
        }
        finally { await manager.StopAsync(); manager.Release(); }
        if (scenario == "revoked")
        {
            set = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings));
            await f.Store.SaveOriginalsAsync(f.Settings, [new(set, GogOriginalDecisionKind.Revoked)]);
        }
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = f.Root.GetPath("Archive/Game/" + OriginalExe);
        var installed = new InstalledGameVersion(job.ItemId, job.Store, "11", replacement.PackageRevision, "windows",
            Receipt: new(Guid.NewGuid().ToString("N"), replacement.PackageRevision, new string('A', 64)),
            PreparedOriginalOperation: captured.PreparedOriginals?.Scope.Operation);
        manager.Start(f.Settings, async (work, _) =>
        {
            Assert.Equal(captured.PreparedOriginals?.Scope.Operation, work.Job.PreparedOriginals?.Scope.Operation);
            Assert.True(work.Job.InstallRequested && work.BeginInstallation());
            Assert.True(File.Exists(original));
            if (scenario == "revoked during installation")
            {
                var current = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings));
                await f.Store.SaveOriginalsAsync(f.Settings, [new(current, GogOriginalDecisionKind.Revoked)]);
            }
            var outcome = scenario switch
            {
                "declined" => new DownloadOutcome(DownloadState.InstallationPending, PayloadReady: true),
                "failed" => new DownloadOutcome(DownloadState.RepairRequired, DownloadReason.InstallInterrupted),
                "lost payload" => new DownloadOutcome(DownloadState.Queued, RedownloadRequired: true),
                "changed group" => new DownloadOutcome(DownloadState.Completed, Installation: installed with { PreparedOriginalOperation = null }),
                _ => new DownloadOutcome(DownloadState.Completed, scenario == "save pending" ? DownloadReason.SavePending :
                    DownloadReason.None, PayloadReady: true, Installation: installed)
            };
            ran.SetResult();
            return outcome;
        });
        DownloadJob finished;
        try
        {
            await ran.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await manager.StopAsync();
            finished = ReadQueueJob(path);
            Assert.True(DownloadQueueStore.IsValid(finished));
            if (scenario == "save pending")
            {
                await f.Store.RunCleanupAsync(f.Settings, [finished], () => true);
                Assert.True(File.Exists(original));
                manager.SetPublishedInstallations([installed]);
                finished = ReadQueueJob(path);
            }
        }
        finally { await manager.StopAsync(); manager.Release(); }
        if (scenario == "unavailable approvals")
        {
            var file = Path.Combine(f.Archive, GogArchiveManifestStore.OriginalsFile);
            var held = f.Root.GetPath("decisions");
            File.Move(file, held);
            var deferred = await f.Store.RunCompletionCleanupAsync(f.Settings, [finished], [], () => true);
            Assert.Empty(deferred.Jobs);
            Assert.True(File.Exists(original));
            File.Move(held, file);
            var confirmed = await f.Store.RunCompletionCleanupAsync(f.Settings, [finished], [], () => true);
            Assert.Equal(finished, Assert.Single(confirmed.Jobs));
        }
        else
            await f.Store.RunCleanupAsync(f.Settings, [finished], () => true);
        var eligible = scenario is "successful" or "dlc" or "save pending" or "unavailable approvals";
        Assert.Equal(!eligible, File.Exists(original));
        Assert.Equal(!eligible, File.Exists(f.Root.GetPath("Archive/Game/" + OriginalBin)));
        Assert.True(File.Exists(f.PartPath(replacement)));
        var receipt = Assert.Single((await f.Store.LoadOverviewAsync(f.Settings)).Receipts);
        Assert.Equal(eligible ? 1 : 0, receipt.OriginalPublications().Count());
        if (eligible)
        {
            var proof = Assert.Single(receipt.PreparedPublications);
            Assert.Equal(captured.PreparedOriginals!.Scope.Operation, proof.Operation);
            Assert.All(proof.Originals.Single().Progress!.Steps, step => Assert.Equal(GogArchiveCleanupStepState.Removed, step.State));
            Assert.Null(receipt.CleanupConsent);
            Assert.Null(receipt.InstallCleanup);
        }
    }

    [Fact]
    public async Task LateOriginalScopeCannotAuthorizeAnEarlierManagedGeneration()
    {
        using var f = new Fixture();
        var scope = (await ApproveParts(f)) with { OriginalsOnly = true };
        var earlier = await f.Publish("11", "1.0", "previous managed installer");
        var replacement = await f.Publish("11", "2.0", "verified replacement", [earlier], originalOrder: scope);
        var job = ArchiveProof(f, replacement, scope, earlier);
        Assert.True(replacement.OriginalPublication!.OriginalsOnly);
        Assert.Single(replacement.Replaces);
        await f.Store.RunCleanupAsync(f.Settings, [job], () => true);
        Assert.False(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalExe)));
        Assert.True(File.Exists(f.PartPath(earlier)));
        Assert.True(File.Exists(f.PartPath(replacement)));
    }

    [Fact]
    public async Task PreparedInstallationAndCombinedArchiveOrderShareOneReplacementCheck()
    {
        using var f = new Fixture();
        await ApproveParts(f, twice: true);
        var later = (await f.Store.ReadOriginalsAsync(f.Settings)).Single(s => s.Key.Installer.FileName != OriginalExe);
        await f.Store.SaveOriginalsAsync(f.Settings, [new(later, GogOriginalDecisionKind.Revoked)]);
        var plan = GogArchiveManifestStore.CaptureOriginalScope(f.Settings, Guid.NewGuid(), ["11"])!;
        Assert.Single(plan.Claims);
        var order = plan with { Operation = Guid.NewGuid() };
        var receipt = await f.Publish("11", "new", "replacement", originalOrder: order, combinedInstallation: plan.Operation);
        var archiveJob = ArchiveProof(f, receipt, order);
        var installJob = Installed(f, receipt, plan, "11") with { PayloadReady = true, PayloadRevision = receipt.PayloadRevision };
        later = (await f.Store.ReadOriginalsAsync(f.Settings)).Single(s => s.Key == later.Key);
        await f.Store.SaveOriginalsAsync(f.Settings, [new(later, GogOriginalDecisionKind.Approved, OriginalVariant)]);
        var prepared = GogArchiveManifestStore.CapturePreparedInstallation(f.Settings, installJob with { State = DownloadState.InstallationPending }, []).Base!;
        Assert.Equal(2, prepared.Scope.Claims.Length);
        installJob = installJob with { PreparedOriginals = prepared.Confirm(new(installJob.ItemId, installJob.Store, "11",
            receipt.PackageRevision, "windows", Receipt: new(Guid.NewGuid().ToString("N"), receipt.PackageRevision, new string('A', 64)),
            PreparedOriginalOperation: prepared.Scope.Operation)) };
        Assert.True(DownloadQueueStore.IsValid(installJob));
        var reads = new List<string>();
        var store = new GogArchiveManifestStore((eventId, file) =>
        {
            if (eventId == GogArchiveManifestCheckpoint.CleanupFileChecked) reads.Add(file);
        });
        await store.RunCleanupAsync(f.Settings, [archiveJob], () => true);
        Assert.Empty(reads);
        await store.RunCleanupAsync(f.Settings, [archiveJob, installJob], () => true);
        var saved = Assert.Single((await store.LoadOverviewAsync(f.Settings)).Receipts);
        var batches = saved.OriginalPublications().ToArray();
        Assert.Equal(2, batches.Length);
        Assert.All(batches, batch => Assert.All(Assert.Single(batch.Originals).Progress!.Steps,
            step => Assert.Equal(GogArchiveCleanupStepState.Removed, step.State)));
        Assert.NotEqual(batches[0].Originals[0].Revision, batches[1].Originals[0].Revision);
        Assert.False(File.Exists(f.Root.GetPath("Archive/Game/" + OriginalExe)));
        Assert.False(File.Exists(f.Root.GetPath("Archive/Game/" + later.Key.Installer.FileName)));
        Assert.True(File.Exists(f.PartPath(saved)));
        Assert.Equal(6, reads.Count);
        Assert.Equal(6, reads.Distinct().Count());
        await store.RunCleanupAsync(f.Settings, [archiveJob, installJob], () => true);
        Assert.Equal(6, reads.Count);
    }

    [Fact]
    public async Task ArchiveDetailsSuggestVerifiedRealRtcwReplacementWithoutAssumingItsOriginalVariant()
    {
        const string product = "1598952307";
        const string primary = "setup_realrtcw_5.44c-1.5ee_(64bit)_(95148).exe";
        const string part = "setup_realrtcw_5.44c-1.5ee_(64bit)_(95148)-1.bin";
        using var f = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var old = f.Root.CreateFile("Archive/Game/" + primary, "original exe");
        var bin = f.Root.CreateFile("Archive/Game/" + part, "original bin");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings,
            await f.Store.LoadAsync(f.Settings), new(product, "RealRTCW", "Game",
                InstallerSets: [new("Game", primary)]))).Status);
        var current = await f.Publish(product, "5.44c+december_ee_updates", "provider-confirmed replacement");
        string? confirmation = null;
        var accept = false;
        using var model = new Retromind.ViewModels.GogArchiveInventoryViewModel(api.Inventory, () => f.Settings,
            () => Task.FromResult<string?>(null), prompt => { confirmation = prompt; return Task.FromResult(accept); }, f.Store);
        using (var monitor = new GogArchiveManifestTests.OpenMonitor([old, bin, f.PartPath(current)]))
        {
            await model.LoadAssignments.ExecuteAsync(null);
            model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Name == primary);
            var selected = Assert.IsType<Retromind.ViewModels.GogArchiveInventoryViewModel.OriginalApprovalRow>(model.SelectedOriginalApproval);
            Assert.Null(selected.Set.ProvenVariant);
            Assert.True(selected.HasVerifiedReplacement);
            Assert.Equal(current.GenerationId, selected.Replacement!.GenerationId);
            Assert.Contains("5.44c+december_ee_updates", selected.ReplacementLabel);
            Assert.True(model.CanApproveOriginal);
            await model.ApproveOriginal.ExecuteAsync(null);
            Assert.Contains(primary, confirmation);
            Assert.Contains(part, confirmation);
            Assert.Contains(selected.RestrictionLabel, confirmation);
            Assert.Null(Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings)).Decision);
            Assert.False(monitor.HasActivity());
        }

        accept = true;
        await model.ApproveOriginal.ExecuteAsync(null);
        var approved = Assert.Single(await f.Store.ReadOriginalsAsync(f.Settings));
        Assert.True(approved.Approved);
        Assert.Equal(current.Platform, approved.Decision!.Variant!.Platform);
        Assert.Null(approved.Decision.Variant.Language);
        Assert.Null(approved.Decision.Variant.Group);
        Assert.True(File.Exists(old));
        Assert.True(File.Exists(bin));
        Assert.True(File.Exists(f.PartPath(current)));
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task ArchiveOverviewKeepsDlcAndOriginalSelectionAcrossApprovalRevocationAndCleanup()
    {
        using var f = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var scope = await ApproveParts(f, parent: "22", twice: true);
        var baseFile = f.Root.CreateFile("Archive/Game/setup_game_22_1.1.exe", "base installer");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await f.Store.SaveAsync(f.Settings, await f.Store.LoadAsync(f.Settings),
            new("22", "Game 22", "Game", InstallerSets: [new("Game", Path.GetFileName(baseFile))]))).Status);
        var receipt = await f.Publish("11", "replacement", "new", parent: "22", originalOrder: scope);
        var old = f.Root.GetPath("Archive/Game/" + OriginalExe);
        var other = f.Root.GetPath("Archive/Game/setup_game_11_1.2.exe");
        string? retry = null;
        string? confirmation = null;
        using var model = new Retromind.ViewModels.GogArchiveInventoryViewModel(api.Inventory, () => f.Settings,
            () => Task.FromResult<string?>(null), prompt => { confirmation = prompt; return Task.FromResult(true); }, f.Store,
            runCleanup: (settings, target, approvals, ct) =>
            {
                retry = target;
                return f.Store.RunCleanupAsync(settings, [ArchiveProof(f, receipt, scope)], () => true, target, approvals, ct);
            });
        using (var monitor = new GogArchiveManifestTests.OpenMonitor([baseFile, old, other, f.PartPath(receipt)]))
        {
            await model.LoadAssignments.ExecuteAsync(null);
            var parent = Assert.Single(model.ArchiveRows);
            model.ToggleDlcGroup.Execute(parent);
            model.SelectedArchiveRow = model.ArchiveRows.Single(row => row.Product.Id == "11");
            model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Name == OriginalExe);
            Assert.True(model.CanRevokeOriginal);
            Assert.True(model.CanRetryCleanup);
            Assert.False(model.CanApproveOriginal);
            Assert.False(monitor.HasActivity());
        }

        // Revoke only the other set in the same folder and refresh the view.
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Name == Path.GetFileName(other));
        await model.RevokeOriginal.ExecuteAsync(null);
        await model.LoadAssignments.ExecutionTask!;
        Assert.Equal(Path.GetFileName(other), model.SelectedOverviewGeneration?.Name);
        Assert.True(model.CanApproveOriginal);
        Assert.False(model.CanRetryCleanup);
        Assert.Equal("11", model.SelectedArchiveRow?.Product.Id);
        Assert.Equal(2, model.ArchiveRows.Count);
        await model.ApproveOriginal.ExecuteAsync(null);
        Assert.Contains(Path.GetFileName(other), confirmation);
        Assert.DoesNotContain(OriginalExe, confirmation);
        Assert.True(model.SelectedOriginalApproval!.Set.Approved);
        await model.LoadAssignments.ExecutionTask!;

        model.TitleSearch = "Game 11";
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Name == OriginalExe);
        var expected = model.SelectedOverviewGeneration.Original!.Decision!.Revision;
        await model.RetryCleanup.ExecuteAsync(null);
        await WaitForArchiveRefresh(model);
        Assert.Equal(expected.ToString("N"), retry);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(baseFile));
        Assert.True(File.Exists(f.PartPath(receipt)));
        Assert.Equal("Game 11", model.TitleSearch);
        Assert.Equal(receipt.GenerationId, model.SelectedOverviewGeneration?.Receipt?.GenerationId);
        Assert.DoesNotContain(model.SelectedInstallerSets, row => row.Name == OriginalExe);
        Assert.False(model.CanRetryCleanup);
        Assert.False(model.CanRevokeOriginal);
        var stored = await f.Store.PreviewReviewedCleanupAsync(f.Settings, default);
        var cleaned = Assert.Single(stored.Originals, row => row.File == OriginalExe);
        Assert.Equal("Cleaned", cleaned.State);
        Assert.Equal(2, cleaned.Progress!.Steps.Length);
        Assert.Contains(cleaned.Key!, stored.RemovedOriginals);
        Assert.DoesNotContain(f.Store.CheckLocalInventory(f.Settings, default).Findings, row =>
            row.Kind == GogArchiveLocalFindingKind.MissingInstaller && row.Path.EndsWith(OriginalExe, StringComparison.Ordinal));
        var pending = await api.Inventory.FindPendingVerificationAsync(f.Store, f.Settings, stored.Overview.Manifest, "11", default);
        Assert.DoesNotContain(pending.Sets, reference => reference.FileName == OriginalExe);

        f.Root.CreateFile("Archive/Game/" + OriginalExe, "a different file at the old name");
        await model.LoadAssignments.ExecuteAsync(null);
        model.SelectedOverviewGeneration = model.SelectedInstallerSets.Single(row => row.Name == OriginalExe);
        Assert.True(model.SelectedOverviewGeneration.HasCompletedRemoval);
        Assert.False(model.CanRevokeOriginal);
        Assert.False(model.RemoveReviewedInstaller.CanExecute(null));
        await f.Store.RunCleanupAsync(f.Settings, [ArchiveProof(f, receipt, scope)], () => true);
        Assert.True(File.Exists(old));
        Assert.Empty(api.RequestPaths);
    }

    private static DownloadJob ReadQueueJob(string path) => Assert.Single(
        JsonSerializer.Deserialize<DownloadQueueStore.QueueState>(File.ReadAllBytes(path))!.Jobs);
}
