using System.Net;
using System.Text;
using Retromind.Models;
using Retromind.Services.Scrapers;

namespace Retromind.Tests.Services;

public sealed class IgdbProviderTests
{
    [Fact]
    public async Task EnrichSelectsColorStaticTransparentLogoForTheRequestedGameOnly()
    {
        var calls = new List<string>();
        using var client = new HttpClient(new StubHandler(async (request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add(path);
            if (path == "/oauth2/token")
                return JsonResponse("""{"access_token":"fixture-token","expires_in":3600}""");
            if (path == "/v4/games")
                return JsonResponse("""[{"id":17,"name":"First"},{"id":19,"name":"Second"},{"id":20,"name":"Third"}]""");

            Assert.Equal("/v4/logos", path);
            Assert.Equal("fixture-client", request.Headers.GetValues("Client-ID").Single());
            Assert.Equal("fixture-token", request.Headers.Authorization?.Parameter);
            var body = await request.Content!.ReadAsStringAsync(token);
            Assert.Contains("image_type.name", body, StringComparison.Ordinal);
            if (body.Contains("game = 20;", StringComparison.Ordinal))
                return JsonResponse("[]");
            Assert.Contains("game = 19;", body, StringComparison.Ordinal);
            return JsonResponse("""
                [
                  {"game":17,"image_id":"wrong_game","alpha_channel":true,"width":2000,"height":1200,"image_type":{"name":"Color"}},
                  {"game":19,"image_id":"animated","animated":true,"alpha_channel":true,"width":2048,"height":1600,"image_type":{"name":"Color"}},
                  {"game":19,"image_id":"flat","alpha_channel":false,"width":2000,"height":1200,"image_type":{"name":"Color"}},
                  {"game":19,"image_id":"mono","alpha_channel":true,"width":1200,"height":800,"image_type":{"name":"White"}},
                  {"game":19,"image_id":"small","alpha_channel":true,"width":100,"height":50,"image_type":{"name":"Color"}},
                  {"game":19,"image_id":"winner","animated":false,"alpha_channel":true,"width":1000,"height":500,
                   "url":"//images.igdb.com/igdb/image/upload/t_thumb/winner.jpg","image_type":{"name":"Game Logo (Color)"}}
                ]
                """);
        }));
        var provider = new IgdbProvider(new ScraperConfig { ClientId = "fixture-client", ClientSecret = "fixture-key" }, client);
        var matches = await provider.SearchAsync("Fixture");
        Assert.Equal(3, matches.Count);
        Assert.Equal(new[] { "/oauth2/token", "/v4/games" }, calls);
        await provider.EnrichAsync(matches[0], new MetadataEnrichmentRequest { Cover = true });
        Assert.Equal(2, calls.Count);
        await provider.EnrichAsync(matches[1]);
        await provider.EnrichAsync(matches[1]);
        await provider.EnrichAsync(matches[2]);
        Assert.Null(matches[0].LogoUrl);
        Assert.Equal("https://images.igdb.com/igdb/image/upload/t_1080p/winner.png", matches[1].LogoUrl);
        Assert.Null(matches[2].LogoUrl);
        Assert.Equal(new[] { "/oauth2/token", "/v4/games", "/v4/logos", "/v4/logos" }, calls);
    }

    [Fact]
    public async Task LogoRateLimitWithLongRetryAfterDoesNotFloodTheEndpoint()
    {
        var logos = 0;
        using var client = new HttpClient(new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/oauth2/token")
                return Task.FromResult(JsonResponse("""{"access_token":"fixture","expires_in":3600}"""));
            logos++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("sensitive diagnostic fixture")
            };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(3));
            return Task.FromResult(response);
        }));
        var provider = new IgdbProvider(new ScraperConfig { ClientId = "fixture", ClientSecret = "fixture" }, client);
        var result = new ScraperSearchResult { Id = "29", CoverUrl = "https://media.example/front.png" };
        var error = await Assert.ThrowsAsync<MetadataQuotaExceededException>(() => provider.EnrichAsync(result));
        Assert.DoesNotContain("sensitive", error.Message);
        Assert.Equal(1, logos);
        Assert.Null(result.LogoUrl);
        Assert.NotNull(result.CoverUrl);
    }

    [Theory]
    [InlineData("nintendo.snes", true)]
    [InlineData("sega.mega-drive", true)]
    [InlineData("sony.playstation-2", true)]
    [InlineData("unknown.system", false)]
    [InlineData("microsoft.pc", true)]
    [InlineData("microsoft.ms-dos", true)]
    [InlineData("microsoft.windows", true)]
    [InlineData(null, false)]
    public void SupportsGameSystem_UsesProviderSpecificMapping(
        string? gameSystemId,
        bool expected)
    {
        using var httpClient = new HttpClient(
            new StubHandler((_, _) =>
                Task.FromResult(JsonResponse("[]"))));

        var provider = new IgdbProvider(
            new ScraperConfig(),
            httpClient);

        Assert.Equal(expected, provider.SupportsGameSystem(gameSystemId));
    }

    [Theory]
    [InlineData("nintendo.snes", "where platforms = (19);")]
    [InlineData("microsoft.pc", "where platforms = (6,13);")]
    public async Task SearchByGameSystemAsync_AddsMappedPlatformFilter(
        string gameSystemId,
        string expectedFilter)
    {
        string? sentQuery = null;

        using var httpClient = new HttpClient(
            new StubHandler(async (request, cancellationToken) =>
            {
                if (request.RequestUri?.Host == "id.twitch.tv")
                {
                    return JsonResponse(
                        """
                        {
                          "access_token": "test-token",
                          "expires_in": 3600
                        }
                        """);
                }

                sentQuery = await request.Content!
                    .ReadAsStringAsync(cancellationToken);

                return JsonResponse(
                    """
                    [
                      {
                        "id": 19,
                        "name": "Super Mario World",
                        "platforms": [
                          { "name": "Super Nintendo Entertainment System" }
                        ]
                      }
                    ]
                    """);
            }));

        var provider = new IgdbProvider(
            new ScraperConfig
            {
                ClientId = "test-client",
                ClientSecret = "test-secret"
            },
            httpClient);

        var result = Assert.Single(
            await provider.SearchByGameSystemAsync(
                "Super Mario World",
                gameSystemId));

        Assert.Equal("Super Mario World", result.Title);
        Assert.NotNull(sentQuery);
        Assert.Contains(
            expectedFilter,
            sentQuery,
            StringComparison.Ordinal);
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                json,
                Encoding.UTF8,
                "application/json")
        };
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<
            HttpRequestMessage,
            CancellationToken,
            Task<HttpResponseMessage>> _handler;

        public StubHandler(
            Func<
                HttpRequestMessage,
                CancellationToken,
                Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return _handler(request, cancellationToken);
        }
    }
}
