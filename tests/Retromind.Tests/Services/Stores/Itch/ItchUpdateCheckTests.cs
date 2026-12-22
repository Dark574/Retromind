using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchUpdateCheckTests
{
    private static readonly Uri Api = new("https://api.itch.io/");
    private const string Revision = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Wharf = """
        {"id":201,"storage":"build","filename":"opaque","channelName":"linux-stable","platforms":{"linux":"amd64"},
         "build":{"id":45,"uploadId":201,"state":"completed"}}
        """;
    private const string Classic = """
        {"id":201,"storage":"hosted","filename":"game.zip","size":4096,"updatedAt":"2026-11-01T10:00:00Z",
         "platforms":{"linux":"amd64"}}
        """;

    [Theory]
    [InlineData(44, (int)ItchUpdateState.Unverified)]
    [InlineData(45, (int)ItchUpdateState.Current)]
    [InlineData(46, (int)ItchUpdateState.Unverified)]
    public void WharfComparesOnlyTheInstalledUploadPlatformAndChannel(long installed, int expected)
    {
        var upload = Parse(Wharf);
        var receipt = Receipt(build: installed) with { InstalledUpload = ItchInstalledUpload.Capture(upload, 23, null) };
        var result = ItchUpdateResult.Compare(receipt, upload);
        Assert.Equal((ItchUpdateState)expected, result.State);
        Assert.Equal(installed, result.InstalledBuild);
        Assert.Equal(45L, result.AvailableBuild);
        Assert.Equal(ItchUpdateState.UploadUnavailable, ItchUpdateResult.Compare(receipt, upload with { Id = 202 }).State);
        Assert.Equal(ItchUpdateState.UploadUnavailable, ItchUpdateResult.Compare(receipt, upload with { Linux = false, Windows = true }).State);
        Assert.Equal(ItchUpdateState.UploadUnavailable, ItchUpdateResult.Compare(receipt, upload with { ChannelName = "linux-beta" }).State);
        Assert.Equal(ItchUpdateState.Unverified, ItchUpdateResult.Compare(receipt, upload with { Status = ItchUploadStatus.BuildUnavailable }).State);
    }

    [Fact]
    public void ClassicCatalogMetadataAndScopedValidatorsHaveDifferentEvidence()
    {
        var upload = Parse(Classic);
        var first = new ItchPackageTransfer.PartialIdentity("object-identity", "etag-first", 4096);
        var old = Receipt();
        var receipt = old with { InstalledUpload = ItchInstalledUpload.Capture(upload, 4096, first) };
        Assert.Equal(ItchUpdateState.Unverified, ItchUpdateResult.Compare(old, upload).State);
        Assert.Equal(ItchUpdateState.Current, ItchUpdateResult.Compare(receipt, upload, first).State);
        Assert.Equal(ItchUpdateState.MetadataChanged, ItchUpdateResult.Compare(receipt, upload, first with { Validator = "etag-next" }).State);
        Assert.Equal(ItchUpdateState.MetadataChanged, ItchUpdateResult.Compare(receipt, upload, first with { Length = 5000 }).State);
        Assert.Equal(ItchUpdateState.Unverified, ItchUpdateResult.Compare(receipt, upload, first with { Resource = "different-object" }).State);
        Assert.Equal(ItchUpdateState.MetadataChanged, ItchUpdateResult.Compare(receipt, upload with { Size = 5000 }).State);
        Assert.Equal(ItchUpdateState.MetadataChanged, ItchUpdateResult.Compare(receipt,
            upload with { UpdatedAt = upload.UpdatedAt!.Value.AddDays(1) }).State);
        Assert.Equal(ItchUpdateState.Current, ItchUpdateResult.Compare(receipt, upload with { Filename = "renamed.zip" }, first).State);
        Assert.Equal(ItchUpdateState.Unverified, ItchUpdateResult.Compare(receipt, Parse(Wharf) with { ChannelName = null }).State);
    }

    [Fact]
    public async Task BatchReadsOncePerGameIncludingOldReceiptsAndDoesNotProbeManualPackages()
    {
        using var root = new TemporaryDirectory();
        var targets = new[]
        {
            Install(root, "current", Receipt(build: 45)),
            Install(root, "earlier", Receipt(build: 44)),
            Install(root, "other-upload", Receipt(build: 500) with { Upload = 202 }),
            Install(root, "manual", Receipt(build: 44) with { PackageOrigin = ItchPackageOrigin.ManualFile }),
            Install(root, "external", Receipt() with { PackageOrigin = ItchPackageOrigin.ExternalDownload }),
            Install(root, "removed", Receipt(game: "102", build: 50)),
            Install(root, "inaccessible", Receipt(game: "103", build: 50)),
            Install(root, "bad-reply", Receipt(game: "104", build: 50))
        };
        var started = 0;
        var stopped = 0;
        var calls = new List<long>();
        using var http = new HttpClient(new HttpStub(_ => throw new InvalidOperationException("Unexpected artifact request.")));
        var provider = Provider(root, http, data =>
        {
            Assert.True(data.GetProperty("fresh").GetBoolean());
            var game = data.GetProperty("gameId").GetInt64();
            calls.Add(game);
            return game switch
            {
                101 => JsonSerializer.SerializeToElement(new { uploads = new[] { ParseJson(Wharf) } }),
                102 => JsonSerializer.SerializeToElement(new { uploads = (object?)null }), // Butler's empty slice
                103 => throw new ItchException(ItchFailure.Forbidden),
                _ => JsonSerializer.SerializeToElement(new { })
            };
        }, () => started++, () => stopped++);
        var progress = new List<(int Checked, int Total, long? Current)>();
        var result = await provider.CheckInstalledUploadsAsync(root.RootPath, targets, default,
            (completed, total, target) => progress.Add((completed, total, target?.GameId)));
        Assert.Equal(1, started);
        Assert.Equal(1, stopped);
        Assert.Equal(new long[] { 101, 102, 103, 104 }, calls);
        Assert.Equal([(2, 8, null), (2, 8, 101L), (5, 8, 102L), (6, 8, 103L), (7, 8, 104L), (8, 8, null)], progress);
        Assert.Equal(new[] { ItchUpdateState.Current, ItchUpdateState.Unverified, ItchUpdateState.UploadUnavailable,
            ItchUpdateState.ManualPackage, ItchUpdateState.ExternalPackage, ItchUpdateState.UploadUnavailable,
            ItchUpdateState.AccessDenied, ItchUpdateState.Failed }, targets.Select(target => result[target].State));
        Assert.Equal(Revision, targets[1].ReadReceipt(root.RootPath)?.Sha256);
    }

    [Theory]
    [InlineData("offline", (int)ItchUpdateState.Offline)]
    [InlineData("stale", (int)ItchUpdateState.Offline)]
    [InlineData("rate-limit", (int)ItchUpdateState.RateLimited)]
    [InlineData("login", (int)ItchUpdateState.SignInRequired)]
    public async Task OfflineOrFailedProviderChecksNeverReportCurrentOrTryMoreGames(string scenario, int expected)
    {
        using var root = new TemporaryDirectory();
        var targets = new[] { Install(root, "first", Receipt(build: 45)), Install(root, "second", Receipt(game: "102", build: 45)) };
        var calls = 0;
        using var http = new HttpClient(new HttpStub(_ => throw new InvalidOperationException()));
        var provider = Provider(root, http, _ =>
        {
            calls++;
            return scenario switch
            {
                "stale" => JsonSerializer.SerializeToElement(new { stale = true, uploads = new[] { ParseJson(Wharf) } }),
                "rate-limit" => throw new ItchException(ItchFailure.RateLimited),
                _ => throw new ItchException(ItchFailure.InvalidCredentials)
            };
        }, online: scenario != "offline");
        var result = await provider.CheckInstalledUploadsAsync(root.RootPath, targets, default);
        Assert.All(result.Values, value => Assert.Equal((ItchUpdateState)expected, value.State));
        Assert.Equal(scenario == "offline" ? 0 : 1, calls);
    }

    [Theory]
    [InlineData("changed", (int)ItchUpdateState.MetadataChanged)]
    [InlineData("weak", (int)ItchUpdateState.Unverified)]
    [InlineData("full-response", (int)ItchUpdateState.Unverified)]
    [InlineData("bad-range", (int)ItchUpdateState.Unverified)]
    [InlineData("new-resource", (int)ItchUpdateState.Unverified)]
    public async Task ClassicProbeRequestsOneByteAndNeverOpensTheResponseBody(string scenario, int expected)
    {
        using var root = new TemporaryDirectory();
        var uploaded = new Uri("https://cdn.example/game.zip");
        var previous = new ItchPackageTransfer.PartialIdentity(StoreInstallationReceipt.Hash(uploaded.AbsoluteUri),
            StoreInstallationReceipt.Hash("\"old-etag\""), 4096);
        var receipt = Receipt() with { InstalledUpload = ItchInstalledUpload.Capture(Parse(Classic), 4096, previous) };
        var installed = new[] { Install(root, "a", receipt), Install(root, "b", receipt) };
        var resolverCalls = 0;
        var cdnCalls = 0;
        using var http = new HttpClient(new HttpStub(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("bytes=0-0", request.Headers.Range?.ToString());
            if (request.RequestUri!.Host == Api.Host)
            {
                resolverCalls++;
                Assert.Equal("fixture-transfer-key", request.Headers.Authorization?.Parameter);
                return new(HttpStatusCode.Redirect)
                {
                    Headers = { Location = scenario == "new-resource" ? new Uri("https://cdn.example/replaced.zip") : uploaded }
                };
            }
            cdnCalls++;
            Assert.Null(request.Headers.Authorization);
            var content = new UnreadableContent();
            if (scenario != "full-response")
                content.Headers.ContentRange = new ContentRangeHeaderValue(0, scenario == "bad-range" ? 1 : 0, 4096);
            return new(scenario == "full-response" ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = content,
                Headers = { ETag = new EntityTagHeaderValue("\"new-etag\"", isWeak: scenario == "weak") }
            };
        }));
        var provider = Provider(root, http, _ => JsonSerializer.SerializeToElement(new { uploads = new[] { ParseJson(Classic) } }));
        var result = await provider.CheckInstalledUploadsAsync(root.RootPath, installed, default);
        Assert.All(installed, target => Assert.Equal((ItchUpdateState)expected, result[target].State));
        Assert.Equal(1, resolverCalls);
        Assert.Equal(1, cdnCalls);
    }

    [Fact]
    public async Task ExcludedInstallIsSkippedAndConfirmedItchUpdatesCannotBeSelectedOrQueued()
    {
        using var root = new TemporaryDirectory();
        var receipt = Receipt(build: 44) with { Item = "excluded" };
        var target = Install(root, "excluded", receipt);
        var item = Item(target.StoredPath, receipt);
        var node = new MediaNode("Test") { Items = [item] };
        var workspace = new DesktopStoreWorkspace(new(), () => null, () => null, () => [node], () => false, () => false,
            _ => { }, _ => node, _ => null, () => Task.FromResult(true), () => { }, () => { }, () => { },
            _ => Task.CompletedTask, (_, _) => Task.CompletedTask);
        using var http = new HttpClient(new HttpStub(_ => throw new InvalidOperationException()));
        var provider = Provider(root, http, _ => throw new InvalidOperationException("Excluded item contacted Butler."),
            start: () => throw new InvalidOperationException("Excluded item started Butler."));
        var workflow = new DesktopDownloadWorkflow(workspace, null!, null!, null!, null!, new RecordingErrorService(),
            itch: new DesktopItchWorkflow(workspace, provider, null, null!, null!));
        workflow.SetExcluded(item, true);
        Assert.True(CustomFieldKeyHelper.IsExcludedFromAutomaticUpdates(item.CustomFields));
        var model = new DownloadUpdatesViewModel(async (_, ct) => new([], ItchChecks:
            (await workflow.CheckItchUpdatesAsync([item], force: true, ct)).Concat([
                new ItchUpdateCheckRow("A different game", new(ItchUpdateState.Available, 44, 45))]).ToArray()),
            (_, _, _) => throw new InvalidOperationException("itch.io detection queued an update."));

        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(() => model.Check.ExecuteAsync(null));
        Assert.Equal(2, model.GameRows.Count);
        Assert.All(model.GameRows, row => Assert.False(row.CanQueue));
        Assert.False(model.CanSelectGames);
        model.GameRows[0].Marked = true;
        model.AllGamesMarked = true;
        Assert.False(model.SelectAll.CanExecute(null));
        Assert.False(model.QueueSelected.CanExecute(null));
        Assert.Equal(0, model.SelectedCount);
        workflow.SetExcluded(item, false);
        Assert.False(CustomFieldKeyHelper.IsExcludedFromAutomaticUpdates(item.CustomFields));
        Assert.True(DesktopDownloadWorkflow.IsItchCheckDue(item, DateTimeOffset.UtcNow, TimeSpan.FromHours(24)));
    }

    [Fact]
    public async Task MissingOrMismatchedReceiptCannotTriggerProviderRequests()
    {
        using var root = new TemporaryDirectory();
        var receipt = Receipt();
        var target = Install(root, "one", receipt);
        var wrongItem = target with { Installation = target.Installation with { ItemId = "wrong" } };
        var missingFolder = target with { StoredPath = "gone" };
        using var http = new HttpClient(new HttpStub(_ => throw new InvalidOperationException()));
        var provider = Provider(root, http, _ => throw new InvalidOperationException(), start: () => throw new InvalidOperationException());
        var results = await provider.CheckInstalledUploadsAsync(root.RootPath, [wrongItem, missingFolder], default);
        Assert.All(results.Values, result => Assert.Equal(ItchUpdateState.ReceiptUnavailable, result.State));
    }

    private static ItchProvider Provider(TemporaryDirectory root, HttpClient http, Func<JsonElement, JsonElement> uploads,
        Action? start = null, Action? stop = null, bool online = true)
    {
        var state = new ItchHostState(root.GetPath("host"), root.GetPath("portable"));
        using (var workspace = state.Open())
        {
            workspace.PrepareSession();
            ItchDownloadCredentialTests.CreateProfile(workspace.Database);
        }
        return new(state, new ItchOAuth(http, (_, _) => throw new InvalidOperationException()), (_, _) =>
        {
            start?.Invoke();
            return Task.FromResult<IItchButler>(new FakeButler((method, parameters, _) => Task.FromResult(method switch
            {
                ItchRpcMethod.Profiles => JsonSerializer.SerializeToElement(new { profiles = new[] { new { id = 42, lastConnected = "saved" } } }),
                ItchRpcMethod.UseSavedLogin => JsonSerializer.SerializeToElement(new { profile = new { id = 42, lastConnected = online ? "new" : "saved" } }),
                ItchRpcMethod.Uploads => uploads(parameters),
                ItchRpcMethod.Ownership => JsonSerializer.SerializeToElement(new { downloadKeyId = 303 }),
                ItchRpcMethod.Game => JsonSerializer.SerializeToElement(new { game = new { id = 101, type = "default" } }),
                _ => throw new InvalidOperationException($"Unexpected request {method}")
            }), stop));
        }, new ItchPackageTransfer(http, Api));
    }

    private static ItchUpdateTarget Install(TemporaryDirectory root, string name, ItchInstallReceipt receipt)
    {
        receipt = receipt with { Item = name };
        root.CreateFile($"{name}/{ItchPackageExtractor.ReceiptName}", JsonSerializer.Serialize(receipt));
        return ItchUpdateTarget.Capture(Item(name, receipt))!;
    }

    private static MediaItem Item(string path, ItchInstallReceipt receipt) => new()
    {
        Id = receipt.Item, Title = receipt.Item,
        CustomFields = new()
        {
            [CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Itch,
            [CustomFieldKeyHelper.StoreGameId] = receipt.Game!,
            [CustomFieldKeyHelper.StoreInstallationReceipt] = receipt.Job.ToString("N"),
            [CustomFieldKeyHelper.StoreInstallPath] = path,
            [CustomFieldKeyHelper.StoreInstallPlatform] = receipt.Platform,
            [CustomFieldKeyHelper.StoreInstalledVersion] = receipt.Sha256
        }
    };

    private static ItchInstallReceipt Receipt(string game = "101", long? build = null) =>
        new(Guid.NewGuid(), "game", game, 201, build, "linux", Revision, new ItchLaunchTarget("game", "", []));

    private static ItchUpload Parse(string json) => ItchUpload.Parse(ParseJson(json));
    private static JsonElement ParseJson(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private sealed class HttpStub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class UnreadableContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("Update detection tried to read package bytes.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
