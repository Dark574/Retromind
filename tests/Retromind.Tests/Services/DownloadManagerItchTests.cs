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
            var work = Directory.GetDirectories(temp.GetPath(ItchDownloadPlan.RelativeRoot), ".download-*").Single();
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
                    var work = install.OpenWork(install.Target());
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
