using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading.Channels;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed partial class DownloadManagerTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task F28F_ArchiveAndDownloadManagerSettingsAreIndependent(bool archiveDisabled, bool managerDisabled)
    {
        using var temp = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (_, configured, target) = ItchArchiveStoreTests.Configure(temp);
        var settings = configured with { GameArchiveDisabled = archiveDisabled, DownloadManagerDisabled = managerDisabled };
        var plan = CreateStagedItchPlan(temp);
        var statePath = temp.GetPath("State", "downloads.json");
        var manager = new DownloadManagerService(statePath, new RecordingErrorService(), TimeProvider.System, itchDataRoot: temp.RootPath);
        var actual = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Start(settings, (execution, _) =>
        {
            actual.TrySetResult(execution.Job);
            Assert.True(execution.BeginInstallation());
            return Task.FromResult(new DownloadOutcome(DownloadState.Completed));
        });
        try
        {
            manager.ToggleQueuePause();
            Assert.Equal(!archiveDisabled, manager.Enqueue("archive", DownloadStore.Itch, DownloadKind.OfflineInstaller,
                platform: "linux", storeGameId: "2", itch: ItchArchiveStoreTests.Plan(target, 501)));
            var id = Guid.NewGuid();
            Assert.True(manager.Enqueue("install", DownloadStore.Itch, DownloadKind.Installation,
                platform: "linux", storeGameId: "101", itch: plan, requestedId: id));
            if (!managerDisabled)
            {
                Assert.False(actual.Task.IsCompleted);
                if (!archiveDisabled)
                {
                    var archived = Assert.Single(manager.Snapshot(), row => row.Job.Id != id).Job;
                    Assert.True(manager.Change(archived.Id, DownloadAction.Pause));
                }
                manager.ToggleQueuePause();
            }
            Assert.Equal(id, (await actual.Task.WaitAsync(timeout.Token)).Id);
            Assert.Equal(managerDisabled, manager.IsQueuePaused);
            Assert.Equal(configured.ItchArchiveIdentity, settings.ItchArchiveIdentity);
        }
        finally { await manager.StopAsync().WaitAsync(timeout.Token); manager.Release(); }
    }

    [Fact]
    public async Task F28F_DisablingArchivePreservesExistingOrdersForExplicitResume()
    {
        using var temp = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (_, settings, target) = ItchArchiveStoreTests.Configure(temp);
        var statePath = temp.GetPath("State", "downloads.json");
        var manager = new DownloadManagerService(statePath, new RecordingErrorService(), TimeProvider.System, itchDataRoot: temp.RootPath);
        var executed = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Start(settings, (execution, _) =>
        {
            executed.TrySetResult(execution.Job);
            return Task.FromResult(new DownloadOutcome(DownloadState.Completed, ResolvedRevision: new string('A', 64)));
        });
        try
        {
            manager.ToggleQueuePause();
            Assert.True(manager.Enqueue("archive", DownloadStore.Itch, DownloadKind.OfflineInstaller,
                platform: "linux", storeGameId: "2", itch: ItchArchiveStoreTests.Plan(target, 501)));
            var original = Assert.Single(manager.Snapshot()).Job;
            manager.UpdateSettings(settings with { GameArchiveDisabled = true, DownloadManagerDisabled = true });
            manager.ToggleQueuePause();
            while (Assert.Single(manager.Snapshot()).Job.Reason != DownloadReason.GameArchiveDisabled)
                await Task.Delay(20, timeout.Token);
            Assert.False(executed.Task.IsCompleted);
            Assert.True(manager.HasOutstandingWork);
            manager.UpdateSettings(settings);
            Assert.True(manager.Change(original.Id, DownloadAction.Resume));
            Assert.Equal(original.Id, (await executed.Task.WaitAsync(timeout.Token)).Id);
        }
        finally { await manager.StopAsync().WaitAsync(timeout.Token); manager.Release(); }
    }

    [Fact]
    public async Task F28F_FailedDirectItchInstallationCanRetryAndCancelWithPausedQueue()
    {
        using var temp = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var path = temp.GetPath("State", "downloads.json");
        var settings = new DownloadSettings { DownloadManagerDisabled = true };
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System,
            itchDataRoot: temp.RootPath);
        var executions = 0;
        manager.Start(settings, (_, _) =>
        {
            Interlocked.Increment(ref executions);
            return Task.FromResult(new DownloadOutcome(DownloadState.Failed, DownloadReason.ItchInvalidPackage));
        });
        var id = Guid.NewGuid();
        try
        {
            manager.ToggleQueuePause();
            Assert.True(manager.Enqueue("game", DownloadStore.Itch, DownloadKind.Installation,
                platform: "linux", storeGameId: "101", itch: CreateStagedItchPlan(temp), requestedId: id));
            while (Assert.Single(manager.Snapshot()).Job.State != DownloadState.Failed)
                await Task.Delay(20, timeout.Token);
            Assert.True(manager.Change(id, DownloadAction.Retry));
            while (Volatile.Read(ref executions) != 2 || Assert.Single(manager.Snapshot()).Job.State != DownloadState.Failed)
                await Task.Delay(20, timeout.Token);
            Assert.True(manager.Change(id, DownloadAction.Cancel));
            Assert.Equal(DownloadState.Cancelled, Assert.Single(manager.Snapshot()).Job.State);
            Assert.False(manager.HasOutstandingWork);
            Assert.True(manager.IsQueuePaused);
        }
        finally { await manager.StopAsync().WaitAsync(timeout.Token); manager.Release(); }

        var restarted = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System,
            itchDataRoot: temp.RootPath);
        restarted.Start(settings, (_, _) => throw new InvalidOperationException("Cancelled order must not run again."));
        try
        {
            Assert.Equal(DownloadState.Cancelled, Assert.Single(restarted.Snapshot()).Job.State);
            Assert.False(restarted.HasOutstandingWork);
        }
        finally { await restarted.StopAsync().WaitAsync(timeout.Token); restarted.Release(); }
    }

    [Fact]
    public async Task PausedItchArchiveOrderKeepsItsVolumeAndGenerationAcrossRestart()
    {
        using var temp = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (_, settings, target) = ItchArchiveStoreTests.Configure(temp);
        var plan = ItchArchiveStoreTests.Plan(target, 501);
        var statePath = temp.GetPath("State", "downloads.json");
        var first = new DownloadManagerService(statePath, new RecordingErrorService(), TimeProvider.System, itchDataRoot: temp.RootPath);
        first.Start(settings, (_, _) => throw new InvalidOperationException("The paused queue must not run."));
        Guid id;
        try
        {
            first.ToggleQueuePause();
            Assert.True(first.Enqueue("itch_archive_2", DownloadStore.Itch, DownloadKind.OfflineInstaller,
                platform: "linux", storeGameId: "2", itch: plan));
            id = Assert.Single(first.Snapshot()).Job.Id;
        }
        finally
        {
            await first.StopAsync().WaitAsync(timeout.Token);
            first.Release();
        }
        var started = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new DownloadManagerService(statePath, new RecordingErrorService(), TimeProvider.System, itchDataRoot: temp.RootPath);
        next.Start(settings, (execution, _) =>
        {
            started.TrySetResult(execution.Job);
            return Task.FromResult(new DownloadOutcome(DownloadState.Completed, ResolvedRevision: new string('A', 64)));
        });
        try
        {
            Assert.True(next.IsQueuePaused);
            Assert.False(started.Task.IsCompleted);
            next.ToggleQueuePause();
            var job = await started.Task.WaitAsync(timeout.Token);
            Assert.Equal(id, job.Id);
            Assert.Equal(target, job.Itch!.Archive!.Target);
            Assert.Equal(501L, job.Itch.BuildId);
            Assert.Equal(DownloadKind.OfflineInstaller, job.Kind);
            Assert.False(DownloadManagerService.CanRequestInstallation(job, queuePaused: false));
        }
        finally
        {
            await next.StopAsync().WaitAsync(timeout.Token);
            next.Release();
        }
    }

    [Fact]
    public async Task ItchRemovalExcludesTheGameSessionAndItsInstallationOrder()
    {
        using var temp = new TemporaryDirectory();
        var manager = new DownloadManagerService(temp.GetPath("State", "downloads.json"), new RecordingErrorService(),
            TimeProvider.System, itchDataRoot: temp.RootPath);
        var plan = CreateStagedItchPlan(temp);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = Signal();
        var finished = Signal();
        manager.Start(new(), async (execution, ct) =>
        {
            Assert.True(execution.BeginInstallation());
            entered.TrySetResult();
            await finished.Task.WaitAsync(ct);
            return new DownloadOutcome(DownloadState.Completed);
        });
        try
        {
            using (manager.BeginGameplaySession("game", selected: false))
                Assert.Null(manager.TryBeginItchRemoval("game"));
            using (var removal = manager.TryBeginItchRemoval("game"))
            {
                Assert.NotNull(removal);
                Assert.False(manager.Enqueue("game", DownloadStore.Itch, DownloadKind.Installation,
                    platform: "linux", storeGameId: "101", itch: plan));
            }
            Assert.True(manager.Enqueue("game", DownloadStore.Itch, DownloadKind.Installation,
                platform: "linux", storeGameId: "101", itch: plan));
            await entered.Task.WaitAsync(timeout.Token);
            Assert.Null(manager.TryBeginItchRemoval("game"));
        }
        finally
        {
            finished.TrySetResult();
            await manager.StopAsync().WaitAsync(timeout.Token);
            manager.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ItchCancellationWaitsForTheTransferToDrainAndRetryStartsFresh(bool direct)
    {
        using var temp = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var manager = new DownloadManagerService(temp.GetPath("State", "downloads.json"), new RecordingErrorService(),
            TimeProvider.System, itchDataRoot: temp.RootPath);
        var plan = CreateStagedItchPlan(temp);
        var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = Signal();
        var drain = Signal();
        manager.Start(new() { DownloadManagerDisabled = direct }, async (execution, ct) =>
        {
            var install = new ItchInstallation(temp.RootPath, execution.Job);
            var work = await install.OpenWorkAsync(install.Target(), ct);
            File.WriteAllBytes(Path.Combine(work.Path, "package"), [1, 2, 3]);
            entered.TrySetResult(work.Path);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally
            {
                interrupted.TrySetResult();
                await drain.Task.WaitAsync(timeout.Token);
            }
            return new DownloadOutcome(DownloadState.Queued);
        });
        try
        {
            if (direct) manager.ToggleQueuePause();
            Assert.True(manager.Enqueue("game", DownloadStore.Itch, DownloadKind.Installation, platform: "linux", storeGameId: "101", itch: plan,
                requestedId: direct ? Guid.NewGuid() : null));
            var path = await entered.Task.WaitAsync(timeout.Token);
            var job = Assert.Single(manager.Snapshot()).Job;
            Assert.True(manager.Change(job.Id, DownloadAction.Cancel));
            await interrupted.Task.WaitAsync(timeout.Token);
            Assert.True(File.Exists(Path.Combine(path, "package")));
            drain.TrySetResult();
            while (Directory.Exists(path) || manager.GetFinishingInterruption(job.Id) != null)
                await Task.Delay(10, timeout.Token);
            Assert.Equal(DownloadState.Cancelled, Assert.Single(manager.Snapshot()).Job.State);
            Assert.True(manager.Change(job.Id, DownloadAction.Retry));
            Assert.NotEqual(job.Id, Assert.Single(manager.Snapshot()).Job.Id);
        }
        finally
        {
            drain.TrySetResult();
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }

    [Fact]
    public async Task ItchCompletionRetainsStagingUntilThePublishedLibraryConfirmsItAfterRestart()
    {
        using var temp = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var path = temp.GetPath("State", "downloads.json");
        var plan = CreateStagedItchPlan(temp);
        var id = Guid.NewGuid();
        var revision = new string('A', 64);
        var receipt = new StoreInstallationReceipt(id.ToString("N"), revision, StoreInstallationReceipt.Hash(plan.GetInstallPath("101")));
        var pending = new DownloadJob(id, "game", DownloadStore.Itch, DownloadKind.Installation, revision, false, false, false,
            DownloadState.Completed, DownloadReason.SavePending, Platform: "linux", StoreGameId: "101", PendingInstallation: receipt, Itch: plan);
        using (var store = new DownloadQueueStore(path))
        {
            store.Load();
            store.Save([pending]);
        }
        var install = new ItchInstallation(temp.RootPath, pending);
        var work = await install.OpenWorkAsync(install.Target(), timeout.Token);
        File.WriteAllBytes(Path.Combine(work.Path, "package"), [1, 2, 3]);
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System, itchDataRoot: temp.RootPath);
        manager.Start(new(), (_, _) => throw new InvalidOperationException("Completed jobs must not run again."));
        try
        {
            Assert.False(manager.Change(id, DownloadAction.Remove));
            Assert.True(File.Exists(Path.Combine(work.Path, "package")));
            manager.SetPublishedInstallations([new("game", DownloadStore.Itch, "101", revision, "linux", Receipt: receipt)]);
            while (Directory.Exists(work.Path))
                await Task.Delay(10, timeout.Token);
            Assert.Equal(DownloadReason.None, Assert.Single(manager.Snapshot()).Job.Reason);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
        using var saved = new DownloadQueueStore(path);
        Assert.Empty(saved.Load().PendingItchCleanup!);
    }

    private static ItchDownloadPlan CreateStagedItchPlan(TemporaryDirectory temp)
    {
        var parent = temp.CreateDirectory("installations");
        var upload = new ItchUpload(201, null, "game.zip", 100, null, true, false, ItchUploadStatus.Ready);
        return ItchDownloadPlan.Create(temp.RootPath, new(42, Guid.NewGuid(), upload, "linux"), null, Path.Combine(parent, "Game"));
    }

    [Fact]
    public async Task ItchResumesSignedTransfersAfterManualGameplayAndWindowPausesAndQueueReload()
    {
        using var temp = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var payload = Enumerable.Range(0, 100).Select(value => (byte)value).ToArray();
        var etag = new EntityTagHeaderValue("\"original-package\"");
        var blockedReads = Channel.CreateUnbounded<int>();
        var offsets = new ConcurrentQueue<int>();
        var reports = new ConcurrentQueue<string>();
        var queuePath = temp.GetPath("downloads.json");
        var clock = new LocalClock(new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero));
        var errors = new RecordingErrorService();
        var settings = new DownloadSettings { GameplayDownloads = GameplayDownloadMode.PauseForSelected };
        var completeAfterReload = false;
        var issuances = 0;
        Directory.CreateDirectory(temp.GetPath("Library"));
        var upload = new ItchUpload(201, null, "game.zip", payload.Length, null, true, false, ItchUploadStatus.Ready);
        var plan = ItchDownloadPlan.Create(temp.RootPath, new(42, Guid.NewGuid(), upload, "linux"), null);
        using var client = new HttpClient(new ItchResumeHandler(request =>
        {
            if (request.RequestUri!.Host == "api.itch.io")
                return ItchPackageTransferTests.Redirect(ItchPackageTransferTests.SignedArtifact(++issuances));
            Assert.Null(request.Headers.Authorization);
            var range = request.Headers.Range?.Ranges.Single();
            var offset = (int)(range?.From ?? 0);
            if (range != null)
            {
                Assert.Equal(etag, request.Headers.IfRange?.EntityTag);
                offsets.Enqueue(offset);
            }
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new PausableItchBody(payload[offset..], offset, blockedReads.Writer, completeAfterReload)),
                Headers = { ETag = etag }
            };
            response.Content.Headers.ContentLength = payload.Length - offset;
            if (range != null)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, payload.Length - 1, payload.Length);
            return response;
        }));

        var manager = MakeManager();
        try
        {
            Assert.True(manager.Enqueue("item", DownloadStore.Itch, DownloadKind.Installation,
                platform: "linux", storeGameId: "101", itch: plan));
            Assert.Equal(0, await blockedReads.Reader.ReadAsync(timeout.Token));
            var job = Assert.Single(manager.Snapshot()).Job;
            for (var pause = 1; pause <= 2; pause++)
            {
                Assert.True(manager.Change(job.Id, DownloadAction.Pause));
                await WaitFor(DownloadState.Paused);
                Assert.True(manager.Change(job.Id, DownloadAction.Resume));
                Assert.Equal(8 * pause, await blockedReads.Reader.ReadAsync(timeout.Token));
            }

            using (manager.BeginGameplaySession(selected: false))
                Assert.False(manager.IsPausedForGameplay);
            using (manager.BeginGameplaySession(selected: true))
                await WaitFor(DownloadState.Queued);
            Assert.Equal(24, await blockedReads.Reader.ReadAsync(timeout.Token));

            manager.UpdateSettings(new DownloadSettings
            {
                GameplayDownloads = settings.GameplayDownloads,
                LimitToTimeWindow = true,
                WindowStart = new(20, 0),
                WindowEnd = new(6, 0)
            });
            await WaitFor(DownloadState.WaitingForWindow);
            manager.UpdateSettings(settings);
            Assert.Equal(32, await blockedReads.Reader.ReadAsync(timeout.Token));

            await manager.StopAsync().WaitAsync(timeout.Token);
            manager.Release();
            completeAfterReload = true;
            manager = MakeManager();
            await WaitFor(DownloadState.Completed);
            Assert.Equal(job.Id, Assert.Single(manager.Snapshot()).Job.Id);
            var work = temp.GetPath("State", "Downloads", "Itch", job.Id.ToString("N"));
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(work, "package"), timeout.Token));
            Assert.Equal([8, 16, 24, 32, 40], offsets.ToArray());
            Assert.Equal(6, issuances);
            Assert.Empty(reports);
            Assert.Empty(errors.WarningsAndErrors);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }

        DownloadManagerService MakeManager()
        {
            var instance = new DownloadManagerService(queuePath, errors, clock);
            var transfer = new ItchPackageTransfer(client, new Uri("https://api.itch.io/"));
            instance.Start(settings, async (execution, ct) =>
            {
                try
                {
                    var install = new ItchInstallation(temp.RootPath, execution.Job);
                    var work = await install.OpenWorkAsync(install.Target(), ct);
                    var proof = await transfer.DownloadAsync(work, install.Plan, null, "test-credential-123", 0, execution.Progress, ct, reports.Enqueue);
                    Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)), proof.Sha256);
                    return new DownloadOutcome(DownloadState.Completed);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    blockedReads.Writer.TryComplete(exception);
                    throw;
                }
            });
            return instance;
        }

        async Task WaitFor(DownloadState state)
        {
            while (Assert.Single(manager.Snapshot()).Job is { } job &&
                   (job.State != state || manager.GetFinishingInterruption(job.Id) != null))
                await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class ItchResumeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class PausableItchBody(byte[] content, int offset, ChannelWriter<int> blockedReads, bool finish)
        : MemoryStream(content, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (finish)
                return await base.ReadAsync(buffer, cancellationToken);
            if (Position == 0)
                return await base.ReadAsync(buffer[..8], cancellationToken);
            blockedReads.TryWrite(offset);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task ItchFirstInstallSharesPauseAndProtectsTheCriticalPhase()
    {
        using var temp = new TemporaryDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var manager = new DownloadManagerService(temp.GetPath("downloads.json"), new RecordingErrorService(), TimeProvider.System);
        var firstStart = Signal();
        var transferStopped = Signal();
        var installation = Signal();
        var complete = Signal();
        var calls = 0;
        manager.Start(new() { GameplayDownloads = GameplayDownloadMode.PauseForAll }, async (execution, ct) =>
        {
            Assert.True(execution.MayInstall);
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstStart.SetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { transferStopped.TrySetResult(); }
            }

            Assert.True(execution.BeginInstallation());
            installation.SetResult();
            await complete.Task.WaitAsync(timeout.Token);
            Assert.False(ct.IsCancellationRequested);
            return new DownloadOutcome(DownloadState.Completed);
        });

        try
        {
            var plan = new ItchDownloadPlan(42, Guid.NewGuid(), 201, null, Guid.NewGuid(), 1, 0, 0, null);
            Assert.True(manager.Enqueue("item", DownloadStore.Itch, DownloadKind.Installation,
                platform: "linux", storeGameId: "101", itch: plan));
            await firstStart.Task.WaitAsync(timeout.Token);
            var job = Assert.Single(manager.Snapshot()).Job;
            Assert.True(manager.Change(job.Id, DownloadAction.Pause));
            await transferStopped.Task.WaitAsync(timeout.Token);
            while (Assert.Single(manager.Snapshot()).Job.State != DownloadState.Paused || manager.GetFinishingInterruption(job.Id) != null)
                await Task.Delay(10, timeout.Token);

            using (manager.BeginGameplaySession(selected: false))
            {
                Assert.True(manager.Change(job.Id, DownloadAction.Resume));
                Assert.Equal(DownloadState.Queued, Assert.Single(manager.Snapshot()).Job.State);
                Assert.Equal(1, calls);
            }
            await installation.Task.WaitAsync(timeout.Token);
            Assert.False(manager.Change(job.Id, DownloadAction.Cancel));
            manager.ToggleQueuePause();
            Assert.Equal(DownloadState.Installing, Assert.Single(manager.Snapshot()).Job.State);
            complete.SetResult();
            while (Assert.Single(manager.Snapshot()).Job.State != DownloadState.Completed)
                await Task.Delay(10, timeout.Token);
        }
        finally
        {
            complete.TrySetResult();
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }
    }
}
