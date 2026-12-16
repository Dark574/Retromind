using System.Net;
using System.Text;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogInstallServiceDownloadIntegrityTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedInstallationRetainsAnotherJobsPreparedInstaller(bool olderInstalls)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var downloads = 0;
        using var client = QueueOwnershipFixture(() => downloads++);
        var installer = await CreateAuthenticatedServiceAsync(client);
        var queuePath = root.GetPath("queue", "queue.json");
        var one = CrashJob(Guid.NewGuid()) with { ItemId = "one" };
        var two = CrashJob(Guid.NewGuid()) with { ItemId = "two" };
        using (var state = new DownloadQueueStore(queuePath))
        {
            _ = state.Load();
            state.Save([one, two]);
        }
        var result1 = await new GogQueuedDownloadService(installer).DownloadAsync(
            new(one, new DownloadSettings { KeepGogInstallers = olderInstalls }, false, _ => { }, () => false),
            "123", GogInstallPlatform.Linux, null, null, default);
        Assert.Equal(DownloadState.InstallationPending, result1.State);
        var result2 = await RunCrashJob(installer, two, _ => { }, default);
        Assert.Equal(DownloadState.InstallationPending, result2.State);
        Assert.Equal(result1.PayloadRevision, result2.PayloadRevision);
        one = Complete(one, result1);
        two = Complete(two, result2);
        using (var state = new DownloadQueueStore(queuePath))
        {
            Assert.Equal(2, state.Load().Jobs.Count);
            state.Save([one, two]);
        }
        DownloadJob consumer;
        DownloadJob owner;
        using (var state = new DownloadQueueStore(queuePath))
        {
            var persisted = state.Load().Jobs;
            (consumer, owner) = olderInstalls ? (persisted[0], persisted[1]) : (persisted[1], persisted[0]);
        }
        var package = Assert.IsType<GogInstallerPackage>(await installer.ResolveInstallerPackageAsync("123", GogInstallPlatform.Linux));
        var staging = GogInstallerArchive.GetKnownStagingDirectory(owner)!;
        using (var dir = new LinuxFileSystemHelper.DirectoryHandle(staging, StoreDirectoryDeletionHelper.CaptureDirectory(staging).Entry))
            Assert.Equal(owner.Id, GogStagingEvidence.Read(dir)!.Value.Evidence.QueueJobId);
        var fingerprint = LinuxFileSystemHelper.ReadEntryIdentity(Path.Combine(staging, "setup.sh"));
        Assert.NotNull(fingerprint);
        var result = await InstallOwnedQueueFixture(root, installer, package, consumer);
        Assert.True(result.Success, result.ErrorMessage);
        var release = await installer.DeleteInstalledQueuedStagingAsync(package, result.QueuedStagingEvidenceId,
            consumer.Id, consumer.GogRecoveryAttempt);
        var remaining = LinuxFileSystemHelper.ReadEntryIdentity(Path.Combine(staging, "setup.sh"));
        Assert.Equal(GogStagingCleanupStatus.Protected, release.Status);
        Assert.Equal(fingerprint, remaining);
        Assert.Null(result.QueuedStagingRelease);
        Assert.Equal(olderInstalls ? 2 : 1, downloads);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    public async Task OwnerReleaseSurvivesRestartAndKeepsTheInstallerUntilTheOtherJobFinishes(
        bool archiveOnly, bool replaceArchive, bool cancelConsumer, bool failQueueSync)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var downloads = 0;
        using var client = QueueOwnershipFixture(() => downloads++);
        var installer = await CreateAuthenticatedServiceAsync(client);
        var queued = new GogQueuedDownloadService(installer);
        var one = CrashJob(Guid.NewGuid()) with { ItemId = "owner" };
        var two = CrashJob(Guid.NewGuid()) with { ItemId = "consumer" };
        one = Complete(one, await RunCrashJob(installer, one, _ => { }, default));
        two = Complete(two, await RunCrashJob(installer, two, _ => { }, default));
        Assert.Equal(1, downloads);
        var package = Assert.IsType<GogInstallerPackage>(await installer.ResolveInstallerPackageAsync("123", GogInstallPlatform.Linux));
        var path = Path.Combine(GogInstallerArchive.GetKnownStagingDirectory(one)!, "setup.sh");
        var original = LinuxFileSystemHelper.ReadEntryIdentity(path);
        Assert.NotNull(original);
        if (archiveOnly)
            one = one with { Kind = DownloadKind.OfflineInstaller, State = DownloadState.Queued };
        var queuePath = root.GetPath("queue", "queue.json");
        using (var state = new DownloadQueueStore(queuePath))
        {
            _ = state.Load();
            state.Save([one, two]);
        }

        var manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System);
        try
        {
            Start(manager);
            if (!archiveOnly)
                Assert.True(manager.RequestInstallation(one.Id));
            await WaitForQueue(manager, () => manager.Snapshot().Any(entry =>
                entry.Job.Id == one.Id && entry.Job.State == DownloadState.Completed));
            Assert.Equal(original, LinuxFileSystemHelper.ReadEntryIdentity(path));
            Assert.True(manager.Change(one.Id, DownloadAction.Remove));
        }
        finally { await manager.StopAsync(); manager.Release(); }

        using (var persisted = new DownloadQueueStore(queuePath))
        {
            var state = persisted.Load();
            Assert.Equal(two.Id, Assert.Single(state.Jobs).Id);
            var pending = Assert.Single(state.PendingGogStaging!);
            Assert.Equal(one.Id, pending.JobId);
            Assert.Equal(archiveOnly, pending.Archive != null);
        }

        if (replaceArchive)
        {
            var archived = Assert.Single(Directory.EnumerateFiles(GogInstallerArchive.DefaultRoot, "setup.sh", SearchOption.AllDirectories));
            await File.AppendAllTextAsync(archived, "\n# changed");
        }
        installer = await CreateAuthenticatedServiceAsync(client);
        queued = new GogQueuedDownloadService(installer);
        var failNextQueueSync = false;
        manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System, checkpoint =>
        {
            if (failNextQueueSync && checkpoint == DownloadQueueCheckpoint.BeforeDirectorySync)
                throw new IOException("Unconfirmed last reference change");
        });
        try
        {
            Start(manager);
            Assert.Equal(original, LinuxFileSystemHelper.ReadEntryIdentity(path));
            failNextQueueSync = failQueueSync;
            var changed = manager.Change(two.Id, cancelConsumer ? DownloadAction.Cancel : DownloadAction.Install);
            Assert.Equal(!failQueueSync, changed);
            if (failQueueSync)
            {
                Assert.True(manager.PersistenceFailed);
                Assert.Equal(original, LinuxFileSystemHelper.ReadEntryIdentity(path));
            }
            else
            {
                await WaitForQueue(manager, () => Assert.Single(manager.Snapshot()).Job.State ==
                    (cancelConsumer ? DownloadState.Cancelled : DownloadState.Completed));
                if (cancelConsumer)
                    Assert.True(manager.Change(two.Id, DownloadAction.Remove));
            }
        }
        finally { await manager.StopAsync(); manager.Release(); }

        // A stop can race the idle cleanup after the consumer's persisted completion.
        // A second reload must release the same proof (or keep it when the archive changed).
        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System);
        try
        {
            bool pending;
            using (var persisted = new DownloadQueueStore(queuePath))
                pending = persisted.Load().PendingGogStaging?.Count > 0;
            manager.Start(new DownloadSettings(), Execute, gogStagingTransfer: async release =>
            {
                await installer.WithInstallerTransferAsync(release);
                acknowledged.TrySetResult();
            });
            if (pending)
                await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(replaceArchive, File.Exists(path));
            Assert.Equal(1, downloads);
        }
        finally { await manager.StopAsync(); manager.Release(); }

        void Start(DownloadManagerService instance) =>
            instance.Start(new DownloadSettings(), Execute, gogStagingTransfer: installer.WithInstallerTransferAsync);

        async Task<DownloadOutcome> Execute(DownloadExecution execution, CancellationToken token)
        {
            if (execution.Job.Kind == DownloadKind.OfflineInstaller)
                return await queued.DownloadAsync(execution, "123", GogInstallPlatform.Linux, null, null, token);
            Assert.True(execution.BeginInstallation());
            var installed = await InstallOwnedQueueFixture(root, installer, package, execution.Job);
            Assert.True(installed.Success, installed.ErrorMessage);
            return new(DownloadState.Completed, PayloadReady: true, GogStagingRelease: installed.QueuedStagingRelease);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task MatchingEvidenceRequiresItsQueueOwnerAndExactAttempt(int attempt)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var client = QueueOwnershipFixture();
        var installer = await CreateAuthenticatedServiceAsync(client);
        var package = Assert.IsType<GogInstallerPackage>(await installer.ResolveInstallerPackageAsync("123", GogInstallPlatform.Linux));
        var job = Guid.NewGuid();
        var path = GogInstallerArchive.GetStagingDirectory(package, job, attempt);
        var downloaded = await installer.DownloadInstallerPackageAsync(package, path, null, null, null, default, queueJobId: job);
        var proof = Assert.IsType<Guid>(downloaded.StagingEvidenceId);
        Assert.Null(GogStagingEvidence.ReadId(path, package));
        Assert.Equal(GogStagingCleanupStatus.Protected, GogStagingCleanup.RemoveDirectory(path, package, proof).Status);
        Assert.Equal(GogStagingCleanupStatus.Protected,
            GogStagingCleanup.RemoveDirectory(path, package, proof, queueJobId: Guid.NewGuid()).Status);
        Assert.Equal(GogStagingCleanupStatus.Missing,
            (await installer.DeleteInstalledQueuedStagingAsync(package, proof, job, attempt + 1)).Status);
        Assert.True(File.Exists(downloaded.EntryFilePath));
        Assert.Equal(GogStagingCleanupStatus.Removed,
            (await installer.DeleteInstalledQueuedStagingAsync(package, proof, job, attempt)).Status);
    }

    [Fact]
    public async Task DirectInstallationReusesQueueBytesAndOnlyReleasesItsOwnWorkingCopy()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var downloads = 0;
        using var client = QueueOwnershipFixture(() => downloads++);
        var installer = await CreateAuthenticatedServiceAsync(client);
        var job = CrashJob(Guid.NewGuid()) with { ItemId = "queued" };
        var ready = Complete(job, await RunCrashJob(installer, job, _ => { }, default));
        var package = Assert.IsType<GogInstallerPackage>(await installer.ResolveInstallerPackageAsync("123", GogInstallPlatform.Linux));
        var result = await InstallOwnedQueueFixture(root, installer, package, ready with { ItemId = "direct" }, fromQueue: false);
        Assert.Null(result.QueuedStagingRelease);
        Assert.Equal(GogStagingCleanupStatus.Removed, Assert.IsType<GogInstallerStagingUse>(result.StagingUse).Release().Status);
        Assert.True(File.Exists(Path.Combine(GogInstallerArchive.GetKnownStagingDirectory(ready)!, "setup.sh")));
        Assert.Equal(1, downloads);
    }

    private static HttpClient QueueOwnershipFixture(Action? downloaded = null)
    {
        var bytes = Encoding.UTF8.GetBytes("#!/bin/sh\nwhile [ $# -gt 1 ] && [ \"$1\" != --destination ]; do shift; done\nprintf game > \"$2/game.x86_64\"\n");
        return new(new StubHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/token" => TokenResponse(),
            "/products/123" => JsonResponse("""{"downloads":{"installers":[{"os":"linux","language":"en","version":"1.0","files":[{"downlink":"https://api.gog.com/link/setup.sh"}]}]}}"""),
            "/link/setup.sh" => JsonResponse("""{"downlink":"https://cdn.gog.test/setup.sh","checksum":"https://cdn.gog.test/checksum.xml"}"""),
            "/checksum.xml" => ChecksumResponse(bytes),
            "/setup.sh" => Download(),
            var unknown => throw new InvalidOperationException(unknown)
        }));

        HttpResponseMessage Download()
        {
            downloaded?.Invoke();
            return BytesResponse(bytes, HttpStatusCode.OK);
        }
    }

    private static async Task<GogInstallerWorkflowResult> InstallOwnedQueueFixture(TemporaryDirectory root, GogInstallService installer,
        GogInstallerPackage package, DownloadJob job, bool fromQueue = true)
    {
        var library = root.CreateDirectory("Library");
        var game = root.CreateDirectory("Library", job.ItemId);
        var workflow = new GogInstallerWorkflowService(installer, new GogInstallerExecutionService(new GogInstallerProcessService(), library),
            new ProtonPrefixRelocationService(library, new AppSettings()), root.GetPath("logs"));
        var result = await workflow.RunAsync(new GogInstallerWorkflowRequest(new MediaItem("Fixture"), "123", game, GogInstallPlatform.Linux,
            package, root.GetPath("Library", job.ItemId, ".retromind-gog-installers", "fixture"), GogWindowsInstallerPreference.AutoPrefer64,
            false, false, false, false, true, RequireCachedPayload: fromQueue, PreparedPayloadRevision: fromQueue ? job.PayloadRevision : null,
            QueuedJob: fromQueue ? job.Id : null, QueuedRecoveryAttempt: fromQueue ? job.GogRecoveryAttempt : 0), _ => { });
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("game", await File.ReadAllTextAsync(Path.Combine(game, "game.x86_64")));
        return result;
    }

    private static DownloadJob Complete(DownloadJob job, DownloadOutcome outcome) => job with { State = outcome.State,
        PayloadReady = outcome.PayloadReady, PayloadRevision = outcome.PayloadRevision, Revision = outcome.ResolvedRevision!,
        GogRecoveryAttempt = outcome.GogRecoveryAttempt ?? 0 };

    private static async Task WaitForQueue(DownloadManagerService manager, Func<bool> matches)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Changed += Changed;
        try
        {
            Changed();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { manager.Changed -= Changed; }

        void Changed()
        {
            if (matches()) completed.TrySetResult();
        }
    }

}
