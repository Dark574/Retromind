using System.Net;
using System.Diagnostics;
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

    [Theory]
    [InlineData("Rogue Trader", "1.7.2.2442", 9, true, true)]
    [InlineData("Odd Realm", "1.2.3", 1, true, false)]
    [InlineData("Core Keeper", "1.3.1.3-35bc", 1, true, false)]
    [InlineData("Two parts", "1", 2, true, true)]
    [InlineData("Single installer", "1", 1, true, false)]
    [InlineData("Four parts", "1", 4, true, true)]
    [InlineData("Small installer A", "1", 1, false, false)]
    [InlineData("Small installer B", "1", 1, false, false)]
    public async Task DurableReleaseResumesAfterAnInterruptedRemoval(string title, string version, int count, bool reserved, bool windows)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (package, http) = CreateStagingPackage(title, version, count, windows);
        using (http)
        {
            var installer = CreateService(http);
            var settings = new DownloadSettings();
            var owner = Guid.NewGuid();
            var stage = GogInstallerArchive.GetStagingDirectory(package, owner);
            var downloaded = await installer.DownloadInstallerPackageAsync(package, stage, null, null, null, default,
                protectArchiveStaging: reserved, queueJobId: owner);
            Assert.Equal(reserved, GogInstallerPayload.HasArchiveRetry(stage));
            var archive = GogInstallerArchive.GetPackageDirectory(settings, package);
            var payload = downloaded.LocalPayload?.Revision ?? GogInstallerArchive.GetRevision(package);
            GogStagingArchiveProof? proof = null;
            await installer.ArchivePackageAsync(package, archive, downloaded, default, archiveVolume: GogArchiveVolume.Validate(settings),
                confirmedStaging: value => proof = value);
            var release = Assert.IsType<GogQueuedStagingRelease>(GogQueuedStagingRelease.Capture(package, owner, 0,
                downloaded.StagingEvidenceId, payload, Assert.IsType<GogStagingArchiveProof>(proof), settings));
            var queuePath = root.GetPath("queue", "queue.json");
            using (var queue = new DownloadQueueStore(queuePath))
            {
                _ = queue.Load();
                queue.Save([], pendingGogStaging: [release]);
                Assert.Equal(GogStagingCleanupStatus.Incomplete, release.Remove(settings, _ => false).Status);
                Assert.All(downloaded.DownloadedFiles, path => Assert.True(File.Exists(path)));
                // Stop immediately after the durable removal intent is written, then simulate
                // the first successful unlink before the next process takes over.
                Assert.Equal(GogStagingCleanupStatus.Incomplete, release.Remove(settings, directory =>
                {
                    queue.Save([], pendingGogStaging: [release with { RemovalDirectory = directory }]);
                    return false;
                }).Status);
            }
            File.Delete(downloaded.DownloadedFiles[0]);
            using (var queue = new DownloadQueueStore(queuePath))
            {
                var resumed = Assert.Single(queue.Load().PendingGogStaging!);
                Assert.NotNull(resumed.RemovalDirectory);
                var foreign = Path.Combine(stage, "foreign.txt");
                File.WriteAllText(foreign, "foreign");
                Assert.Equal(GogStagingCleanupStatus.Protected, resumed.Remove(settings).Status);
                Assert.Equal("foreign", File.ReadAllText(foreign));
                Assert.All(downloaded.DownloadedFiles.Skip(1), path => Assert.True(File.Exists(path)));
                File.Delete(foreign);
                if (count != 9)
                {
                    Assert.Equal(GogStagingCleanupStatus.Removed, resumed.Remove(settings).Status);
                    Assert.Equal(GogStagingCleanupStatus.Missing, resumed.Remove(settings).Status);
                    queue.Save([]);
                }
            }
            if (count == 9)
            {
                var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
                };
                start.ArgumentList.Add(typeof(GogInstallServiceDownloadIntegrityTests).Assembly.Location);
                start.ArgumentList.Add("--gog-queued-staging-resume-probe");
                start.ArgumentList.Add(root.RootPath);
                start.ArgumentList.Add(queuePath);
                using var process = Process.Start(start)!;
                try
                {
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.True(process.ExitCode == 0, await process.StandardError.ReadToEndAsync());
                    Assert.Equal("Removed", (await process.StandardOutput.ReadToEndAsync()).Trim());
                }
                finally
                {
                    if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
                }
            }
            Assert.False(Directory.Exists(stage));
            proof!.Verify();
        }
    }

    internal static int RunQueuedStagingResumeProbe(string profile, string queuePath)
    {
        using var environment = new EnvironmentVariableScope(("APPIMAGE", Path.Combine(profile, "Retromind.AppImage")));
        using var queue = new DownloadQueueStore(queuePath);
        var state = queue.Load();
        var release = Assert.Single(state.PendingGogStaging!);
        var result = release.Remove(new DownloadSettings());
        Console.WriteLine(result.Status);
        if (result.Status != GogStagingCleanupStatus.Removed)
            return 1;
        queue.Save(state.Jobs, state.IsPaused);
        return 0;
    }

    [Fact]
    public async Task PublicationWithoutQueueResultRecoversTheDurableReleaseWithoutReadingArchivePayload()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (raw, http) = CreateStagingPackage("Publication", "1", 9, true);
        using (http)
        {
            var package = raw with { Language = "en", GroupId = "fixture-group" };
            var installer = CreateService(http);
            var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = root.CreateDirectory("Archive") });
            var volume = GogArchiveVolume.Validate(settings);
            var store = new GogArchiveManifestStore();
            var destination = await store.ResolveDestinationAsync(settings, volume, new(package.GameId, package.InstallerName, null), null, default);
            var owner = Guid.NewGuid();
            var stage = GogInstallerArchive.GetStagingDirectory(package, owner);
            var downloaded = await installer.DownloadInstallerPackageAsync(package, stage, null, null, null, default,
                protectArchiveStaging: true, queueJobId: owner);
            var revision = GogInstallerArchive.GetRevision(package);
            var release = Assert.IsType<GogQueuedStagingRelease>(GogQueuedStagingRelease.Capture(package, owner, 0,
                downloaded.StagingEvidenceId, revision, settings: settings, awaitingArchive: true));
            Assert.Null(release.ConfirmArchive(settings));
            Assert.Equal(GogStagingCleanupStatus.Protected, release.Remove(settings).Status);
            var queuePath = root.GetPath("queue", "queue.json");
            using (var queue = new DownloadQueueStore(queuePath))
            {
                _ = queue.Load();
                queue.Save([], pendingGogStaging: [release]);
            }
            var published = await store.PublishDownloadAsync(destination, package, downloaded, null, null, default);
            using var opens = new GogArchiveManifestTests.OpenMonitor(package.Files.Select(part => Path.Combine(published, part.FileName!)).ToArray());
            using (var queue = new DownloadQueueStore(queuePath))
            {
                var pending = Assert.Single(queue.Load().PendingGogStaging!);
                var confirmed = Assert.IsType<GogQueuedStagingRelease>(pending.ConfirmArchive(settings));
                Assert.Null(confirmed.AwaitingArchive);
                Assert.NotNull(confirmed.Archive);
                queue.Save([], pendingGogStaging: [confirmed]);
                Assert.Equal(GogStagingCleanupStatus.Removed, confirmed.Remove(settings).Status);
                var archiveOpens = opens.CountOpens().Values.Sum();
                Console.WriteLine($"E8.3 nine-part release: awaiting={System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(pending).Length} B; " +
                    $"confirmed={System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(confirmed).Length} B; " +
                    $"archive opens={archiveOpens}");
                Assert.Equal(0, archiveOpens);
                queue.Save([]);
            }
            Assert.False(Directory.Exists(stage));
        }
    }

    [Fact]
    public async Task PendingStagingCapacityPreservesEveryPreviouslySavedRelease()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (package, http) = CreateStagingPackage("Capacity", "1", 1, false);
        using (http)
        {
            var installer = CreateService(http);
            var owner = Guid.NewGuid();
            var downloaded = await installer.DownloadInstallerPackageAsync(package, GogInstallerArchive.GetStagingDirectory(package, owner),
                null, null, null, default, queueJobId: owner);
            var release = Assert.IsType<GogQueuedStagingRelease>(GogQueuedStagingRelease.Capture(package, owner, 0,
                downloaded.StagingEvidenceId, downloaded.LocalPayload?.Revision ?? GogInstallerArchive.GetRevision(package)));
            var queuePath = root.GetPath("queue", "queue.json");
            using var queue = new DownloadQueueStore(queuePath);
            _ = queue.Load();
            var releases = Enumerable.Range(0, DownloadQueueStore.Capacity).Select(attempt => release with { Attempt = attempt }).ToArray();
            queue.Save([], pendingGogStaging: releases);
            var bytes = File.ReadAllBytes(queuePath);
            Assert.Throws<GogQueueCapacityException>(() => queue.Save([], pendingGogStaging:
                [.. releases, release with { Attempt = DownloadQueueStore.Capacity }]));
            Assert.Equal(bytes, File.ReadAllBytes(queuePath));
            Console.WriteLine($"E8.3 {releases.Length} persisted release tickets: {bytes.Length} B");
        }
    }

    [Fact]
    public async Task DirectReleaseWaitsForPublishedLibraryAfterQueueRestart()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (package, http) = CreateStagingPackage("Direct game", "1", 1, false);
        using (http)
        {
            var installer = CreateService(http);
            var install = root.CreateDirectory("Library", "game");
            var owner = new MediaItem { Id = "owner", CustomFields = new() { [CustomFieldKeyHelper.StoreGameId] = package.GameId } };
            GogInstallDirectorySafety.WriteMarker(install, owner);
            var revision = GogInstallerArchive.GetRevision(package);
            var stage = Path.Combine(install, ".retromind-gog-installers", package.GameId, "linux", revision);
            var use = GogInstallerStagingUse.Begin(stage);
            var downloaded = await installer.DownloadInstallerPackageAsync(package, stage, null, null, null, default);
            use.Capture(downloaded, package, null);
            var receipt = new StoreInstallationReceipt(Guid.NewGuid().ToString("N"), revision, StoreInstallationReceipt.Hash(install));
            var settings = new DownloadSettings();
            var release = Assert.IsType<GogQueuedStagingRelease>(use.CaptureRelease(owner, package.GameId, install, receipt, settings, false));
            var queuePath = root.GetPath("queue", "queue.json");
            using (var queue = new DownloadQueueStore(queuePath))
            {
                _ = queue.Load();
                queue.Save([], pendingGogStaging: [release]);
            }
            use.TransferToQueue();
            Assert.Equal(GogStagingCleanupStatus.Protected, release.Remove(settings).Status);
            var manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System);
            var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                manager.Start(settings, (_, _) => throw new InvalidOperationException("No transfer expected."),
                    gogStagingTransfer: async action =>
                    {
                        await installer.WithInstallerTransferAsync(action);
                        removed.TrySetResult();
                    });
                Assert.True(File.Exists(downloaded.EntryFilePath));
                manager.SetPublishedInstallations([new(owner.Id, DownloadStore.Gog, package.GameId, revision, "linux", Receipt: receipt)]);
                await removed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(Directory.Exists(stage));
            }
            finally { await manager.StopAsync(); manager.Release(); }
            using var persisted = new DownloadQueueStore(queuePath);
            Assert.Null(persisted.Load().PendingGogStaging);
        }
    }

    [Fact]
    public async Task ArchiveRetryConfirmsAnExistingDirectReleaseBeforeRemovingItsStaging()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (raw, http) = CreateStagingPackage("Direct retry", "1", 1, false);
        using (http)
        {
            var package = raw with { Language = "en", GroupId = "fixture-group" };
            var installer = CreateService(http);
            var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = root.CreateDirectory("Archive") });
            var target = root.CreateDirectory("Library", "game");
            var item = new MediaItem { Id = "owner", CustomFields = new() { [CustomFieldKeyHelper.StoreGameId] = package.GameId } };
            GogInstallDirectorySafety.WriteMarker(target, item);
            var revision = GogInstallerArchive.GetRevision(package);
            var stagedPath = Path.Combine(target, ".retromind-gog-installers", package.GameId, "linux", revision);
            var use = GogInstallerStagingUse.Begin(stagedPath);
            var staged = await installer.DownloadInstallerPackageAsync(package, stagedPath, null, null, null, default,
                protectArchiveStaging: true);
            use.Capture(staged, package, null);
            var receipt = new StoreInstallationReceipt(Guid.NewGuid().ToString("N"), revision, StoreInstallationReceipt.Hash(target));
            var pending = Assert.IsType<GogQueuedStagingRelease>(use.CaptureRelease(item, package.GameId, target, receipt, settings,
                isDlc: false, awaitingArchive: true));
            var queuePath = root.GetPath("queue", "queue.json");
            var manager = new DownloadManagerService(queuePath, new RecordingErrorService(), TimeProvider.System);
            var removal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                manager.Start(settings, (_, _) => throw new InvalidOperationException("No transfer expected."), gogStagingTransfer: async action =>
                {
                    await installer.WithInstallerTransferAsync(action);
                    removal.TrySetResult();
                });
                Assert.True(manager.StageDirectGogStaging(pending));
                use.TransferToQueue();
                var store = new GogArchiveManifestStore();
                var volume = GogArchiveVolume.Validate(settings);
                var destination = await store.ResolveDestinationAsync(settings, volume, new(package.GameId, package.InstallerName, null), null, default);
                GogStagingArchiveProof? captured = null;
                await store.PublishDownloadAsync(destination, package, staged, null, null, default, confirmed: proof => captured = proof);
                var archive = Assert.IsType<GogStagingArchiveProof>(captured);
                Assert.False(manager.ConfirmPendingStagingArchive(stagedPath, archive with { PayloadRevision = new string('A', 64) }, settings));
                Assert.True(manager.ConfirmPendingStagingArchive(stagedPath, archive, settings));
                var saved = System.Text.Json.JsonSerializer.Deserialize<DownloadQueueStore.QueueState>(File.ReadAllBytes(queuePath))!;
                var confirmed = Assert.Single(saved.PendingGogStaging!);
                Assert.Null(confirmed.AwaitingArchive);
                Assert.NotNull(confirmed.Archive);
                Assert.True(File.Exists(staged.EntryFilePath));
                manager.SetPublishedInstallations([new(item.Id, DownloadStore.Gog, package.GameId, revision, "linux", Receipt: receipt)]);
                await removal.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(Directory.Exists(stagedPath));
                archive.Verify();
            }
            finally { await manager.StopAsync(); manager.Release(); }
        }
    }

    [Fact]
    public async Task PrivateMount_StagingReleaseRebindsOnlyTheConfirmedFilesystems()
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1") return;
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        var (raw, http) = CreateStagingPackage("Remount fixture", "1", 2, true);
        using (http)
        {
            var package = raw with { Language = "en", GroupId = "fixture-group" };
            var installer = CreateService(http);
            var disk = root.CreateDirectory("disk");
            var portal = root.CreateDirectory("archive");
            var wrongDisk = root.CreateDirectory("wrong-disk");
            var queueRoot = GogInstallerArchive.QueueRoot;
            Directory.CreateDirectory(queueRoot);
            GogArchiveManifestTests.MountCommand("mount", "--bind", disk, portal);
            GogArchiveManifestTests.MountCommand("mount", "--bind", queueRoot, queueRoot);
            var mounted = true;
            var stageMounted = true;
            try
            {
                var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = portal });
                var volume = GogArchiveVolume.Validate(settings);
                var store = new GogArchiveManifestStore();
                var destination = await store.ResolveDestinationAsync(settings, volume, new(package.GameId, package.InstallerName, null), null, default);
                var owner = Guid.NewGuid();
                var path = GogInstallerArchive.GetStagingDirectory(package, owner);
                var staged = await installer.DownloadInstallerPackageAsync(package, path, null, null, null, default,
                    protectArchiveStaging: true, queueJobId: owner);
                var revision = GogInstallerArchive.GetRevision(package);
                GogStagingArchiveProof? proof = null;
                await store.PublishDownloadAsync(destination, package, staged, null, null, default, confirmed: confirmed => proof = confirmed);
                var release = Assert.IsType<GogQueuedStagingRelease>(GogQueuedStagingRelease.Capture(package, owner, 0,
                    staged.StagingEvidenceId, revision, proof, settings));
                Assert.NotNull(release.StagingFileSystem);
                Assert.NotNull(release.Archive!.FileSystem);
                GogArchiveManifestTests.MountCommand("umount", portal);
                mounted = false;
                Assert.Equal(GogStagingProtection.ArchiveUnavailable, release.Remove(settings).Protection);
                GogArchiveManifestTests.MountCommand("mount", "--bind", wrongDisk, portal);
                mounted = true;
                Assert.Equal(GogStagingProtection.ArchiveUnavailable, release.Remove(settings).Protection);
                Assert.All(staged.DownloadedFiles, file => Assert.True(File.Exists(file)));
                GogArchiveManifestTests.MountCommand("umount", portal);
                mounted = false;
                GogArchiveManifestTests.MountCommand("umount", queueRoot);
                stageMounted = false;
                var spare = root.CreateDirectory("spare");
                var spare2 = root.CreateDirectory("spare-2");
                GogArchiveManifestTests.MountCommand("mount", "--bind", spare, spare);
                GogArchiveManifestTests.MountCommand("mount", "--bind", spare2, spare2);
                try
                {
                    GogArchiveManifestTests.MountCommand("mount", "--bind", disk, portal);
                    mounted = true;
                    GogArchiveManifestTests.MountCommand("mount", "--bind", queueRoot, queueRoot);
                    stageMounted = true;
                }
                finally
                {
                    GogArchiveManifestTests.MountCommand("umount", spare2);
                    GogArchiveManifestTests.MountCommand("umount", spare);
                }
                Assert.NotEqual(release.EvidenceStamp.Identity.MountId, LinuxFileSystemHelper.ReadEntryIdentity(path)!.Value.MountId);
                Assert.NotEqual(release.Archive.Directory.MountId, LinuxFileSystemHelper.ReadEntryIdentity(portal)!.Value.MountId);
                Assert.Equal(GogStagingCleanupStatus.Removed, release.Remove(settings).Status);
                Assert.False(Directory.Exists(path));
                Assert.All(proof!.Files.Keys, file => Assert.True(File.Exists(Path.Combine(proof.Path, file))));
            }
            finally
            {
                if (stageMounted) GogArchiveManifestTests.MountCommand("umount", queueRoot);
                if (mounted) GogArchiveManifestTests.MountCommand("umount", portal);
            }
        }
    }

    private static (GogInstallerPackage Package, HttpClient Http) CreateStagingPackage(string title, string version, int count, bool windows)
    {
        var names = Enumerable.Range(0, count).Select(index => index == 0 ? (windows ? "setup.exe" : "setup.sh") : $"setup-{index}.bin").ToArray();
        var bytes = names.ToDictionary(name => name, name => Encoding.UTF8.GetBytes(title + version + name));
        var package = new GogInstallerPackage("123", windows ? GogInstallPlatform.Windows : GogInstallPlatform.Linux, title, version,
            names.Select(name => new GogInstallerDownloadFile("https://cdn.gog.test/" + name, name, bytes[name].Length)
            {
                Checksum = new GogDownloadChecksum(bytes[name].Length, Convert.ToHexString(System.Security.Cryptography.MD5.HashData(bytes[name])))
            }).ToArray());
        return (package, new HttpClient(new StubHandler(request => BytesResponse(bytes[Path.GetFileName(request.RequestUri!.AbsolutePath)]))));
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
