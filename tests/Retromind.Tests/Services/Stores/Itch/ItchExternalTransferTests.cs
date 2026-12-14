using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchExternalTransferTests
{
    private const string Credential = "test-resolver-secret";
    private static readonly Uri Api = new("https://api.itch.io/");
    private static readonly Uri Archive = new("https://cdn.example/game.zip?signature=fixture-private-value");
    private static readonly ItchDownloadPlan Plan = new(42, Guid.NewGuid(), 201, null, Guid.NewGuid(), 1, 0, 0,
        null, SharedStagingOnly: true, ExternalDownload: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalResolverCanReturnJsonOrRedirectAndOnlyTheApiReceivesCredentials(bool redirected)
    {
        using var temp = new TemporaryDirectory();
        var workspace = StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath);
        var bytes = MakeZip(25);
        var requests = 0;
        var probeBytes = 0;
        using var api = ApiClient(_ => redirected ? Redirect(new Uri("https://cdn.example/forward")) : Resolve(Archive));
        using var external = new HttpClient(new Handler(request =>
        {
            RequireAnonymous(request);
            requests++;
            if (request.RequestUri!.AbsolutePath == "/forward")
                return Redirect(Archive);
            Assert.Equal(Archive, request.RequestUri);
            if (request.Headers.Range != null)
            {
                Assert.Equal("bytes=0-16383", request.Headers.Range.ToString());
                var inspected = new TrackedContent(bytes);
                inspected.ReadCount = count => probeBytes += count;
                return Full(bytes, stream: inspected);
            }
            return Full(bytes);
        }));
        var transfer = new ItchPackageTransfer(api, Api, external);
        await transfer.ProbeExternalArchiveAsync(Plan, 300, Credential, default);
        Assert.Equal(8, probeBytes); // Even a server ignoring Range cannot force a complete preflight read.
        Assert.Empty(Directory.EnumerateFiles(workspace.Path));
        var package = await transfer.DownloadAsync(workspace, Plan, 300, Credential, 0, _ => { }, default);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), package.Sha256);
        Assert.Equal(bytes, File.ReadAllBytes(temp.GetPath("package")));
        Assert.DoesNotContain("fixture-private-value", File.ReadAllText(temp.GetPath("package.json")));
        Assert.Equal(redirected ? 4 : 2, requests);
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("weak", false)]
    [InlineData("missing", false)]
    [InlineData("invalid", false)]
    [InlineData("changed-etag", false)]
    [InlineData("changed-query", false)]
    [InlineData("changed-origin", false)]
    [InlineData("wrong-range", true)]
    public async Task ExternalPartsResumeOnlyWithTheSameStrongValidatorAndExactResource(string scenario, bool requestsRange)
    {
        using var temp = new TemporaryDirectory();
        using var interrupt = new CancellationTokenSource();
        var workspace = StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath);
        var first = MakeZip(25);
        var replacement = MakeZip(67);
        var resumedBytes = scenario == "valid" ? first : replacement;
        var resumed = false;
        var ranges = 0;
        var changes = new List<string>();
        const int cutoff = 40;
        var current = Archive;
        using var api = ApiClient(_ => Redirect(current));
        using var external = new HttpClient(new Handler(request =>
        {
            RequireAnonymous(request);
            Assert.Equal(current, request.RequestUri);
            if (!resumed)
                return Full(first, stream: new InterruptedContent(first, cutoff, interrupt));
            if (request.Headers.Range == null)
            {
                var response = Full(resumedBytes, scenario switch { "weak" => "W/\"original\"", "missing" or "invalid" => null,
                    "changed-etag" => "\"changed\"", _ => "\"original\"" });
                if (scenario == "invalid")
                    response.Headers.TryAddWithoutValidation("ETag", "malformed-validator");
                return response;
            }
            ranges++;
            Assert.Equal($"bytes={cutoff}-", request.Headers.Range.ToString());
            Assert.Equal("\"original\"", request.Headers.IfRange?.EntityTag?.Tag);
            var start = scenario == "wrong-range" ? cutoff + 1 : cutoff;
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Headers = { ETag = new EntityTagHeaderValue("\"original\"") },
                Content = new ByteArrayContent(resumedBytes[start..])
                {
                    Headers = { ContentRange = new ContentRangeHeaderValue(start, resumedBytes.Length - 1, resumedBytes.Length) }
                }
            };
        }));
        var transfer = new ItchPackageTransfer(api, Api, external);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer.DownloadAsync(workspace, Plan, 300,
            Credential, 0, _ => { }, interrupt.Token));
        Assert.Equal(first[..cutoff], File.ReadAllBytes(temp.GetPath("package")));
        var partial = File.ReadAllText(temp.GetPath("partial.json"));
        Assert.DoesNotContain("fixture-private-value", partial);
        Assert.DoesNotContain(Credential, partial);
        resumed = true;
        if (scenario == "changed-query")
            current = new Uri("https://cdn.example/game.zip?signature=changed");
        if (scenario == "changed-origin")
            current = new Uri("https://other.example/game.zip?signature=fixture-private-value");
        await transfer.DownloadAsync(workspace, Plan, 300, Credential, 0, _ => { }, default, changes.Add);
        Assert.Equal(requestsRange ? 1 : 0, ranges);
        Assert.Equal(resumedBytes, File.ReadAllBytes(temp.GetPath("package")));
        Assert.Equal(scenario == "valid" ? 0 : 1, changes.Count);
    }

    [Theory]
    [InlineData("http://cdn.example/archive.zip")]
    [InlineData("https://127.0.0.1/archive.zip")]
    [InlineData("https://169.254.1.1/archive.zip")]
    [InlineData("https://[::ffff:192.168.0.20]/archive.zip")]
    [InlineData("https://[fd00::1]/archive.zip")]
    [InlineData("https://download.local/archive.zip")]
    [InlineData("https://username@cdn.example/archive.zip")]
    [InlineData("https://cdn.example/archive.zip?api_key=%74est-resolver-secret")]
    [InlineData("https://cdn.example/archive.zip?opaque=%2574est-resolver-secret")]
    [InlineData("https://cdn.example/archive.zip?download_key_id=300")]
    [InlineData("https://api.itch.io/another-endpoint")]
    public async Task UnsafeRedirectsAreRejectedBeforeAnotherRequest(string address)
    {
        using var api = ApiClient(_ => Redirect(Archive));
        var requested = 0;
        using var external = new HttpClient(new Handler(request =>
        {
            RequireAnonymous(request);
            Assert.Equal(1, ++requested);
            return Redirect(new Uri(address));
        }));
        var transfer = new ItchPackageTransfer(api, Api, external);
        var error = await Assert.ThrowsAsync<ItchException>(() => transfer.ProbeExternalArchiveAsync(Plan, 300, Credential, default));
        Assert.Equal(ItchFailure.ExternalUnsafeAddress, error.Failure);
        Assert.Equal(1, requested);
    }

    [Theory]
    [InlineData("text/html", 200, (int)ItchFailure.ExternalBrowserRequired)]
    [InlineData("application/json", 200, (int)ItchFailure.ExternalBrowserRequired)]
    [InlineData("application/octet-stream", 200, (int)ItchFailure.ExternalUnsupportedArchive)]
    [InlineData("text/html", 401, (int)ItchFailure.ExternalBrowserRequired)]
    [InlineData("text/html", 429, (int)ItchFailure.ExternalBrowserRequired)]
    public async Task ABrowserOrUnknownResponseIsNeverCopiedAsAPackage(string mediaType, int status, int failure)
    {
        using var temp = new TemporaryDirectory();
        var workspace = StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath);
        using var api = ApiClient(_ => Redirect(Archive));
        var requests = 0;
        using var external = new HttpClient(new Handler(request =>
        {
            RequireAnonymous(request);
            requests++;
            Assert.Equal(Archive, request.RequestUri);
            return new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent("{\"url\":\"https://other.example/should-not-be-requested\"}", null, mediaType)
            };
        }));
        var transfer = new ItchPackageTransfer(api, Api, external);
        var probe = await Assert.ThrowsAsync<ItchException>(() => transfer.ProbeExternalArchiveAsync(Plan, 300, Credential, default));
        var download = await Assert.ThrowsAsync<ItchException>(() => transfer.DownloadAsync(workspace, Plan, 300, Credential, 0, _ => { }, default));
        Assert.Equal((ItchFailure)failure, probe.Failure);
        Assert.Equal(probe.Failure, download.Failure);
        Assert.Equal(2, requests);
        var package = new FileInfo(temp.GetPath("package"));
        Assert.True(!package.Exists || package.Length == 0);
    }

    [Fact]
    public async Task APageDisguisedAsABinaryStillRequiresTheBrowser()
    {
        using var api = ApiClient(_ => Redirect(Archive));
        using var external = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("\ufeff  <!DOCTYPE html><html>", System.Text.Encoding.UTF8, "application/octet-stream")
        }));
        var transport = new ItchPackageTransfer(api, Api, external);
        Assert.Equal(ItchFailure.ExternalBrowserRequired, (await Assert.ThrowsAsync<ItchException>(() =>
            transport.ProbeExternalArchiveAsync(Plan, 300, Credential, default))).Failure);
    }

    [Fact]
    public void DnsAnswersMustBePublicAndMayNotPointAtAnAddressOfTheLocalMachine()
    {
        var publicAddress = IPAddress.Parse("1.1.1.1");
        var publicIpv6 = IPAddress.Parse("2606:4700:4700::1111");
        ItchExternalHttp.RequirePublicAddresses([publicAddress, publicIpv6], []);
        foreach (var address in new[] { "0.0.0.0", "100.64.1.1", "192.168.1.1", "198.19.1.1", "::1", "fe80::a",
                     "::ffff:127.0.0.1", "64:ff9b::a00:1", "2002:7f00:1::1", "3fff::123" })
            Assert.Equal(ItchFailure.ExternalUnsafeAddress, Assert.Throws<ItchException>(() =>
                ItchExternalHttp.RequirePublicAddresses([publicAddress, IPAddress.Parse(address)], [])).Failure);
        Assert.Throws<ItchException>(() => ItchExternalHttp.RequirePublicAddresses([publicAddress], [(publicAddress, 32)]));
        Assert.Throws<ItchException>(() => ItchExternalHttp.RequirePublicAddresses([publicIpv6],
            [(IPAddress.Parse("2606:4700:4700::4321"), 64)]));
    }

    [Fact]
    public async Task QueuedExternalPackageResumesAfterManualAndGameplayPausesAndPublishesAnExternalReceipt()
    {
        using var temp = new TemporaryDirectory();
        using var env = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var target = Path.Combine(temp.CreateDirectory("selected"), "Fixture");
        var host = new ItchHostState(temp.GetPath("host"), temp.GetPath("State"));
        Guid session;
        using (var state = host.Open())
        {
            session = state.DownloadSession();
            ItchDownloadCredentialTests.CreateProfile(state.Database);
        }
        var blocked = Channel.CreateUnbounded<int>();
        var ranges = new List<long>();
        var payload = MakeZip(25, launchMarker: true);
        var resumed = false;
        var allowCompletion = false;
        using var api = new HttpClient(new Handler(request =>
        {
            Assert.Equal(new Uri(Api, "uploads/201/download?download_key_id=300"), request.RequestUri);
            Assert.Equal(new AuthenticationHeaderValue("Bearer", "fixture-transfer-key"), request.Headers.Authorization);
            return Resolve(Archive);
        }));
        using var external = new HttpClient(new Handler(request =>
        {
            RequireAnonymous(request);
            if (request.Headers.Range?.Ranges.Single().From is not { } offset)
                return Full(payload, stream: resumed ? null : new PausedBody(payload, 0, blocked.Writer));
            ranges.Add(offset);
            Assert.Equal("\"original\"", request.Headers.IfRange?.EntityTag?.Tag);
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Headers = { ETag = new EntityTagHeaderValue("\"original\"") },
                Content = new StreamContent(allowCompletion ? new MemoryStream(payload[(int)offset..]) :
                    new PausedBody(payload[(int)offset..], (int)offset, blocked.Writer))
                {
                    Headers = { ContentRange = new ContentRangeHeaderValue(offset, payload.Length - 1, payload.Length),
                        ContentLength = payload.Length - offset }
                }
            };
        }));
        var provider = new ItchProvider(host, new ItchOAuth(api, (_, _) => throw new InvalidOperationException()),
            (_, _) => Task.FromResult<IItchButler>(new FakeButler((method, _, _) =>
                Task.FromResult(JsonSerializer.SerializeToElement<object>(method switch
                {
                    ItchRpcMethod.Profiles => new { profiles = new[] { new { id = 42, lastConnected = "before" } } },
                    ItchRpcMethod.UseSavedLogin => new { profile = new { id = 42, lastConnected = "after" } },
                    ItchRpcMethod.Ownership => new { downloadKeyId = 300L, source = "download_key" },
                    ItchRpcMethod.Game => new { game = new { id = 101, type = "default" } },
                    ItchRpcMethod.Uploads => new { uploads = new[] { new { id = 201, storage = "external", host = "cdn.example",
                        filename = "game.zip", platforms = new { linux = "amd64" } } } },
                    _ => throw new InvalidOperationException("Unexpected change to the itch.io account.")
                })))), new ItchPackageTransfer(api, Api, external));
        var selection = new ItchPackageSelection(42, session,
            new ItchUpload(201, null, "game.zip", payload.Length, null, true, false, ItchUploadStatus.External, Host: "cdn.example"), "linux");
        var plan = ItchDownloadPlan.Create(temp.RootPath, selection, null, target) with { ExternalDownload = true };
        var item = new MediaItem { Id = "fixture" };
        item.CustomFields[CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Itch;
        item.CustomFields[CustomFieldKeyHelper.StoreGameId] = "101";
        var node = new MediaNode("Test") { Items = [item] };
        var workspace = new DesktopStoreWorkspace(new(), () => null, () => null, () => [node], () => false, () => false,
            _ => { }, _ => node, _ => null, () => Task.FromResult(true), () => { }, () => { }, () => { },
            _ => Task.CompletedTask, (_, _) => Task.CompletedTask);
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(temp.GetPath("downloads.json"), errors, TimeProvider.System, itchDataRoot: temp.RootPath);
        var workflow = new DesktopItchWorkflow(workspace, provider, null, manager, errors);
        manager.Start(new() { GameplayDownloads = GameplayDownloadMode.PauseForSelected },
            (execution, ct) => workflow.ExecuteInstallAsync(item, execution, ct));
        try
        {
            Assert.True(manager.Enqueue(item.Id, DownloadStore.Itch, DownloadKind.Installation, platform: "linux", storeGameId: "101", itch: plan));
            Assert.Equal(48, await blocked.Reader.ReadAsync(timeout.Token));
            var job = Assert.Single(manager.Snapshot()).Job;
            Assert.True(manager.Change(job.Id, DownloadAction.Pause));
            await WaitFor(DownloadState.Paused);
            resumed = true;
            Assert.True(manager.Change(job.Id, DownloadAction.Resume));
            Assert.Equal(96, await blocked.Reader.ReadAsync(timeout.Token));
            using (manager.BeginGameplaySession(selected: true))
            {
                await WaitFor(DownloadState.Queued);
                allowCompletion = true;
            }
            await WaitFor(DownloadState.Completed);
            Assert.Equal([48L, 96L], ranges);
            var completed = Assert.Single(manager.Snapshot()).Job;
            var operation = new ItchInstallation(temp.RootPath, completed);
            var receipt = Assert.IsType<ItchInstallReceipt>(operation.Recover(operation.Target()));
            Assert.Equal(ItchPackageOrigin.ExternalDownload, receipt.PackageOrigin);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)), receipt.Sha256);
            Assert.Equal(nameof(ItchPackageOrigin.ExternalDownload), item.CustomFields[CustomFieldKeyHelper.StoreItchPackageOrigin]);
            Assert.True(File.Exists(Path.Combine(target, "run.sh")));
            var launcher = new LauncherService(temp.RootPath, workspace.Settings, new LaunchLogService(temp.GetPath("launch-logs")));
            var launch = await launcher.LaunchAsync(item, nodePath: ["Fixture"], recordStatistics: false, cancellationToken: timeout.Token);
            Assert.True(launch.IsStarted);
            var marker = Path.Combine(target, "runtime-marker");
            while (!File.Exists(marker) || new FileInfo(marker).Length == 0)
                await Task.Delay(10, timeout.Token);
            Assert.Equal("external-fixture", File.ReadAllText(marker));
            Assert.Empty(errors.WarningsAndErrors);
        }
        finally
        {
            await manager.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            manager.Release();
        }

        async Task WaitFor(DownloadState desired)
        {
            while (Assert.Single(manager.Snapshot()).Job is { } job &&
                   (job.State != desired || manager.GetFinishingInterruption(job.Id) != null))
            {
                Assert.NotEqual(DownloadState.Failed, job.State);
                await Task.Delay(10, timeout.Token);
            }
        }
    }

    private static HttpClient ApiClient(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(new Handler(request =>
    {
        Assert.Equal(new Uri(Api, "uploads/201/download?download_key_id=300"), request.RequestUri);
        Assert.Equal(new AuthenticationHeaderValue("Bearer", Credential), request.Headers.Authorization);
        return respond(request);
    }));

    private static void RequireAnonymous(HttpRequestMessage request)
    {
        Assert.Null(request.Headers.Authorization);
        Assert.Null(request.Headers.ProxyAuthorization);
        Assert.Null(request.Headers.Referrer);
        Assert.False(request.Headers.Contains("Cookie"));
        Assert.DoesNotContain(Credential, request.RequestUri!.AbsoluteUri);
        Assert.DoesNotContain("download_key_id", request.RequestUri.AbsoluteUri);
    }

    private static HttpResponseMessage Resolve(Uri uri) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { url = uri.AbsoluteUri }), null, "application/json")
    };

    private static HttpResponseMessage Redirect(Uri uri) => new(HttpStatusCode.Found) { Headers = { Location = uri } };

    private static HttpResponseMessage Full(byte[] bytes, string? etag = "\"original\"", Stream? stream = null)
    {
        var content = new StreamContent(stream ?? new MemoryStream(bytes))
        {
            Headers = { ContentLength = bytes.Length, ContentType = new MediaTypeHeaderValue("application/zip") }
        };
        return new(HttpStatusCode.OK) { Content = content, Headers = { ETag = etag == null ? null : EntityTagHeaderValue.Parse(etag) } };
    }

    internal static byte[] MakeZip(byte value, bool launchMarker = false)
    {
        using var data = new MemoryStream();
        using (var zip = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var entry = zip.CreateEntry("run.sh").Open())
                entry.Write(launchMarker ? "#!/bin/sh\nprintf external-fixture > runtime-marker\n"u8 : "#!/bin/sh\nexit 0\n"u8);
            using var payload = zip.CreateEntry("payload", CompressionLevel.NoCompression).Open();
            payload.Write(Enumerable.Repeat(value, 2048).ToArray());
        }
        return data.ToArray();
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class TrackedContent(byte[] bytes) : MemoryStream(bytes)
    {
        internal Action<int>? ReadCount { get; set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = Read(buffer.Span);
            ReadCount?.Invoke(count);
            return ValueTask.FromResult(count);
        }
    }

    private sealed class InterruptedContent(byte[] bytes, int cutoff, CancellationTokenSource interrupt) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= cutoff)
                interrupt.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, cutoff - (int)Position)], cancellationToken);
        }
    }

    private sealed class PausedBody(byte[] bytes, int offset, ChannelWriter<int> blocked) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            const int chunk = 48;
            if (Position == chunk)
            {
                await blocked.WriteAsync(offset + chunk, cancellationToken);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk - (int)Position)], cancellationToken);
        }
    }
}
