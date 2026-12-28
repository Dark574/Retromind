using System.Net;
using System.Text;
using Retromind.Models;
using Retromind.Services.Scrapers;

namespace Retromind.Tests.Services;

public sealed class TheGamesDbProviderTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BoxartUsesTheExplicitSideInBothEndpoints(bool searchHasFront)
    {
        var known = searchHasFront ? "front" : "back";
        var unknown = searchHasFront ? "back" : "front";
        var calls = new List<string>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            calls.Add(path);
            if (path.EndsWith("/Games/ByGameName", StringComparison.Ordinal))
                return JsonResponse($$$$$"""
                    {"data":{"games":[{"id":7,"game_title":"Fixture"}]},
                     "include":{"boxart":{"base_url":{"original":"https://images.example"},
                       "data":{"7":[
                         {"type":"boxart","side":"other","filename":"boxart/front/not-a-front.jpg"},
                         {"type":"fanart","side":"{{{{{unknown}}}}}","filename":"fanart.jpg"},
                         {"type":"boxart","side":"{{{{{known}}}}}","filename":"known.jpg"}
                       ]}}}}
                    """);

            Assert.EndsWith("/Games/Images", path);
            return JsonResponse($$$$$"""
                {"data":{"base_url":{"original":"https://images.example"},"images":{"7":[
                   {"type":"boxart","side":"{{{{{unknown}}}}}","filename":"actual.jpg"},
                   {"type":"boxart","filename":"boxart/{{{{{unknown}}}}}/unlabelled.jpg"},
                   {"type":"boxart","side":"{{{{{known}}}}}","filename":"replacement.jpg"}
                ]}}}
                """);
        }));
        var provider = new TheGamesDbProvider(new ScraperConfig { ApiKey = "fixture" }, client);
        var result = Assert.Single(await provider.SearchForBulkAsync("Fixture"));
        Assert.Equal(searchHasFront ? "https://images.example/known.jpg" : null, result.CoverUrl);
        Assert.Equal(searchHasFront ? null : "https://images.example/known.jpg", result.CoverBackUrl);

        await provider.EnrichAsync(result, new MetadataEnrichmentRequest { Cover = !searchHasFront, CoverBack = searchHasFront });
        Assert.Equal(searchHasFront ? "https://images.example/known.jpg" : "https://images.example/actual.jpg", result.CoverUrl);
        Assert.Equal(searchHasFront ? "https://images.example/actual.jpg" : "https://images.example/known.jpg", result.CoverBackUrl);
        await provider.EnrichAsync(result, new MetadataEnrichmentRequest { Cover = true, CoverBack = true });
        Assert.Equal(2, calls.Count);
    }

    [Theory]
    [InlineData("microsoft.pc", true)]
    [InlineData("microsoft.ms-dos", false)]
    [InlineData("microsoft.windows", false)]
    [InlineData("nintendo.snes", true)]
    [InlineData("unknown.system", false)]
    [InlineData(null, false)]
    public void SupportsGameSystem_UsesProviderSpecificMapping(
        string? gameSystemId,
        bool expected)
    {
        using var httpClient = new HttpClient(
            new StubHandler(_ => JsonResponse("{}")));

        var provider = CreateProvider(httpClient);

        Assert.Equal(
            expected,
            provider.SupportsGameSystem(gameSystemId));
    }

    [Fact]
    public async Task BulkSearch_UsesOneRankedPage_AndDefersSupplementalMetadata()
    {
        var requests = new List<Uri>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            requests.Add(request.RequestUri!);
            return JsonResponse(SearchPayload(remaining: 100));
        }));
        var provider = CreateProvider(client);

        var result = Assert.Single(await provider.SearchForBulkAsync("Test Game"));

        Assert.Single(requests);
        Assert.EndsWith("/Games/ByGameName", requests[0].AbsolutePath, StringComparison.Ordinal);
        Assert.Contains("page=1", requests[0].Query, StringComparison.Ordinal);
        Assert.Equal("PC", result.Platform);
        Assert.Null(result.Genre);
        Assert.Null(result.Developer);
        Assert.Null(result.Publisher);
    }

    [Theory]
    [InlineData("nintendo.snes", "6")]
    [InlineData("microsoft.pc", "1")]
    public async Task BulkSystemSearch_UsesOnePageAndPlatformFilter(
        string gameSystemId,
        string expectedPlatformId)
    {
        var requests = new List<Uri>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            requests.Add(request.RequestUri!);
            return JsonResponse(SearchPayload(remaining: 100));
        }));
        var provider = CreateProvider(client);

        Assert.Single(
            await provider.SearchForBulkByGameSystemAsync(
                "Super Mario World",
                gameSystemId));

        var request = Assert.Single(requests);

        Assert.Contains(
            $"filter%5Bplatform%5D={expectedPlatformId}",
            request.OriginalString,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "page=1",
            request.Query,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchByGameSystemAsync_AddsMappedPlatformFilter()
    {
        var requests = new List<Uri>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            requests.Add(request.RequestUri!);
            return JsonResponse(SearchPayload(remaining: 100));
        }));
        var provider = CreateProvider(client);

        Assert.Single(
            await provider.SearchByGameSystemAsync(
                "Sonic",
                "sega.mega-drive"));

        Assert.NotEmpty(requests);
        Assert.Contains(
            "filter%5Bplatform%5D=18%2C36",
            requests[0].OriginalString,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EnrichAsync_LoadsNamesOnlyForAcceptedResult_AndCachesThem()
    {
        var requests = new List<Uri>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            requests.Add(request.RequestUri!);
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Genres/ByGenreID", StringComparison.Ordinal))
                return JsonResponse(NamePayload("genres", "10", "Action &amp; Adventure"));
            if (path.EndsWith("/Developers/ByDeveloperID", StringComparison.Ordinal))
                return JsonResponse(NamePayload("developers", "20", "M&uuml;ller &amp; S&ouml;hne"));
            if (path.EndsWith("/Publishers/ByPublisherID", StringComparison.Ordinal))
                return JsonResponse(NamePayload("publishers", "30", "Publisher &amp;quot;Press&amp;quot;"));

            return JsonResponse(SearchPayload(remaining: 100));
        }));
        var provider = CreateProvider(client);

        var first = Assert.Single(await provider.SearchForBulkAsync("First"));
        await provider.EnrichAsync(first);
        await provider.EnrichAsync(first); // Reusing an enriched result must not decode literal entities again.
        var second = Assert.Single(await provider.SearchForBulkAsync("Second"));
        await provider.EnrichAsync(second);

        Assert.Equal("Action & Adventure", first.Genre);
        Assert.Equal("Müller & Söhne", first.Developer);
        Assert.Equal("Publisher &quot;Press&quot;", first.Publisher);
        Assert.Equal("Action & Adventure", second.Genre);
        Assert.Equal("Müller & Söhne", second.Developer);
        Assert.Equal("Publisher &quot;Press&quot;", second.Publisher);
        Assert.Equal(2, requests.Count(uri => uri.AbsolutePath.EndsWith("/Games/ByGameName", StringComparison.Ordinal)));
        Assert.Equal(1, requests.Count(uri => uri.AbsolutePath.EndsWith("/Genres/ByGenreID", StringComparison.Ordinal)));
        Assert.Equal(1, requests.Count(uri => uri.AbsolutePath.EndsWith("/Developers/ByDeveloperID", StringComparison.Ordinal)));
        Assert.Equal(1, requests.Count(uri => uri.AbsolutePath.EndsWith("/Publishers/ByPublisherID", StringComparison.Ordinal)));
        Assert.DoesNotContain(requests, uri => uri.AbsolutePath.EndsWith("/Games/Images", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnrichAsync_SelectiveRequest_LoadsOnlyRequestedSupplementalData()
    {
        var requests = new List<Uri>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            requests.Add(request.RequestUri!);
            return request.RequestUri!.AbsolutePath.EndsWith("/Genres/ByGenreID", StringComparison.Ordinal)
                ? JsonResponse(NamePayload("genres", "10", "Action"))
                : JsonResponse(SearchPayload(remaining: 100));
        }));
        var provider = CreateProvider(client);

        var result = Assert.Single(await provider.SearchForBulkAsync("Test Game"));
        await provider.EnrichAsync(result, new MetadataEnrichmentRequest { Genre = true });

        Assert.Equal("Action", result.Genre);
        Assert.Null(result.Developer);
        Assert.Null(result.Publisher);
        Assert.Equal(2, requests.Count);
        Assert.Contains(requests, uri => uri.AbsolutePath.EndsWith("/Genres/ByGenreID", StringComparison.Ordinal));
        Assert.DoesNotContain(requests, uri => uri.AbsolutePath.EndsWith("/Developers/ByDeveloperID", StringComparison.Ordinal));
        Assert.DoesNotContain(requests, uri => uri.AbsolutePath.EndsWith("/Publishers/ByPublisherID", StringComparison.Ordinal));
        Assert.DoesNotContain(requests, uri => uri.AbsolutePath.EndsWith("/Games/Images", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReportedExhaustedAllowance_BlocksFurtherRequests()
    {
        var requestCount = 0;
        using var client = new HttpClient(new StubHandler(_ =>
        {
            requestCount++;
            return JsonResponse(SearchPayload(remaining: 0));
        }));
        var provider = CreateProvider(client);

        Assert.Single(await provider.SearchForBulkAsync("Last permitted request"));
        var exception = await Assert.ThrowsAsync<MetadataQuotaExceededException>(
            () => provider.SearchForBulkAsync("Must not be sent"));

        Assert.Equal(1, requestCount);
        Assert.Contains("monthly request allowance", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReportedExhaustedAllowance_ProbesServerAfterRefreshTimerExpires()
    {
        var requestCount = 0;
        using var client = new HttpClient(new StubHandler(_ =>
        {
            requestCount++;
            return JsonResponse(SearchPayload(
                remaining: requestCount == 1 ? 0 : 100,
                refreshSeconds: 60));
        }));
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero));
        var provider = CreateProvider(client, timeProvider);

        Assert.Single(await provider.SearchForBulkAsync("Last permitted request"));
        await Assert.ThrowsAsync<MetadataQuotaExceededException>(
            () => provider.SearchForBulkAsync("Still blocked"));

        timeProvider.Advance(TimeSpan.FromSeconds(60));

        Assert.Single(await provider.SearchForBulkAsync("Refresh probe"));
        Assert.Single(await provider.SearchForBulkAsync("Allowance restored"));
        Assert.Equal(3, requestCount);
    }

    [Fact]
    public async Task ForbiddenApiResponse_StopsBulkInsteadOfRepeatingRequests()
    {
        var requestCount = 0;
        using var client = new HttpClient(new StubHandler(_ =>
        {
            requestCount++;
            return JsonResponse(
                """{"code":403,"status":"API key allowance exceeded"}""",
                HttpStatusCode.Forbidden);
        }));
        var provider = CreateProvider(client);

        var exception = await Assert.ThrowsAsync<MetadataQuotaExceededException>(
            () => provider.SearchForBulkAsync("Rejected request"));

        Assert.Equal(1, requestCount);
        Assert.Contains("bulk scraping was stopped", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static TheGamesDbProvider CreateProvider(
        HttpClient client,
        TimeProvider? timeProvider = null) =>
        new(new ScraperConfig
        {
            Type = ScraperType.TheGamesDB,
            ApiKey = "secret-key",
            Language = "en"
        }, client, timeProvider ?? TimeProvider.System);

    private static string SearchPayload(int remaining, long refreshSeconds = 12345) =>
        $$"""
        {
          "code": 200,
          "status": "Success",
          "remaining_monthly_allowance": {{remaining}},
          "extra_allowance": 0,
          "allowance_refresh_timer": {{refreshSeconds}},
          "data": {
            "games": [
              {
                "id": 1,
                "game_title": "Test Game",
                "platform": 5,
                "genres": [10],
                "developers": [20],
                "publishers": [30]
              }
            ]
          },
          "include": {
            "platform": {
              "data": { "5": { "id": 5, "name": "PC" } }
            },
            "boxart": {
              "base_url": { "original": "https://images.example" },
              "data": {
                "1": [
                  { "type": "boxart", "side": "front", "filename": "cover.jpg" },
                  { "type": "boxart", "side": "back", "filename": "back.jpg" },
                  { "type": "fanart", "filename": "fanart.jpg" },
                  { "type": "screenshot", "filename": "screen.jpg" },
                  { "type": "clearlogo", "filename": "logo.png" },
                  { "type": "marquee", "filename": "marquee.png" }
                ]
              }
            }
          }
        }
        """;

    private static string NamePayload(string collection, string id, string name) =>
        $$"""
        {
          "code": 200,
          "status": "Success",
          "remaining_monthly_allowance": 100,
          "extra_allowance": 0,
          "data": {
            "{{collection}}": {
              "{{id}}": { "id": {{id}}, "name": "{{name}}" }
            }
          }
        }
        """;

    private static HttpResponseMessage JsonResponse(
        string json,
        HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration) => _utcNow += duration;
    }
}
