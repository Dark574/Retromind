using System.Net;
using System.Net.Http;
using System.Text;
using Retromind.Models;
using Retromind.Services.GameIdentification;
using Retromind.Services.Scrapers;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class ScreenScraperProviderTests
{
    private const string EmptyGames = """{"response":{"jeux":[{}]}}""";
    private const string AnimalCrossing = """{"response":{"jeux":[{"id":"10987","nom":"Animal Crossing : New Leaf","systeme":{"id":17}}]}}""";

    [Theory]
    [InlineData(true, "nintendo.3ds", "17")]
    [InlineData(false, "nintendo.3ds", "17")]
    [InlineData(true, null, null)]
    [InlineData(false, null, null)]
    public async Task Lookup_TriesOriginalOnlyAfterEmptySpacedColon(bool bulk, string? system, string? expectedId)
    {
        var requests = new List<(string? Query, string? Filter)>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            requests.Add((QueryParameter(request, "recherche"), QueryParameter(request, "systemeid")));
            return JsonResponse(requests.Count == 1 ? EmptyGames : AnimalCrossing);
        }));

        var result = await GameMetadataLookupHelper.SearchAsync(CreateProvider(client),
            "Animal Crossing: New Leaf (USA, En, Rev 1).3ds", system, null, useBulkSearch: bulk,
            allowTitleAlternatives: true);

        Assert.Equal([("Animal Crossing : New Leaf", expectedId), ("Animal Crossing: New Leaf", expectedId)], requests);
        Assert.Equal("10987", Assert.Single(result.Results).Id);
        Assert.Equal("Animal Crossing: New Leaf", result.SearchTitle);
        Assert.Equal("Animal Crossing: New Leaf", result.MatchTitle);
    }

    [Theory]
    [InlineData("Animal Crossing: New Leaf", "Animal Crossing : New Leaf", true)]
    [InlineData("Animal Crossing - New Leaf", "Animal Crossing - New Leaf", true)]
    [InlineData("Animal Crossing: New Leaf", "Animal Crossing : New Leaf", false)]
    public async Task Lookup_FirstValidCandidatesStopSearchingEvenWhenTheyCannotBeImported(
        string title, string sent, bool bulk)
    {
        var queries = new List<string?>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            queries.Add(QueryParameter(request, "recherche"));
            var platform = bulk ? 15 : 17;
            return JsonResponse($$$"""{"response":{"jeux":[{"id":"9","nom":"Other game","systeme":{"id":{{{platform}}}}}]}}""");
        }));

        var result = await GameMetadataLookupHelper.SearchAsync(CreateProvider(client),
            title, "nintendo.3ds", null, useBulkSearch: bulk, allowTitleAlternatives: true);

        Assert.Equal([sent], queries);
        if (bulk)
        {
            Assert.Empty(result.Results);
            Assert.Equal(GameMetadataLookupStatus.NoCompatiblePlatform, result.Status);
        }
        else
        {
            Assert.Equal("Other game", Assert.Single(result.Results).Title);
            Assert.Equal(GameMetadataLookupStatus.Completed, result.Status);
        }
        Assert.Equal(title, result.MatchTitle);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lookup_UsesFullHyphenVariantBeforeManualShortTitles(bool bulk)
    {
        var queries = new List<string?>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            queries.Add(QueryParameter(request, "recherche"));
            Assert.Equal("17", QueryParameter(request, "systemeid"));
            return JsonResponse(queries.Count == 4 ? AnimalCrossing : EmptyGames);
        }));

        var result = await GameMetadataLookupHelper.SearchAsync(CreateProvider(client),
            "Animal Crossing - New Leaf", "nintendo.3ds", null, useBulkSearch: bulk, allowTitleAlternatives: true);

        if (bulk)
        {
            Assert.Equal(["Animal Crossing - New Leaf", "Animal Crossing : New Leaf"], queries);
            Assert.Empty(result.Results);
        }
        else
        {
            Assert.Equal(["Animal Crossing - New Leaf", "Animal Crossing : New Leaf", "New Leaf", "Animal Crossing"], queries);
            Assert.Equal("10987", Assert.Single(result.Results).Id);
            Assert.Equal("Animal Crossing", result.SearchTitle);
        }
        Assert.Equal("Animal Crossing - New Leaf", result.MatchTitle);
    }

    [Theory]
    [InlineData("Animal Crossing : New Leaf")]
    [InlineData("X-Men 2")]
    public async Task Lookup_BulkDoesNotRetryNormalizedOrUndelimitedTitles(string title)
    {
        var queries = new List<string?>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            queries.Add(QueryParameter(request, "recherche"));
            return JsonResponse(EmptyGames);
        }));

        var result = await GameMetadataLookupHelper.SearchAsync(CreateProvider(client),
            title, "nintendo.3ds", null, useBulkSearch: true);

        Assert.Empty(result.Results);
        Assert.Equal([title], queries);
    }

    [Theory]
    [InlineData(200, "Response")]
    [InlineData(404, "Http")]
    [InlineData(503, "Unavailable")]
    [InlineData(504, "Timeout")]
    [InlineData(429, null)]
    [InlineData(430, null)]
    [InlineData(431, null)]
    public async Task Lookup_ProviderFailureStopsBeforeAdditionalQueries(int status, string? failure)
    {
        var count = 0;
        using var client = new HttpClient(new StubHandler(_ =>
        {
            count++;
            return new HttpResponseMessage((HttpStatusCode)status)
                { Content = new StringContent("""{"response":{"error":"invalid","jeux":[]}}""") };
        }));

        var exception = await Record.ExceptionAsync(() => GameMetadataLookupHelper.SearchAsync(CreateProvider(client),
            "Animal Crossing: New Leaf", "nintendo.3ds", null, allowTitleAlternatives: true));

        if (failure == null)
            Assert.IsType<MetadataQuotaExceededException>(exception);
        else
            Assert.Equal(failure, Assert.IsType<ScreenScraperException>(exception).Failure.ToString());
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Lookup_CancellationPreventsRetry()
    {
        using var cancellation = new CancellationTokenSource();
        var count = 0;
        using var client = new HttpClient(new StubHandler(_ =>
        {
            count++;
            cancellation.Cancel();
            return JsonResponse(EmptyGames);
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GameMetadataLookupHelper.SearchAsync(
            CreateProvider(client), "Animal Crossing: New Leaf", "nintendo.3ds", null,
            cancellation.Token, allowTitleAlternatives: true));

        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lookup_TriesHashBeforeTitleVariants(bool exact)
    {
        var requests = new List<string>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            var endpoint = request.RequestUri!.Segments[^1];
            requests.Add(endpoint);
            if (endpoint == "jeuRecherche.php")
            {
                Assert.Equal("Animal Crossing : New Leaf", QueryParameter(request, "recherche"));
                return JsonResponse(AnimalCrossing);
            }
            Assert.Equal("17", QueryParameter(request, "systemeid"));
            return exact ? JsonResponse("""{"response":{"jeu":{"id":"10987","nom":"New Leaf","systeme":{"id":17}}}}""")
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        using var temp = new TemporaryDirectory();
        var rom = temp.CreateFile("game.3ds", "fingerprint fixture");

        var result = await GameMetadataLookupHelper.SearchAsync(CreateProvider(client),
            "Animal Crossing: New Leaf", "nintendo.3ds", rom, useBulkSearch: true);

        Assert.Equal(exact, result.IsExactMatch);
        Assert.Equal("10987", Assert.Single(result.Results).Id);
        Assert.Equal(exact ? ["jeuInfos.php"] : new[] { "jeuInfos.php", "jeuRecherche.php" }, requests);
    }

    private static ScreenScraperProvider CreateProvider(HttpClient client) =>
        new(new ScraperConfig(), client, new ScreenScraperApplicationCredentials("developer", "password"));

    private static string? QueryParameter(HttpRequestMessage request, string key) => request.RequestUri!.Query
        .TrimStart('?').Split('&').Where(pair => pair.StartsWith(key + "=", StringComparison.Ordinal))
        .Select(pair => Uri.UnescapeDataString(pair[(key.Length + 1)..])).SingleOrDefault();

    [Fact]
    public async Task SearchAsync_ReturnsEveryDistinctManualIncludingMultiplePdfsInOneRegion()
    {
        var result = await SearchWithMediaAsync("""
            [
              {"type":"manuel","region":"eu","nom":"Manual &amp; notes","format":"pdf","url":"https://media.example/mediaManuelJeu.php?media=manuel(eu)"},
              {"type":"manuel","region":"eu","nom":"Keychart","format":"pdf","url":"https://media.example/keychart.pdf"},
              {"type":"manuel","region":"de","url":"https://media.example/de.pdf"},
              {"type":"manuel","region":"eu","url":"https://media.example/keychart.pdf"},
              {"type":"maps","url":"https://media.example/map.jpg"},
              {"type":"manuel","format":"jpg","url":"https://media.example/not-pdf.jpg"},
              {"type":"manuel","url":"file:///etc/passwd"},
              {"type":"manuel","url":""}
            ]
            """);

        Assert.Equal(3, result.Documents.Count);
        Assert.Equal("Manual & notes", result.Documents[0].Title);
        Assert.Equal("eu", result.Documents[0].Region);
        Assert.Equal("Keychart", result.Documents[1].Title);
        Assert.Equal("eu", result.Documents[1].Region);
        Assert.Null(result.Documents[2].Title);
        Assert.Equal("de", result.Documents[2].Region);
        Assert.Equal(new[] { 1, 2, 3 }, result.Documents.Select(document => document.Number));
        Assert.All(result.Documents, document => Assert.Equal("pdf", document.Format));
    }

    [Fact]
    public async Task SearchAsync_DocumentedManualObjectRetainsRegionsAndIgnoresChecksums()
    {
        var result = await SearchWithMediaAsync("""
            {"media_manuel":{
              "media_manuel_eu":"https://media.example/eu.php",
              "media_manuel_eu_crc":"https://media.example/not-a-document",
              "media_manuel_eu_md5":"1234",
              "media_manuel_eu_sha1":"abcd",
              "media_manuel_de":[
                {"url":"https://media.example/de1.pdf","title":"Anleitung"},
                {"url":"https://media.example/de2.pdf","title":"Referenz"}
              ],
              "media_manuel_us":"https://media.example/us.pdf"
            }}
            """);

        Assert.Equal(4, result.Documents.Count);
        Assert.Equal(new[] { "eu", "de", "de", "us" }, result.Documents.Select(document => document.Region));
        Assert.Equal("Referenz", result.Documents[2].Title);
    }

    [Fact]
    public async Task SearchAsync_NoManualsLeavesDocumentsEmpty()
    {
        Assert.Empty((await SearchWithMediaAsync("{}")).Documents);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PackagingKeepsFourRolesSeparateInSearchAndFileIdentification(bool legacy, bool onlyBox)
    {
        const string box = "https://media.example/3d-eu.png";
        const string front = "https://media.example/front-de.png";
        var medias = legacy
            ? onlyBox
                ? """{"media_boitiers":{"media_boitiers_3d":{"media_boitier_3d_eu":"https://media.example/3d-eu.png"}}}"""
                : """
                  {"media_boitiers":{
                    "media_boitiers_2d":{"media_boitier_2d_us":"https://media.example/front-us.png",
                                         "media_boitier_2d_de":"https://media.example/front-de.png"},
                    "media_boitiers_3d":{"media_boitier_3d_eu":"https://media.example/3d-eu.png",
                                         "media_boitier_3d_us":"https://media.example/3d-us.png"},
                    "media_boitiers_2d_side":{"media_boitier_2d_side_de":"https://media.example/spine-de.png"},
                    "media_boitiers_2d_back":{"media_boitier_2d_back_eu":"https://media.example/back-eu.png"},
                    "media_boitiers_texture":{"media_boitier_texture_de":"https://media.example/whole.png"}
                  }}
                  """
            : onlyBox
                ? """[{"type":"box-3D","region":"eu","url":"https://media.example/3d-eu.png"}]"""
                : """
                  [
                    {"type":"box-3D","region":"us","url":"https://media.example/3d-us.png"},
                    {"type":"box-3D","region":"eu","url":"https://media.example/3d-eu.png"},
                    {"type":"box-2D","region":"us","url":"https://media.example/front-us.png"},
                    {"type":"box-2D","region":"de","version":"2","url":"https://media.example/front-de.png"},
                    {"type":"box-2D-side","region":"de","version":"1","url":"https://media.example/spine-alternate.png"},
                    {"type":"box-2D-side","region":"de","version":"2","url":"https://media.example/spine-de.png"},
                    {"type":"box-2D-back","region":"eu","url":"https://media.example/back-eu.png"},
                    {"type":"box-texture","region":"de","url":"https://media.example/whole.png"}
                  ]
                  """;
        var game = "{\"id\":\"7\",\"nom\":\"Game\",\"medias\":" + medias + "}";
        var calls = new List<string>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            var endpoint = request.RequestUri!.Segments[^1];
            calls.Add(endpoint);
            return JsonResponse(endpoint == "jeuRecherche.php"
                ? "{\"response\":{\"jeux\":[" + game + "]}}"
                : "{\"response\":{\"jeu\":" + game + "}}");
        }));
        var provider = new ScreenScraperProvider(new ScraperConfig { Language = "de-DE" }, client,
            new ScreenScraperApplicationCredentials("fixture", "fixture"), new StubFingerprintService(
                new GameFileFingerprint(1, DateTime.UnixEpoch, "00000000", new string('1', 32), new string('2', 40))));

        var search = Assert.Single(await provider.SearchAsync("Game"));
        var info = Assert.IsType<ScraperSearchResult>(await provider.IdentifyGameFileAsync("nintendo.snes", "/game.sfc"));
        Assert.Equal(new[] { "jeuRecherche.php", "jeuInfos.php" }, calls);
        foreach (var result in new[] { search, info })
        {
            Assert.Equal(box, result.Box3DUrl);
            Assert.Equal(onlyBox ? null : front, result.CoverUrl);
            Assert.Equal(onlyBox ? null : "https://media.example/spine-de.png", result.CoverSpineUrl);
            Assert.Equal(onlyBox ? null : "https://media.example/back-eu.png", result.CoverBackUrl);
            Assert.Equal(onlyBox ? "eu" : "de", result.PackagingRegion);
            Assert.Equal("eu", result.PackagingRegions[AssetType.Box3D]);
        }
    }

    private static async Task<ScraperSearchResult> SearchWithMediaAsync(string mediaJson)
    {
        using var client = new HttpClient(new StubHandler(_ => JsonResponse(
            "{\"response\":{\"jeux\":[{\"id\":\"7\",\"nom\":\"Game\",\"medias\":" + mediaJson + "}]}}")));
        var provider = new ScreenScraperProvider(new ScraperConfig(), client,
            new ScreenScraperApplicationCredentials("developer", "password"));
        return Assert.Single(await provider.SearchAsync("Game"));
    }

    [Fact]
    public async Task IdentifyGameFileAsync_UsesSystemAndAllChecksums()
    {
        Uri? requestedUri = null;
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requestedUri = request.RequestUri;
            return JsonResponse(
                """
                {
                  "response": {
                    "jeu": {
                      "id": "99",
                      "nom": "Internal title",
                      "noms": { "nom_de": "Erkanntes &quot;Spiel&quot; &amp; mehr" },
                      "systeme": { "id": "12", "nom": "Game Boy Advance" },
                      "medias": {}
                    }
                  }
                }
                """);
        }));
        var fingerprintService = new StubFingerprintService(
            new GameFileFingerprint(
                123456,
                DateTime.UnixEpoch,
                "a1b2c3d4",
                "00112233445566778899aabbccddeeff",
                "00112233445566778899aabbccddeeff00112233"));
        var provider = new ScreenScraperProvider(
            new ScraperConfig { Language = "de-DE" },
            httpClient,
            new ScreenScraperApplicationCredentials("developer", "password"),
            fingerprintService);

        var result = await provider.IdentifyGameFileAsync(
            "nintendo.game-boy-advance",
            "/games/Test Game.gba");

        Assert.NotNull(result);
        Assert.Equal("99", result.Id);
        Assert.Equal("Erkanntes \"Spiel\" & mehr", result.Title);
        Assert.Equal("Game Boy Advance", result.Platform);
        Assert.Equal("/games/Test Game.gba", fingerprintService.FilePath);
        Assert.NotNull(requestedUri);
        Assert.EndsWith("/jeuInfos.php", requestedUri.AbsolutePath, StringComparison.Ordinal);
        Assert.Contains("systemeid=12", requestedUri.Query, StringComparison.Ordinal);
        Assert.Contains("romtype=rom", requestedUri.Query, StringComparison.Ordinal);
        Assert.Contains("romnom=Test%20Game.gba", requestedUri.Query, StringComparison.Ordinal);
        Assert.Contains("romtaille=123456", requestedUri.Query, StringComparison.Ordinal);
        Assert.Contains("crc=A1B2C3D4", requestedUri.Query, StringComparison.Ordinal);
        Assert.Contains("md5=00112233445566778899AABBCCDDEEFF", requestedUri.Query, StringComparison.Ordinal);
        Assert.Contains("sha1=00112233445566778899AABBCCDDEEFF00112233", requestedUri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdentifyGameFileAsync_NotFound_ReturnsNull()
    {
        using var httpClient = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.NotFound)));
        var provider = new ScreenScraperProvider(
            new ScraperConfig(),
            httpClient,
            new ScreenScraperApplicationCredentials("developer", "password"),
            new StubFingerprintService(new GameFileFingerprint(
                1,
                DateTime.UnixEpoch,
                "00000000",
                new string('0', 32),
                new string('0', 40))));

        var result = await provider.IdentifyGameFileAsync(
            "sega.mega-drive",
            "/games/unknown.zip");

        Assert.Null(result);
    }

    [Theory]
    [InlineData("sega.mega-drive", true)]
    [InlineData("sony.playstation-2", true)]
    [InlineData("microsoft.pc", true)]
    [InlineData("microsoft.ms-dos", true)]
    [InlineData("microsoft.windows", true)]
    [InlineData("unknown.system", false)]
    [InlineData(null, false)]
    public void SupportsGameSystem_UsesProviderSpecificMapping(string? gameSystemId, bool expected)
    {
        using var httpClient = new HttpClient(new StubHandler(_ => JsonResponse("{}")));
        var provider = new ScreenScraperProvider(
            new ScraperConfig(),
            httpClient,
            new ScreenScraperApplicationCredentials("developer", "password"));

        Assert.Equal(expected, provider.SupportsGameSystem(gameSystemId));
    }

    [Fact]
    public async Task SearchByGameSystemAsync_ConstrainsTitleSearchToMappedSystem()
    {
        Uri? requestedUri = null;
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requestedUri = request.RequestUri;
            return JsonResponse(
                """
                {"response":{"jeux":[{"id":"7","nom":"Sonic","systeme":{"nom":"Mega Drive"}}]}}
                """);
        }));
        var provider = new ScreenScraperProvider(
            new ScraperConfig(),
            httpClient,
            new ScreenScraperApplicationCredentials("developer", "password"));

        var result = Assert.Single(await provider.SearchByGameSystemAsync(
            "Sonic",
            "sega.mega-drive"));

        Assert.Equal("Sonic", result.Title);
        Assert.NotNull(requestedUri);
        Assert.EndsWith("/jeuRecherche.php", requestedUri.AbsolutePath, StringComparison.Ordinal);
        Assert.Contains("recherche=Sonic", requestedUri.Query, StringComparison.Ordinal);
        Assert.Contains("systemeid=1", requestedUri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchByGameSystemAsync_MergesMappedPcSystems()
    {
        var requestedUris = new List<Uri>();

        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requestedUris.Add(request.RequestUri!);

            if (request.RequestUri!.Query.Contains(
                    "systemeid=135",
                    StringComparison.Ordinal))
            {
                return JsonResponse(
                    """
                    {
                    "response": {
                        "jeux": [
                        {
                            "id": "dos-game",
                            "nom": "DOS Game"
                        }
                        ]
                    }
                    }
                    """);
            }

            return JsonResponse(
                """
                {
                "response": {
                    "jeux": [
                    {
                        "id": "windows-game",
                        "nom": "Windows Game"
                    }
                    ]
                }
                }
                """);
        }));

        var provider = new ScreenScraperProvider(
            new ScraperConfig(),
            httpClient,
            new ScreenScraperApplicationCredentials(
                "developer",
                "password"));

        var results = await provider.SearchByGameSystemAsync(
            "Test Game",
            "microsoft.pc");

        Assert.Equal(2, requestedUris.Count);
        Assert.Contains(
            requestedUris,
            uri => uri.Query.Contains(
                "systemeid=135",
                StringComparison.Ordinal));
        Assert.Contains(
            requestedUris,
            uri => uri.Query.Contains(
                "systemeid=138",
                StringComparison.Ordinal));

        Assert.Collection(
            results,
            result => Assert.Equal("DOS Game", result.Title),
            result => Assert.Equal("Windows Game", result.Title));
    }

    [Fact]
    public async Task IdentifyGameFileAsync_AmbiguousPcSystem_SkipsFingerprint()
    {
        var requestCount = 0;

        using var httpClient = new HttpClient(new StubHandler(_ =>
        {
            requestCount++;
            return JsonResponse("{}");
        }));

        var fingerprintService = new StubFingerprintService(
            new GameFileFingerprint(
                1,
                DateTime.UnixEpoch,
                "00000000",
                new string('0', 32),
                new string('0', 40)));

        var provider = new ScreenScraperProvider(
            new ScraperConfig(),
            httpClient,
            new ScreenScraperApplicationCredentials(
                "developer",
                "password"),
            fingerprintService);

        var result = await provider.IdentifyGameFileAsync(
            "microsoft.pc",
            "/games/Test Game.exe");

        Assert.Null(result);
        Assert.Null(fingerprintService.FilePath);
        Assert.Equal(0, requestCount);
    }

    [Fact]
    public async Task ConnectAndSearch_EncodeCredentialsAndParseLocalizedGameData()
    {
        var requestedUris = new List<Uri>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requestedUris.Add(request.RequestUri!);
            if (request.RequestUri!.AbsolutePath.EndsWith("/ssuserInfos.php", StringComparison.Ordinal))
            {
                return JsonResponse(
                    """{"response":{"ssuser":{"id":"member name"}}}""");
            }

            return JsonResponse(
                """
                {
                  "response": {
                    "jeux": [
                      {
                        "id": "3",
                        "nom": "Internal title",
                        "noms": [
                          { "region": "us", "text": "Test Game US" },
                          { "region": "de", "text": "Testspiel" }
                        ],
                        "synopsis": [
                          { "langue": "en", "text": "English synopsis" },
                          { "langue": "de", "text": "Deutsche Beschreibung" }
                        ],
                        "systeme": { "id": "1", "nom": "Mega Drive" },
                        "developpeur": "Developer",
                        "editeur": "Publisher",
                        "joueurs": "1-2",
                        "note": "16",
                        "dates": [
                          { "region": "us", "text": "1992-11-24" },
                          { "region": "de", "text": "1992-11-26" }
                        ],
                        "genres": [
                          {
                            "principale": "1",
                            "noms": [
                              { "langue": "en", "text": "Platform" },
                              { "langue": "de", "text": "Plattform" }
                            ]
                          }
                        ],
                        "medias": [
                          { "type": "box-2D", "region": "us", "url": "https://media.example/us-box.png" },
                          { "type": "box-2D", "region": "de", "url": "https://media.example/de-box.png" },
                          { "type": "fanart", "region": "wor", "url": "https://media.example/fanart.jpg" },
                          { "type": "ss", "region": "wor", "url": "https://media.example/screenshot.png" },
                          { "type": "wheel-hd", "region": "wor", "url": "https://media.example/logo.png" },
                          { "type": "video", "region": "wor", "url": "https://media.example/gameplay.mp4" },
                          { "type": "marquee", "region": "wor", "url": "https://media.example/marquee.png" },
                          { "type": "bezel-16-9", "region": "wor", "url": "https://media.example/bezel.png" },
                          { "type": "cpanel", "region": "wor", "url": "https://media.example/control-panel.png" }
                        ]
                      }
                    ]
                  }
                }
                """);
        }));

        var provider = new ScreenScraperProvider(
            new ScraperConfig
            {
                Type = ScraperType.ScreenScraper,
                Username = "member name",
                Password = "member password",
                Language = "de-DE"
            },
            httpClient,
            new ScreenScraperApplicationCredentials("developer id", "developer+/password"));

        Assert.True(await provider.ConnectAsync());
        var result = Assert.Single(await provider.SearchAsync("Test & Game"));

        Assert.Equal("ScreenScraper", result.Source);
        Assert.Equal("3", result.Id);
        Assert.Equal("Testspiel", result.Title);
        Assert.Equal("Deutsche Beschreibung", result.Description);
        Assert.Equal("Mega Drive", result.Platform);
        Assert.Equal("Developer", result.Developer);
        Assert.Equal("Publisher", result.Publisher);
        Assert.Equal("Plattform", result.Genre);
        Assert.Equal("1-2", result.MaxPlayers);
        Assert.Equal(80, result.Rating);
        Assert.Equal(new DateTime(1992, 11, 26), result.ReleaseDate);
        Assert.Equal("https://media.example/de-box.png", result.CoverUrl);
        Assert.Equal("https://media.example/fanart.jpg", result.WallpaperUrl);
        Assert.Equal("https://media.example/screenshot.png", result.ScreenshotUrl);
        Assert.Equal("https://media.example/logo.png", result.LogoUrl);
        Assert.Equal("https://media.example/gameplay.mp4", result.VideoUrl);
        Assert.Equal("https://media.example/marquee.png", result.MarqueeUrl);
        Assert.Equal("https://media.example/bezel.png", result.BezelUrl);
        Assert.Equal("https://media.example/control-panel.png", result.ControlPanelUrl);

        Assert.Equal(2, requestedUris.Count);
        var searchQuery = requestedUris[1].Query;
        Assert.Contains("devid=developer%20id", searchQuery, StringComparison.Ordinal);
        Assert.Contains("devpassword=developer%2B%2Fpassword", searchQuery, StringComparison.Ordinal);
        Assert.Contains("softname=Retromind", searchQuery, StringComparison.Ordinal);
        Assert.Contains("ssid=member%20name", searchQuery, StringComparison.Ordinal);
        Assert.Contains("sspassword=member%20password", searchQuery, StringComparison.Ordinal);
        Assert.Contains("recherche=Test%20%26%20Game", searchQuery, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectAsync_RejectsIncompleteCredentialPairsWithoutNetworkRequest()
    {
        var requestCount = 0;
        using var httpClient = new HttpClient(new StubHandler(_ =>
        {
            requestCount++;
            return JsonResponse("{}");
        }));
        var provider = new ScreenScraperProvider(
            new ScraperConfig
            {
                Username = "member"
            },
            httpClient,
            new ScreenScraperApplicationCredentials("developer", "password"));

        var error = await Assert.ThrowsAsync<ScreenScraperException>(() => provider.ConnectAsync());
        Assert.Equal(ScreenScraperFailure.Configuration, error.Failure);
        Assert.Equal(0, requestCount);
    }

    [Fact]
    public async Task ConnectAsync_RejectsDifferentMemberReturnedByService()
    {
        using var httpClient = new HttpClient(new StubHandler(_ =>
            JsonResponse("""{"response":{"ssuser":{"id":"different-member"}}}""")));
        var provider = new ScreenScraperProvider(
            new ScraperConfig
            {
                Username = "expected-member",
                Password = "member-password"
            },
            httpClient,
            new ScreenScraperApplicationCredentials("developer", "password"));

        var error = await Assert.ThrowsAsync<ScreenScraperException>(() => provider.ConnectAsync());
        Assert.Equal(ScreenScraperFailure.Authentication, error.Failure);
    }

    [Fact]
    public async Task ConnectAndSearch_WithoutMemberAccount_ParsesDocumentedObjectShape()
    {
        var requestedPaths = new List<string>();
        using var httpClient = new HttpClient(new StubHandler(request =>
        {
            requestedPaths.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath.EndsWith("/ssinfraInfos.php", StringComparison.Ordinal))
                return JsonResponse("""{"response":{"serveurs":{"cpu1":"10"}}}""");

            return JsonResponse(
                """
                {
                  "response": {
                    "jeux": [
                      {
                        "id": "42",
                        "nom": "Internal title",
                        "noms": {
                          "nom_ss": "Internal title",
                          "nom_de": "Objekt-Testspiel",
                          "nom_us": "Object Test Game"
                        },
                        "synopsis": {
                          "synopsis_de": "Objektbeschreibung",
                          "synopsis_en": "Object description"
                        },
                        "systeme": { "id": "1", "nom": "Mega Drive" },
                        "note": "15",
                        "dates": {
                          "date_de": "1993-02-03",
                          "date_us": "1993-02-01"
                        },
                        "genres": {
                          "genres_id": [
                            { "genre_id": "2", "principale": "0" },
                            { "genre_id": "1", "principale": "1" }
                          ],
                          "genres_de": [
                            { "genre_de": "Nebenrolle" },
                            { "genre_de": "Action" }
                          ]
                        },
                        "medias": {
                          "media_screenshot": "https://media.example/object-screenshot.png",
                          "media_fanart": "https://media.example/object-fanart.jpg",
                          "media_video": "https://media.example/object-video.mp4",
                          "media_marquee": "https://media.example/object-marquee.png",
                          "media_wheels": {
                            "media_wheel_de": "https://media.example/object-logo.png"
                          },
                          "media_boitiers": {
                            "media_boitiers_2d": {
                              "media_boitier_2d_de": "https://media.example/object-box.png"
                            }
                          },
                          "media_bezels": {
                            "media_bezel16-9": {
                              "media_bezel16-9_wor": "https://media.example/object-bezel.png"
                            }
                          }
                        }
                      }
                    ]
                  }
                }
                """);
        }));

        var provider = new ScreenScraperProvider(
            new ScraperConfig
            {
                Language = "de-DE"
            },
            httpClient,
            new ScreenScraperApplicationCredentials("developer", "password"));

        Assert.True(await provider.ConnectAsync());
        var result = Assert.Single(await provider.SearchAsync("Object Test"));

        Assert.Equal("Objekt-Testspiel", result.Title);
        Assert.Equal("Objektbeschreibung", result.Description);
        Assert.Equal("Action", result.Genre);
        Assert.Equal(new DateTime(1993, 2, 3), result.ReleaseDate);
        Assert.Equal(75, result.Rating);
        Assert.Equal("https://media.example/object-box.png", result.CoverUrl);
        Assert.Equal("https://media.example/object-fanart.jpg", result.WallpaperUrl);
        Assert.Equal("https://media.example/object-screenshot.png", result.ScreenshotUrl);
        Assert.Equal("https://media.example/object-logo.png", result.LogoUrl);
        Assert.Equal("https://media.example/object-video.mp4", result.VideoUrl);
        Assert.Equal("https://media.example/object-marquee.png", result.MarqueeUrl);
        Assert.Equal("https://media.example/object-bezel.png", result.BezelUrl);
        Assert.Equal(new[] { "/api2/ssinfraInfos.php", "/api2/jeuRecherche.php" }, requestedPaths);
    }

    [Fact]
    public async Task SearchAsync_NetworkFailureDoesNotExposeCredentials()
    {
        const string developerPassword = "developer-secret";
        const string memberPassword = "member-secret";
        using var httpClient = new HttpClient(new StubHandler(_ =>
            throw new HttpRequestException($"Failed URI contained {developerPassword} and {memberPassword}")));
        var provider = new ScreenScraperProvider(
            new ScraperConfig
            {
                Username = "member",
                Password = memberPassword
            },
            httpClient,
            new ScreenScraperApplicationCredentials("developer", developerPassword));

        var exception = await Assert.ThrowsAsync<ScreenScraperException>(
            () => provider.SearchAsync("game"));
        Assert.Equal(ScreenScraperFailure.Network, exception.Failure);

        Assert.DoesNotContain(developerPassword, exception.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(memberPassword, exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(430)]
    [InlineData(431)]
    public async Task SearchAsync_RequestAllowanceResponse_ReportsExhaustedQuota(int statusCode)
    {
        using var httpClient = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage((HttpStatusCode)statusCode)));
        var provider = new ScreenScraperProvider(
            new ScraperConfig(),
            httpClient,
            new ScreenScraperApplicationCredentials("developer", "password"));

        var exception = await Assert.ThrowsAsync<MetadataQuotaExceededException>(
            () => provider.SearchAsync("game"));

        Assert.Contains("request limit", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConnectAsync_WithoutApplicationCredentials_DoesNotSendRequest()
    {
        var requestCount = 0;
        using var httpClient = new HttpClient(new StubHandler(_ =>
        {
            requestCount++;
            return JsonResponse("{}");
        }));
        var provider = new ScreenScraperProvider(
            new ScraperConfig(),
            httpClient,
            applicationCredentials: null);

        var error = await Assert.ThrowsAsync<ScreenScraperException>(() => provider.ConnectAsync());
        Assert.Equal(ScreenScraperFailure.Configuration, error.Failure);
        Assert.Equal(0, requestCount);
    }

    [Theory]
    [InlineData("""{"response":{"jeux":[]}}""")]
    [InlineData("""{"response":{"jeux":[{}]}}""")]
    public async Task SearchAsync_RecognizesBothNoMatchShapes(string json)
    {
        using var client = new HttpClient(new StubHandler(_ => JsonResponse(json)));
        var provider = new ScreenScraperProvider(new ScraperConfig(), client,
            new ScreenScraperApplicationCredentials("developer", "password"));
        Assert.Empty(await provider.SearchAsync("game"));
    }

    [Theory]
    [InlineData("""{"response":{}}""")]
    [InlineData("""{"response":{"jeux":{}}}""")]
    [InlineData("""{"response":{"jeux":[{"id":"7"}]}}""")]
    [InlineData("""{"response":{"jeux":[{"id":"7","nom":true}]}}""")]
    [InlineData("""{"response":{"jeux":[{"id":[],"nom":"Game"}]}}""")]
    [InlineData("""{"response":{"jeux":[null,false]}}""")]
    [InlineData("""{"response":{"erreur":{"detail":"devpassword=secret"}}}""")]
    [InlineData("""["unexpected"]""")]
    [InlineData("<html>outage</html>")]
    public async Task SearchAsync_InvalidResponsesNeverReportNoMatches(string json)
    {
        using var client = new HttpClient(new StubHandler(_ => JsonResponse(json)));
        var provider = new ScreenScraperProvider(new ScraperConfig(), client,
            new ScreenScraperApplicationCredentials("developer", "secret"));
        var error = await Assert.ThrowsAsync<ScreenScraperException>(() => provider.SearchAsync("game"));
        Assert.Equal(ScreenScraperFailure.Response, error.Failure);
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchAsync_PreservesUsableGamesAmongMalformedEntries()
    {
        using var client = new HttpClient(new StubHandler(_ => JsonResponse(
            """{"response":{"jeux":[null,{},{"id":99},{"id":7,"nom":"Game","medias":{"media_boitiers":false}},{"id":"7","nom":"Duplicate"}]}}""")));
        var provider = new ScreenScraperProvider(new ScraperConfig(), client,
            new ScreenScraperApplicationCredentials("developer", "password"));
        Assert.Equal("Game", Assert.Single(await provider.SearchAsync("game")).Title);
    }

    [Theory]
    [InlineData(401, "Restricted")]
    [InlineData(403, "Authentication")]
    [InlineData(408, "Timeout")]
    [InlineData(423, "Unavailable")]
    [InlineData(426, "ClientBlocked")]
    [InlineData(503, "Unavailable")]
    public async Task ConnectAsync_RetainsSanitizedFailureClassification(int status, string classification)
    {
        using var client = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("devpassword=secret") }));
        var provider = new ScreenScraperProvider(new ScraperConfig(), client,
            new ScreenScraperApplicationCredentials("developer", "secret"));
        var error = await Assert.ThrowsAsync<ScreenScraperException>(() => provider.ConnectAsync());
        Assert.Equal(classification, error.Failure.ToString());
        Assert.DoesNotContain("secret", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdentifyGameFileAsync_InvalidSuccessBodyIsNotAnUnknownRom()
    {
        using var client = new HttpClient(new StubHandler(_ => JsonResponse("""{"response":{"jeu":{}}}""")));
        var provider = new ScreenScraperProvider(new ScraperConfig(), client,
            new ScreenScraperApplicationCredentials("developer", "password"),
            new StubFingerprintService(new GameFileFingerprint(1, DateTime.UnixEpoch, "00000000",
                new string('0', 32), new string('0', 40))));
        var error = await Assert.ThrowsAsync<ScreenScraperException>(
            () => provider.IdentifyGameFileAsync("sega.mega-drive", "/games/unknown.zip"));
        Assert.Equal(ScreenScraperFailure.Response, error.Failure);
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class StubFingerprintService(GameFileFingerprint fingerprint)
        : IGameFileFingerprintService
    {
        public string? FilePath { get; private set; }

        public Task<GameFileFingerprint> CalculateAsync(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FilePath = filePath;
            return Task.FromResult(fingerprint);
        }
    }
}
