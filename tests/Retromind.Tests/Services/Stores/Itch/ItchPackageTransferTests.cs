using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchPackageTransferTests
{
    [Theory]
    [InlineData("stable", 1, null)]
    [InlineData("renewed-signature", 1, null)]
    [InlineData("expired-signature", 1, null)]
    [InlineData("changed", 0, "ETag changed")]
    [InlineData("missing", 0, "strong ETag")]
    [InlineData("weak", 0, "strong ETag")]
    [InlineData("bad-range", 1, "byte offset and package size")]
    [InlineData("bad-range-total", 1, "byte offset and package size")]
    [InlineData("ignored-range", 1, "HTTP 200")]
    [InlineData("rejected-range", 1, "HTTP 416")]
    [InlineData("changed-resource", 0, "artifact resource changed")]
    [InlineData("changed-version-id", 0, "artifact resource changed")]
    [InlineData("changed-part-number", 0, "artifact resource changed")]
    [InlineData("changed-unknown-selector", 0, "artifact resource changed")]
    [InlineData("changed-host", 0, "artifact resource changed")]
    [InlineData("unknown-signing-host", 0, "artifact resource changed")]
    [InlineData("duplicate-signature", 0, "artifact resource changed")]
    [InlineData("changed-length", 0, "package size changed")]
    [InlineData("changed-during-range", 1, "original strong ETag")]
    [InlineData("redirect-during-range", 1, "different artifact resource")]
    public async Task ResumptionNeverMixesRevisions(string scenario, int expectedRanges, string? restartReason)
    {
        using var temp = new TemporaryDirectory();
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath);
        var plan = new ItchDownloadPlan(42, Guid.NewGuid(), 201, null, Guid.NewGuid(), 1, 0, 0, null);
        var expectedA = Enumerable.Repeat((byte)'A', 25).ToArray();
        var expectedB = restartReason == null ? expectedA : Enumerable.Repeat((byte)'B', scenario == "changed-length" ? 26 : 25).ToArray();
        var first = true;
        var ranges = 0;
        var resolutions = 0;
        var seenExpired = false;
        var reports = new List<string>();
        var progress = new List<long>();
        const string credential = "synthetic-itch-test-key";
        using var http = new HttpClient(new Handler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.itch.io")
            {
                Assert.Equal(new AuthenticationHeaderValue("Bearer", credential), request.Headers.Authorization);
                Assert.Equal("/uploads/201/download", uri.AbsolutePath);
                Assert.Equal("?download_key_id=300", uri.Query);
                return Redirect(ArtifactUri(++resolutions));
            }

            Assert.Null(request.Headers.Authorization);
            var delayedChange = scenario is "changed-during-range" or "redirect-during-range";
            var range = request.Headers.Range?.Ranges.Single();
            var contents = first || delayedChange && range == null && ranges == 0 ? expectedA : expectedB;
            var revised = (scenario == "changed" || scenario == "changed-during-range" && contents == expectedB) && !first;
            var tag = scenario == "missing" ? null : new EntityTagHeaderValue(revised ? "\"two\"" : "\"one\"", scenario == "weak");
            if (range == null)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = first ? new StreamContent(new InterruptedBody(contents)) : new ByteArrayContent(contents),
                    Headers = { ETag = tag },
                }.WithLength(contents.Length);
            }

            Assert.Equal(new EntityTagHeaderValue("\"one\""), request.Headers.IfRange?.EntityTag);
            if (scenario == "expired-signature" && resolutions == 2)
            {
                seenExpired = true;
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            if (scenario == "redirect-during-range" && uri.AbsolutePath == "/object")
                return Redirect(ArtifactUri(resolutions, "/other-object"));
            ranges++;
            var offset = (int)range.From!.Value;
            Assert.Equal(8, offset);
            if (scenario == "ignored-range")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(contents) };
            if (scenario == "rejected-range")
                return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(contents[offset..]),
                Headers = { ETag = tag }
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(scenario == "bad-range" ? offset - 1 : offset,
                contents.Length - 1, scenario == "bad-range-total" ? contents.Length + 1 : contents.Length);
            return response;
        }));
        var transfer = new ItchPackageTransfer(http, new Uri("https://api.itch.io/"));

        var stopped = await Assert.ThrowsAsync<ItchException>(() => transfer.DownloadAsync(directory, plan, 300,
            credential, 0, _ => { }, CancellationToken.None, reports.Add));
        Assert.Equal(ItchFailure.Offline, stopped.Failure);
        Assert.Equal(expectedA[..8], await File.ReadAllBytesAsync(temp.GetPath("package")));
        if (scenario is "missing" or "weak")
            Assert.False(File.Exists(temp.GetPath("partial.json")));
        else
            AssertSafe(await File.ReadAllTextAsync(temp.GetPath("partial.json")));

        first = false;
        var result = await transfer.DownloadAsync(directory, plan, 300, credential, 0, value => progress.Add(value.Bytes),
            CancellationToken.None, reports.Add);
        Assert.Equal(expectedB, await File.ReadAllBytesAsync(temp.GetPath("package")));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expectedB)), result.Sha256);
        Assert.Equal(expectedRanges, ranges);
        Assert.Equal(scenario == "expired-signature", seenExpired);
        Assert.Equal(restartReason == null ? 8 : 0, progress[0]);
        Assert.False(File.Exists(temp.GetPath("partial.json")));
        AssertSafe(await File.ReadAllTextAsync(temp.GetPath("package.json")));
        if (restartReason == null)
            Assert.Empty(reports);
        else
        {
            var report = Assert.Single(reports);
            Assert.Contains(restartReason, report);
            AssertSafe(report);
        }

        Uri ArtifactUri(int issuance, string resource = "/object")
        {
            if (scenario == "stable")
                return new Uri("https://files.itch.zone/object");
            if (scenario == "changed-resource" && !first)
                resource = "/other-object";
            var host = scenario == "unknown-signing-host" || scenario == "changed-host" && !first ? "files.itch.zone" : MirrorHost;
            var parameters = $"versionId={(!first && scenario == "changed-version-id" ? 2 : 1)}&" +
                             $"partNumber={(!first && scenario == "changed-part-number" ? 2 : 1)}&" +
                             $"selector={(!first && scenario == "changed-unknown-selector" ? 2 : 1)}";
            if (scenario == "duplicate-signature")
                parameters += "&X-Amz-Signature=duplicate";
            return SignedArtifact(issuance, resource, host, parameters);
        }

        static void AssertSafe(string value)
        {
            Assert.DoesNotContain("synthetic-itch-test-key", value);
            Assert.DoesNotContain("X-Amz-Signature", value);
            Assert.DoesNotContain("fixture-signature", value);
            Assert.DoesNotContain("https://", value);
        }
    }

    private const string MirrorHost = "itchio-mirror.cb031a832f44726753d6267436f3b414.r2.cloudflarestorage.com";

    internal static Uri SignedArtifact(int issuance, string resource = "/object", string host = MirrorHost, string? parameters = null) =>
        new($"https://{host}{resource}?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=fixture&X-Amz-Date={issuance}" +
            $"&X-Amz-Expires=60&X-Amz-Signature=fixture-signature-{issuance}&X-Amz-SignedHeaders=host" +
            (parameters == null ? "" : $"&{parameters}"));

    internal static HttpResponseMessage Redirect(Uri location) =>
        new(HttpStatusCode.Redirect) { Headers = { Location = location } };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WharfUsesExplicitFullBuildAndClassifiesApiDenials(bool unauthorized)
    {
        using var temp = new TemporaryDirectory();
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath);
        var plan = new ItchDownloadPlan(42, Guid.NewGuid(), 201, 901, Guid.NewGuid(), 1, 0, 0, null);
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/builds/901/download/archive/default", request.RequestUri?.AbsolutePath);
            return new HttpResponseMessage(unauthorized ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden);
        }));
        var transfer = new ItchPackageTransfer(http, new Uri("https://api.itch.io/"));
        var result = await Assert.ThrowsAsync<ItchException>(() => transfer.DownloadAsync(directory, plan, null,
            "fixture", 0, _ => { }, CancellationToken.None));
        Assert.Equal(unauthorized ? ItchFailure.InvalidCredentials : ItchFailure.DownloadDenied, result.Failure);
        Assert.Empty(Directory.GetFileSystemEntries(temp.RootPath));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class InterruptedBody(byte[] content) : MemoryStream(content, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position != 0)
                return ValueTask.FromException<int>(new IOException("Synthetic transfer interrupted."));
            return base.ReadAsync(buffer[..8], cancellationToken);
        }
    }
}

file static class ItchResponseFixture
{
    internal static HttpResponseMessage WithLength(this HttpResponseMessage response, long length)
    {
        response.Content.Headers.ContentLength = length;
        return response;
    }
}
