using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogInstallServiceDownloadIntegrityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Loopback_Double416AllowsANewDownloadInTheSameDirectory(bool previous)
    {
        using var root = new TemporaryDirectory();
        await using var fixture = new Double416Fixture();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var package = fixture.Package;
        var staging = root.RootPath;
        var original = previous ? await fixture.SeedAsync(client, staging, null) : null;
        await PauseAfterWritingAsync(client, package, root, "new!", 0, 8);

        var failed = new List<GogInstallerDownloadProgress>();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CreateService(client)
            .DownloadInstallerPackageAsync(package, staging, new ProgressSink(failed.Add)));
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, error.StatusCode);
        Assert.Empty(failed);
        fixture.CheckFailure(staging, original, null);

        fixture.AllowRetry = true;
        var progress = new List<GogInstallerDownloadProgress>();
        var result = await CreateService(client).DownloadInstallerPackageAsync(package, staging, new ProgressSink(progress.Add));
        AssertTransferProgress(progress, 0, 8, 8);
        Assert.NotNull(result.LocalPayload);
        Assert.NotNull(result.StagingEvidenceId);
        await fixture.CheckSuccessAsync(staging, result.LocalPayload.Revision, null);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Loopback_Double416ManagerRetriesTheSameJob(bool previous, bool restart)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        await using var fixture = new Double416Fixture();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var package = fixture.Package;
        var id = Guid.NewGuid();
        var revision = GogInstallerArchive.GetRevision(package);
        var staging = GogInstallerArchive.GetStagingDirectory(package);
        var original = previous ? await fixture.SeedAsync(client, staging, id) : null;
        var statePath = root.GetPath("queue", "downloads.json");
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new List<DownloadProgress>();
        var manager = StartRetryManager(statePath, package, client, progress, written);
        try
        {
            Assert.True(manager.Enqueue("fixture", DownloadStore.Gog, DownloadKind.Update, revision,
                platform: "linux", storeGameId: package.GameId, requestedId: id));
            await written.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(manager.Change(id, DownloadAction.Pause));
            await WaitForQueue(manager, () => manager.Snapshot().Single().Job.State == DownloadState.Paused &&
                manager.GetFinishingInterruption(id) == null);
            Assert.Equal(4, progress.Last().Bytes);
            Assert.Equal("new!"u8.ToArray(), File.ReadAllBytes(Path.Combine(staging, "setup.sh.part")));
            Assert.True(File.Exists(Path.Combine(staging, "setup.sh.part.identity")));

            progress.Clear();
            Assert.True(manager.Change(id, DownloadAction.Resume));
            await WaitForQueue(manager, () => manager.Snapshot().Single().Job.State == DownloadState.Failed);
            Assert.Empty(progress);
            CheckFailedJob(manager, id, package);
            fixture.CheckFailure(staging, original, id);
            if (!restart)
            {
                fixture.AllowRetry = true;
                await RetryFailedJobAsync(manager, id, progress);
            }
        }
        finally
        {
            await manager.StopAsync();
            manager.Release();
        }

        if (restart)
        {
            fixture.AllowRetry = true;
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[] { GetType().Assembly.Location, "--gog-retry-after-416", root.RootPath,
                         id.ToString(), new Uri(package.Files.Single().Url).Port.ToString() })
                start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            var output = child.StandardOutput.ReadToEndAsync();
            var errors = child.StandardError.ReadToEndAsync();
            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
            finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
            Assert.True(child.ExitCode == 0, await output + await errors);
        }

        using var queue = new DownloadQueueStore(statePath);
        var ready = Assert.Single(queue.Load().Jobs);
        Assert.Equal(id, ready.Id);
        Assert.Equal(revision, ready.Revision);
        Assert.Equal(DownloadState.InstallationPending, ready.State);
        Assert.True(ready.PayloadReady);
        Assert.NotNull(ready.PayloadRevision);
        Assert.NotNull(ready.GogPlan);
        Assert.Equal(ready.GogRecoveryAttempt, ready.GogPlan.Base.Staging?.Attempt);
        var workflow = PreparedWorkflow(root, CreateService(client));
        using var prepared = workflow.OpenPreparedSource(new DownloadSettings(), ready.GogPlan.Base, default);
        Assert.Equal(GogInstallerArchive.GetKnownStagingDirectory(ready), prepared.Files.StagingDirectory);
        Assert.Equal(ready.PayloadRevision, prepared.Files.LocalPayload?.Revision);
        await fixture.CheckSuccessAsync(prepared.Files.StagingDirectory, ready.PayloadRevision, id);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("foreign")]
    [InlineData("target")]
    [InlineData("receipt")]
    [InlineData("part")]
    [InlineData("identity")]
    public async Task Loopback_Double416FailedResetSaveKeepsThePreviousProofProtected(string scenario)
    {
        using var root = new TemporaryDirectory();
        await using var fixture = new Double416Fixture();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var staging = root.RootPath;
        var package = fixture.Package;
        var owner = Guid.NewGuid();
        var receipt = GogInstallerPayload.ReceiptPath(staging, GogInstallerArchive.GetRevision(package));
        var original = await fixture.SeedAsync(client, staging, owner);
        await PauseAfterWritingAsync(client, package, root, "new!", 0, 8, owner);
        var proof = root.GetPath(GogStagingEvidence.Name);
        var saved = File.ReadAllBytes(proof);
        var service = CreateService(client);
        var failedSave = false;
        service.ArchivePublicationCheckpoint = (step, _) =>
        {
            if (step != GogArchivePublicationStep.SyncStagingEvidenceFile)
                return;
            failedSave = true;
            throw new IOException("Unable to save the reset.");
        };
        await Assert.ThrowsAsync<GogArchivePublicationDeferred>(() =>
            service.DownloadInstallerPackageAsync(package, staging, null, null, null, default, queueJobId: owner));
        Assert.True(failedSave);
        Assert.Equal(2, fixture.RequestCount);
        Assert.Equal(saved, File.ReadAllBytes(proof));
        Assert.Equal(original, File.ReadAllBytes(receipt));
        Assert.Equal("original", File.ReadAllText(root.GetPath("setup.sh")));
        Assert.False(File.Exists(root.GetPath("setup.sh.part")));
        Assert.False(File.Exists(root.GetPath("setup.sh.part.identity")));
        Assert.Null(GogStagingEvidence.ReadId(staging, package, queueJobId: owner));
        Assert.Equal(GogStagingCleanupStatus.Protected,
            GogStagingCleanup.RemoveDirectory(staging, package, queueJobId: owner).Status);

        // The last saved checkpoint has the same two missing entries as an older interrupted reset.
        fixture.AllowRetry = true;
        Task<GogDownloadedInstallerPackage> Retry(Guid id) => CreateService(client)
            .DownloadInstallerPackageAsync(package, staging, null, null, null, default, queueJobId: id);
        if (scenario == "owner")
        {
            var result = await Retry(owner);
            Assert.NotNull(result.LocalPayload);
            await fixture.CheckSuccessAsync(staging, result.LocalPayload.Revision, owner, expectedRequests: 3);
            return;
        }

        if (scenario == "target") File.WriteAllText(root.GetPath("setup.sh"), "changed!");
        if (scenario == "receipt") File.WriteAllText(receipt, "changed");
        if (scenario == "part") File.WriteAllText(root.GetPath("setup.sh.part"), "fake");
        if (scenario == "identity") File.WriteAllText(root.GetPath("setup.sh.part.identity"), "{}");
        var files = Directory.GetFiles(staging).ToDictionary(path => path, File.ReadAllBytes);
        await Assert.ThrowsAsync<GogArchivePublicationDeferred>(() => Retry(scenario == "foreign" ? Guid.NewGuid() : owner));
        Assert.Equal(2, fixture.RequestCount);
        Assert.Equal(files.Keys.Order(), Directory.GetFiles(staging).Order());
        foreach (var (path, content) in files)
            Assert.Equal(content, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Loopback_Double416RetryReusesVerifiedFirstPart()
    {
        using var root = new TemporaryDirectory();
        await using var fixture = new Double416Fixture();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var package = fixture.Package with
        {
            Files = [new GogInstallerDownloadFile(fixture.OriginalUrl, "setup.sh", 8)
                { Checksum = new(8, Convert.ToHexString(MD5.HashData("original"u8))) },
                fixture.Package.Files.Single() with { FileName = "data.bin" }]
        };
        using var pause = new CancellationTokenSource();
        var sink = new ProgressSink(update =>
        {
            if (update.BytesDownloadedOverall == 12)
                pause.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService(client)
            .DownloadInstallerPackageAsync(package, root.RootPath, sink, pause.Token));
        var first = root.GetPath("setup.sh");
        var identity = LinuxFileSystemHelper.ReadEntryIdentity(first);
        Assert.NotNull(identity);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => CreateService(client)
            .DownloadInstallerPackageAsync(package, root.RootPath));
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, failure.StatusCode);
        Assert.Equal(3, fixture.RequestCount);
        Assert.Equal(identity, LinuxFileSystemHelper.ReadEntryIdentity(first));
        Assert.False(File.Exists(root.GetPath("data.bin")));
        Assert.Null(GogStagingEvidence.ReadId(root.RootPath, package));
        fixture.AllowRetry = true;
        var updates = new List<GogInstallerDownloadProgress>();
        var ready = await CreateService(client).DownloadInstallerPackageAsync(package, root.RootPath, new ProgressSink(updates.Add));
        Assert.Equal(4, fixture.RequestCount);
        Assert.Equal(identity, LinuxFileSystemHelper.ReadEntryIdentity(first));
        Assert.Equal("original", File.ReadAllText(first));
        Assert.Equal("new!body", File.ReadAllText(root.GetPath("data.bin")));
        Assert.Equal(8, updates.First().BytesDownloadedOverall);
        Assert.Equal(0, updates.First().NetworkBytesOverall);
        Assert.Equal(16, updates.Last().BytesDownloadedOverall);
        Assert.Equal(8, updates.Last().NetworkBytesOverall);
        Assert.NotNull(ready.LocalPayload);
        Assert.NotNull(await GogInstallerPayload.VerifyAsync(package, root.RootPath, ready.LocalPayload.Revision, default));
    }

    internal static async Task<int> RunRetryAfter416Async(string[] args)
    {
        using var environment = new EnvironmentVariableScope(("APPIMAGE", Path.Combine(args[1], "Retromind.AppImage")));
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var package = LoopbackPackage($"http://127.0.0.1:{int.Parse(args[3])}/installer", 8);
        var id = Guid.Parse(args[2]);
        var progress = new List<DownloadProgress>();
        var manager = StartRetryManager(Path.Combine(args[1], "queue", "downloads.json"), package, client, progress);
        try
        {
            CheckFailedJob(manager, id, package);
            await RetryFailedJobAsync(manager, id, progress);
            return 0;
        }
        finally
        {
            await manager.StopAsync();
            manager.Release();
        }
    }

    private static DownloadManagerService StartRetryManager(string path, GogInstallerPackage package,
        HttpClient client, List<DownloadProgress> progress, TaskCompletionSource? written = null)
    {
        var downloads = new GogQueuedDownloadService(CreateService(client));
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(new DownloadSettings(), (work, ct) => downloads.DownloadAsync(work with
        {
            Progress = value =>
            {
                progress.Add(value);
                work.Progress(value);
                if (value.Bytes == 4)
                    written?.TrySetResult();
            }
        }, package.GameId, package.Platform, null, null, ct, resolvedPackage: package),
            gogStagingTransfer: downloads.WithInstallerTransferAsync);
        return manager;
    }

    private static void CheckFailedJob(DownloadManagerService manager, Guid id, GogInstallerPackage package)
    {
        var job = Assert.Single(manager.Snapshot()).Job;
        Assert.Equal(id, job.Id);
        Assert.Equal(GogInstallerArchive.GetRevision(package), job.Revision);
        Assert.Equal(DownloadState.Failed, job.State);
        Assert.Equal(DownloadReason.NetworkFailure, job.Reason);
        Assert.False(job.PayloadReady);
        Assert.Null(job.PayloadRevision);
        Assert.Null(job.GogPlan);
        Assert.Equal(GogInstallerArchive.GetStagingDirectory(package), GogInstallerArchive.GetKnownStagingDirectory(job));
    }

    private static async Task RetryFailedJobAsync(DownloadManagerService manager, Guid id, List<DownloadProgress> progress)
    {
        Assert.True(manager.Change(id, DownloadAction.Retry));
        await WaitForQueue(manager, () => manager.Snapshot().Single().Job.State is
            DownloadState.Failed or DownloadState.InstallationPending);
        var job = Assert.Single(manager.Snapshot()).Job;
        Assert.True(job.State == DownloadState.InstallationPending, $"{job.State} ({job.Reason})");
        Assert.Equal(id, job.Id);
        Assert.True(job.PayloadReady);
        Assert.Equal(0, progress.First().Bytes);
        Assert.Equal(8, progress.Last().Bytes);
        Assert.All(progress, value => Assert.Equal(8, value.Total));
    }

    private sealed class Double416Fixture : IAsyncDisposable
    {
        private readonly LoopbackServer _server;
        public volatile bool AllowRetry;
        private int _requests;

        internal Double416Fixture() => _server = new LoopbackServer(RespondAsync);
        internal GogInstallerPackage Package => LoopbackPackage(_server.Uri("/installer"), 8);
        internal string OriginalUrl => _server.Uri("/original");
        internal int RequestCount => Requests.Length;

        private async Task RespondAsync(LoopbackRequest request, System.Net.Sockets.NetworkStream stream, CancellationToken ct)
        {
            if (request.Path == "/original")
                await SendAsync(stream, 200, "original", 8, ct);
            else if (Interlocked.Increment(ref _requests) == 1)
            {
                await SendAsync(stream, 200, "new!", 8, ct, ResumeETag);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            else if (AllowRetry)
                await SendAsync(stream, 200, "new!body", 8, ct, ResumeETag);
            else
                await SendAsync(stream, 416, "", 0, ct);
        }

        internal async Task<byte[]> SeedAsync(HttpClient client, string staging, Guid? id)
        {
            var old = LoopbackPackage(OriginalUrl, 8);
            await CreateService(client).DownloadInstallerPackageAsync(old, staging, null, null, null, default, queueJobId: id);
            return File.ReadAllBytes(GogInstallerPayload.ReceiptPath(staging, GogInstallerArchive.GetRevision(old)));
        }

        private LoopbackRequest[] Requests => _server.Requests.Where(r => r.Path == "/installer").ToArray();

        internal void CheckFailure(string staging, byte[]? original, Guid? id)
        {
            Assert.Equal(new (string?, string?)[] { (null, null), ("bytes=4-", ResumeETag), (null, null) },
                Requests.Select(r => (r.Range, r.IfRange)));
            var target = Path.Combine(staging, "setup.sh");
            Assert.False(File.Exists(target + ".part"));
            Assert.False(File.Exists(target + ".part.identity"));
            var receipt = GogInstallerPayload.ReceiptPath(staging, GogInstallerArchive.GetRevision(Package));
            if (original == null)
            {
                Assert.False(File.Exists(target));
                Assert.False(File.Exists(receipt));
            }
            else
            {
                Assert.Equal("original"u8.ToArray(), File.ReadAllBytes(target));
                Assert.Equal(original, File.ReadAllBytes(receipt));
            }
            var evidence = JsonSerializer.Deserialize<GogStagingEvidence>(
                File.ReadAllBytes(Path.Combine(staging, GogStagingEvidence.Name)))!;
            Assert.Equal(id, evidence.QueueJobId);
            Assert.Empty(evidence.Transfers!);
            Assert.Null(evidence.PayloadRevision);
            Assert.Null(GogStagingEvidence.ReadId(staging, Package, queueJobId: id));
        }

        internal async Task CheckSuccessAsync(string staging, string revision, Guid? id, int expectedRequests = 4)
        {
            Assert.Equal(expectedRequests, Requests.Length);
            Assert.Null(Requests.Last().Range);
            Assert.Null(Requests.Last().IfRange);
            var target = Path.Combine(staging, "setup.sh");
            Assert.Equal("new!body"u8.ToArray(), File.ReadAllBytes(target));
            Assert.False(File.Exists(target + ".part"));
            Assert.False(File.Exists(target + ".part.identity"));
            Assert.NotNull(await GogInstallerPayload.VerifyAsync(Package, staging, revision, default));
            Assert.NotNull(GogStagingEvidence.ReadId(staging, Package, revision, id));
        }

        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }
}
