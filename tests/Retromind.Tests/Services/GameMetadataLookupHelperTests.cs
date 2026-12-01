using Retromind.Models;
using Retromind.Services.Scrapers;

namespace Retromind.Tests.Services;

public sealed class GameMetadataLookupHelperTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchAsync_ExactFileMatch_SkipsTitleSearch(bool useBulkSearch)
    {
        var filePath = Path.GetTempFileName();
        try
        {
            var provider = new StubGameProvider
            {
                IdentifiedResult = new ScraperSearchResult { Id = "42", Title = "Exact game", ProviderPlatformIds = [1] }
            };

            var result = await GameMetadataLookupHelper.SearchAsync(
                provider,
                "Approximate title",
                "sega.mega-drive",
                filePath,
                useBulkSearch: useBulkSearch);

            Assert.True(result.IsExactMatch);
            Assert.Equal("Exact game", Assert.Single(result.Results).Title);
            Assert.Equal(1, provider.IdentifyCalls);
            Assert.Equal(0, provider.SystemSearchCalls);
            Assert.Equal(0, provider.GenericSearchCalls);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    [Fact]
    public async Task SearchAsync_BulkLookup_UsesSystemConstrainedBulkCapability()
    {
        var provider = new StubGameProvider
        {
            BulkSystemResults =
            [
                new ScraperSearchResult
                {
                    Id = "46",
                    Title = "Filtered bulk result", ProviderPlatformIds = [1]
                }
            ]
        };

        var result = await GameMetadataLookupHelper.SearchAsync(
            provider,
            "Game title",
            gameSystemId: "sega.mega-drive",
            gameFilePath: null,
            useBulkSearch: true);

        Assert.Equal(
            "Filtered bulk result",
            Assert.Single(result.Results).Title);
        Assert.Equal(1, provider.BulkSystemSearchCalls);
        Assert.Equal(0, provider.SystemSearchCalls);
        Assert.Equal(0, provider.BulkSearchCalls);
        Assert.Equal(0, provider.GenericSearchCalls);
    }

    [Fact]
    public async Task SearchAsync_UnknownFile_UsesSystemConstrainedTitleFallback()
    {
        var filePath = Path.GetTempFileName();
        try
        {
            var provider = new StubGameProvider
            {
                SystemResults = new List<ScraperSearchResult>
                {
                    new() { Id = "43", Title = "Title fallback" }
                }
            };

            var result = await GameMetadataLookupHelper.SearchAsync(
                provider,
                "Game title",
                "sega.mega-drive",
                filePath);

            Assert.False(result.IsExactMatch);
            Assert.Equal("Title fallback", Assert.Single(result.Results).Title);
            Assert.Equal(1, provider.IdentifyCalls);
            Assert.Equal(1, provider.SystemSearchCalls);
            Assert.Equal(0, provider.GenericSearchCalls);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    [Fact]
    public async Task SearchAsync_WithoutSupportedSystem_UsesGenericTitleSearch()
    {
        var provider = new StubGameProvider
        {
            SupportsSystems = false,
            GenericResults = new List<ScraperSearchResult>
            {
                new() { Id = "44", Title = "Generic fallback" }
            }
        };

        var result = await GameMetadataLookupHelper.SearchAsync(
            provider,
            "Game title",
            "unsupported",
            "/does/not/exist.rom");

        Assert.False(result.IsExactMatch);
        Assert.Equal("Generic fallback", Assert.Single(result.Results).Title);
        Assert.Equal(0, provider.IdentifyCalls);
        Assert.Equal(0, provider.SystemSearchCalls);
        Assert.Equal(1, provider.GenericSearchCalls);
    }

    [Fact]
    public async Task SearchAsync_BulkLookup_UsesProviderBulkSearchCapability()
    {
        var provider = new StubGameProvider
        {
            SupportsSystems = false,
            BulkResults = new List<ScraperSearchResult>
            {
                new() { Id = "45", Title = "Bulk result" }
            }
        };

        var result = await GameMetadataLookupHelper.SearchAsync(
            provider,
            "Game title",
            gameSystemId: null,
            gameFilePath: null,
            useBulkSearch: true);

        Assert.Equal("Bulk result", Assert.Single(result.Results).Title);
        Assert.Equal(1, provider.BulkSearchCalls);
        Assert.Equal(0, provider.GenericSearchCalls);
    }

    [Theory]
    [InlineData("Sonic the Hedgehog (USA, Europe) (Rev 1).bin", "Sonic the Hedgehog")]
    [InlineData("Mario Kart 7 (Europe) (En,Fr,De) (v1.1).3ds", "Mario Kart 7")]
    [InlineData("Sonic the Hedgehog.nes.zip", "Sonic the Hedgehog")]
    [InlineData("Star Wars Episode III: Revenge of the Sith (Europe) [!]", "Star Wars Episode III: Revenge of the Sith")]
    [InlineData("Street Fighter II (Champion Edition) (Japan)", "Street Fighter II (Champion Edition)")]
    [InlineData("Game (Revenge) (Rev A)", "Game (Revenge)")]
    [InlineData("Game (B) [a1]", "Game (B)")]
    [InlineData("Game (Disc 12) [T+Eng]", "Game")]
    [InlineData("The Legend of Zelda: Ocarina of Time", "The Legend of Zelda: Ocarina of Time")]
    [InlineData("Game (Director's Cut) [Special Edition]", "Game (Director's Cut) [Special Edition]")]
    public void CleanTitle_RemovesOnlyTechnicalSuffixes(string original, string expected) =>
        Assert.Equal(expected, GameSearchTitle.Clean(original));

    [Theory]
    [InlineData("The Legend of Zelda: Ocarina of Time", "Ocarina of Time")]
    [InlineData("Uncharted 2: Among Thieves", "Uncharted 2")]
    [InlineData("Banjo-Kazooie: Nuts & Bolts", "Banjo-Kazooie")]
    public async Task ManualLookup_UsesBoundedAlternativesWithSameFilter(string title, string successfulPhrase)
    {
        var provider = new StubGameProvider
        {
            SystemSearch = phrase => phrase == successfulPhrase ? [new() { Id = "123", Title = title }] : []
        };
        var original = new MediaItem(title);
        var result = await GameMetadataLookupHelper.SearchAsync(
            provider, original.Title, "nintendo.n64", null, allowTitleAlternatives: true);

        Assert.Single(result.Results);
        Assert.Equal(successfulPhrase, result.SearchTitle);
        Assert.Equal(title, original.Title);
        Assert.InRange(provider.SystemSearchCalls, 2, 3);
        Assert.All(provider.SystemQueries, request => Assert.Equal("nintendo.n64", request.SystemId));
        Assert.Equal(0, provider.GenericSearchCalls);
    }

    [Fact]
    public async Task BulkLookup_SkipsUnsupportedPlatformBeforeAnySearch()
    {
        var provider = new StubGameProvider { SupportsSystems = false };
        var result = await GameMetadataLookupHelper.SearchAsync(
            provider, "Title", "future.unknown", null, useBulkSearch: true);
        Assert.Equal(GameMetadataLookupStatus.UnsupportedSystem, result.Status);
        Assert.Equal(0, provider.GenericSearchCalls + provider.BulkSearchCalls + provider.IdentifyCalls);
    }

    [Fact]
    public async Task BulkLookup_DoesNotTreatCatalogGroupingAsPlatformProof()
    {
        var provider = new StubGameProvider { BulkPlatformIds = [] };
        var result = await GameMetadataLookupHelper.SearchAsync(
            provider, "Title", "commodore.128", null, useBulkSearch: true);
        Assert.Equal(GameMetadataLookupStatus.AmbiguousSystem, result.Status);
        Assert.Equal(0, provider.BulkSystemSearchCalls + provider.IdentifyCalls);
    }

    [Fact]
    public async Task BulkLookup_RejectsWrongAndMissingPlatformsBeforeTitleScoring()
    {
        var provider = new StubGameProvider
        {
            BulkPlatformIds = [14, 15],
            BulkSystemResults =
            [
                new() { Id = "port", Title = "Episode 2", ProviderPlatformIds = [16] },
                new() { Id = "missing", Title = "Episode 2" },
                new() { Id = "ok", Title = "Episode 2", ProviderPlatformIds = [15, 16] }
            ]
        };
        var result = await GameMetadataLookupHelper.SearchAsync(
            provider, "Episode 2 (Japan).nes.zip", "nintendo.n64", null, useBulkSearch: true);

        Assert.Equal("ok", Assert.Single(result.Results).Id);
        Assert.Equal("Episode 2", result.SearchTitle);
        Assert.Equal(3, provider.BulkSystemResults.Count);
    }

    [Fact]
    public async Task BulkLookup_RejectsPlatformMismatchOnExactRomWithoutTitleFallback()
    {
        var provider = new StubGameProvider
        {
            BulkPlatformIds = [14],
            IdentifiedResult = new() { Id = "rom", Title = "Title", ProviderPlatformIds = [16] }
        };
        var path = Path.GetTempFileName();
        try
        {
            var result = await GameMetadataLookupHelper.SearchAsync(
                provider, "Title", "nintendo.n64", path, useBulkSearch: true);

            Assert.Equal(GameMetadataLookupStatus.NoCompatiblePlatform, result.Status);
            Assert.Empty(result.Results);
            Assert.Equal(1, provider.IdentifyCalls);
            Assert.Equal(0, provider.SystemSearchCalls + provider.BulkSystemSearchCalls);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ManualLookup_DoesNotRetryMalformedResponses()
    {
        var provider = new StubGameProvider
        {
            SystemSearch = _ => throw new ScreenScraperException(ScreenScraperFailure.Response, "Invalid response")
        };
        await Assert.ThrowsAsync<ScreenScraperException>(() => GameMetadataLookupHelper.SearchAsync(
            provider, "An adventure: Subtitle", "nintendo.n64", null, allowTitleAlternatives: true));
        Assert.Equal(1, provider.SystemSearchCalls);
    }

    private sealed class StubGameProvider : IMetadataProvider, IGameFileMetadataProvider, IBulkMetadataProvider, IBulkGameSystemMetadataProvider, IGameSystemPlatformMatcher
    {
        public bool SupportsSystems { get; init; } = true;
        public IReadOnlyList<int> BulkPlatformIds { get; init; } = [1];
        public Func<string, List<ScraperSearchResult>>? SystemSearch { get; init; }
        public List<(string Query, string SystemId)> SystemQueries { get; } = new();

        public IReadOnlyList<int> GetBulkPlatformIds(string gameSystemId) => BulkPlatformIds;
        public ScraperSearchResult? IdentifiedResult { get; init; }
        public List<ScraperSearchResult> SystemResults { get; init; } = new();
        public List<ScraperSearchResult> GenericResults { get; init; } = new();
        public List<ScraperSearchResult> BulkResults { get; init; } = new();
        public List<ScraperSearchResult> BulkSystemResults { get; init; } = new();

        public int IdentifyCalls { get; private set; }
        public int SystemSearchCalls { get; private set; }
        public int GenericSearchCalls { get; private set; }
        public int BulkSearchCalls { get; private set; }
        public int BulkSystemSearchCalls { get; private set; }

        public Task<bool> ConnectAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public bool SupportsGameSystem(string? gameSystemId) => SupportsSystems;

        public Task<List<ScraperSearchResult>> SearchForBulkByGameSystemAsync(
            string query,
            string gameSystemId,
            CancellationToken cancellationToken = default)
        {
            BulkSystemSearchCalls++;
            return Task.FromResult(BulkSystemResults);
        }

        public Task<ScraperSearchResult?> IdentifyGameFileAsync(
            string gameSystemId,
            string filePath,
            CancellationToken cancellationToken = default)
        {
            IdentifyCalls++;
            return Task.FromResult(IdentifiedResult);
        }

        public Task<List<ScraperSearchResult>> SearchByGameSystemAsync(
            string query,
            string gameSystemId,
            CancellationToken cancellationToken = default)
        {
            SystemSearchCalls++;
            SystemQueries.Add((query, gameSystemId));
            return Task.FromResult(SystemSearch?.Invoke(query) ?? SystemResults);
        }

        public Task<List<ScraperSearchResult>> SearchAsync(
            string query,
            CancellationToken cancellationToken = default)
        {
            GenericSearchCalls++;
            return Task.FromResult(GenericResults);
        }

        public Task<List<ScraperSearchResult>> SearchForBulkAsync(
            string query,
            CancellationToken cancellationToken = default)
        {
            BulkSearchCalls++;
            return Task.FromResult(BulkResults);
        }
    }
}
