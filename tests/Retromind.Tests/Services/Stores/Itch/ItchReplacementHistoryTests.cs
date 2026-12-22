using System.Net;
using System.Text.Json;
using Retromind.Services.Stores.Itch;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchReplacementHistoryTests
{
    [Fact]
    public async Task HistoryAndBuildDetailReadOnlyUseTheAuthorizedUploadAndRejectForeignOrIncompleteBuilds()
    {
        var paths = new List<string>();
        using var client = new HttpClient(new HistoryHandler(request =>
        {
            Assert.Equal("api.itch.io", request.RequestUri!.Host);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("fictional-key", request.Headers.Authorization?.Parameter);
            Assert.Equal("?download_key_id=303", request.RequestUri.Query);
            paths.Add(request.RequestUri.AbsolutePath);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri.AbsolutePath == "/uploads/201/builds"
                    ? """
                        {"builds":[
                            {"id":30,"uploadId":201,"userVersion":"1.0","state":"completed",
                              "files":[{"type":"archive","subType":"default","state":"uploaded","size":4096}]},
                            {"id":29,"uploadId":202,"state":"completed"},
                            {"id":28,"uploadId":201,"state":"processing"},
                            {"id":27,"uploadId":201,"state":"completed","files":[{"type":"patch","state":"uploaded"}]}
                        ]}
                        """
                    : """{"build":{"id":30,"uploadId":201,"state":"completed"}}""")
            };
        }));
        var transfer = new ItchPackageTransfer(client, new("https://api.itch.io/"));
        var channel = ItchUpload.Parse(JsonSerializer.Deserialize<JsonElement>("""
            {"id":201,"storage":"build","channelName":"linux-stable","platforms":{"linux":"amd64"},"build":{"id":35,"state":"completed"}}
            """));
        var response = await transfer.ReadBuildsAsync(channel.Id!.Value, null, 303, "fictional-key", default);
        var old = Assert.Single(response.Select(channel.ForHistoricalBuild).OfType<ItchUpload>());
        Assert.Equal(30L, old.BuildId);
        Assert.Equal("linux-stable", old.ChannelName);
        Assert.Equal(4096, old.Size);
        Assert.Equal("1.0", old.Version);
        var requested = await transfer.ReadBuildsAsync(channel.Id!.Value, 30, 303, "fictional-key", default);
        Assert.Equal(30L, channel.ForHistoricalBuild(Assert.Single(requested))?.BuildId);
        Assert.Equal(new[] { "/uploads/201/builds", "/builds/30" }, paths);
    }

    private sealed class HistoryHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
