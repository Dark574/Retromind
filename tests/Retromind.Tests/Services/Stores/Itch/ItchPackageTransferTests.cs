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
    [InlineData("stable", true, true, true)]
    [InlineData("changed", false, true, true)]
    [InlineData("missing", true, false, true)]
    [InlineData("weak", true, true, true)]
    [InlineData("bad-range", true, true, false)]
    [InlineData("changed-resource", true, true, true)]
    public async Task ResumptionNeverMixesRevisions(string scenario, bool sameTag, bool hasValidator, bool validRange)
    {
        using var temp = new TemporaryDirectory();
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(temp.RootPath);
        var plan = new ItchDownloadPlan(42, Guid.NewGuid(), 201, null, Guid.NewGuid(), 1, 0, 0, null);
        var expectedA = Enumerable.Repeat((byte)'A', 25).ToArray();
        var expectedB = Enumerable.Repeat((byte)'B', 25).ToArray();
        if (scenario == "stable")
            expectedB = expectedA;
        var first = true;
        var ranges = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.Host == "api.itch.io")
            {
                Assert.Equal(new AuthenticationHeaderValue("Bearer", "synthetic-itch-test-key"), request.Headers.Authorization);
                Assert.Equal("/uploads/201/download", request.RequestUri.AbsolutePath);
                Assert.Equal("?download_key_id=300", request.RequestUri.Query);
                return new HttpResponseMessage(HttpStatusCode.Redirect)
                    { Headers = { Location = new Uri("https://files.itch.zone/package" + (!first && scenario == "changed-resource" ? "?new" : "")) } };
            }

            Assert.Null(request.Headers.Authorization);
            var contents = first ? expectedA : expectedB;
            var tag = hasValidator ? new EntityTagHeaderValue(first || sameTag ? "\"one\"" : "\"two\"", scenario == "weak") : null;
            var range = request.Headers.Range?.Ranges.Single();
            if (range == null)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = first ? new StreamContent(new InterruptedBody(contents)) : new ByteArrayContent(contents),
                    Headers = { ETag = tag },
                }.WithLength(contents.Length);
            }

            ranges++;
            Assert.Equal(new EntityTagHeaderValue("\"one\""), request.Headers.IfRange?.EntityTag);
            var offset = (int)range.From!.Value;
            Assert.Equal(8, offset);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(contents[offset..]),
                Headers = { ETag = tag }
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(validRange ? offset : offset - 1, 24, 25);
            return response;
        }));
        var transfer = new ItchPackageTransfer(http, new Uri("https://api.itch.io/"));

        var stopped = await Assert.ThrowsAsync<ItchException>(() => transfer.DownloadAsync(directory, plan, 300,
            "synthetic-itch-test-key", 0, _ => { }, CancellationToken.None));
        Assert.Equal(ItchFailure.Offline, stopped.Failure);
        Assert.Equal(expectedA[..8], await File.ReadAllBytesAsync(temp.GetPath("package")));

        first = false;
        var result = await transfer.DownloadAsync(directory, plan, 300, "synthetic-itch-test-key", 0, _ => { }, CancellationToken.None);
        Assert.Equal(expectedB, await File.ReadAllBytesAsync(temp.GetPath("package")));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(expectedB)), result.Sha256);
        Assert.Equal(scenario is "stable" or "bad-range" ? 1 : 0, ranges);
        var json = await File.ReadAllTextAsync(temp.GetPath("package.json"));
        Assert.DoesNotContain("synthetic-itch-test-key", json);
        Assert.DoesNotContain("itch.zone", json);
    }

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
