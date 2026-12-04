using Retromind.Models;
using Retromind.Services.Scrapers;

namespace Retromind.Tests.Services;

public sealed class GameMetadataLookupHelperTests
{
    [Theory]
    [InlineData(new[] { 4 }, true)]
    [InlineData(new[] { 1 }, false)]
    [InlineData(new int[0], true)]
    [InlineData(new[] { 1, 4 }, true)]
    public async Task ManualFileLookup_OnlyContradictoryPlatformsFallBack(int[] platforms, bool exact)
    {
        var path = Path.GetTempFileName();
        try
        {
            var fileMatch = new ScraperSearchResult { Id = "file", ProviderPlatformIds = platforms };
            var titleMatch = new ScraperSearchResult { Id = "title", ProviderPlatformIds = [4] };
            var provider = new StubGameProvider
            {
                BulkPlatformIds = [4],
                IdentifiedResult = fileMatch,
                SystemResults = [titleMatch],
                GenericResults = [titleMatch]
            };

            var filtered = await GameMetadataLookupHelper.SearchAsync(provider, "Fixture", "nintendo.snes", path);
            Assert.Equal(exact, filtered.IsExactMatch);
            Assert.Same(exact ? fileMatch : titleMatch, Assert.Single(filtered.Results));
            Assert.Equal(exact ? 0 : 1, provider.SystemSearchCalls);

            var allSystems = await GameMetadataLookupHelper.SearchAsync(provider, "Fixture", null, path);
            Assert.False(allSystems.IsExactMatch);
            Assert.Single(allSystems.Results);
            Assert.Equal(1, provider.IdentifyCalls);
            Assert.Equal(1, provider.GenericSearchCalls);
        }
        finally { File.Delete(path); }
    }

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
    [InlineData("The Legend of Zelda: The Wind Waker HD (Europe) (En) (Rev 2).wua", "The Legend of Zelda: The Wind Waker HD")]
    [InlineData("Halo 3 (USA, En, Rev 1).XEX", "Halo 3")]
    [InlineData("Metroid Prime (Japan) [Ja].rvz.zip", "Metroid Prime")]
    [InlineData("Journey (Europe) (En, Fr, De).pkg", "Journey")]
    [InlineData("Game (Disc 2 of 3) (De).img", "Game")]
    [InlineData("Game (USA).a78", "Game")]
    [InlineData("Game (Japan) (Ja).mx2", "Game")]
    [InlineData("Game (Europe).pbp", "Game")]
    [InlineData("Game (USA).cxi", "Game")]
    [InlineData("Animal Crossing: New Leaf (Welcome Amiibo) (USA) (En).3ds", "Animal Crossing: New Leaf (Welcome Amiibo)")]
    [InlineData("Game (Europe, Deluxe Edition) (Rev 1).wua", "Game (Europe, Deluxe Edition)")]
    [InlineData("Game (En, ???) (USA).iso", "Game (En, ???)")]
    [InlineData("Game (En,)", "Game (En,)")]
    [InlineData("Game (English Edition) (EU Server)", "Game (English Edition) (EU Server)")]
    [InlineData("Game (USA) (En).unknown", "Game (USA) (En).unknown")]
    [InlineData("Game.exe", "Game.exe")]
    [InlineData("Game.elf", "Game.elf")]
    [InlineData("Game.sh", "Game.sh")]
    public void CleanTitle_RemovesOnlyTechnicalSuffixes(string original, string expected) =>
        Assert.Equal(expected, GameSearchTitle.Clean(original));

    [Theory]
    [InlineData("Épisode II: Un défi & deux héros (Deluxe Edition)", "Épisode II : Un défi & deux héros (Deluxe Edition)", "Épisode II: Un défi & deux héros (Deluxe Edition)")]
    [InlineData("Banjo-Kazooie - Nuts & Bolts", "Banjo-Kazooie - Nuts & Bolts", "Banjo-Kazooie : Nuts & Bolts")]
    [InlineData("Yoshi's Island : Super Mario Advance 3", "Yoshi's Island : Super Mario Advance 3", null)]
    [InlineData("DRIV3R", "DRIV3R", null)]
    [InlineData("X-Men 2", "X-Men 2", null)]
    [InlineData("The Game (Part: One)", "The Game (Part: One)", null)]
    [InlineData("The Game: Part 1: Arrival", "The Game : Part 1: Arrival", "The Game: Part 1: Arrival")]
    [InlineData("Mission 12:30", "Mission 12:30", null)]
    [InlineData("Game://World", "Game://World", null)]
    [InlineData("A::B", "A::B", null)]
    [InlineData("Game: ", "Game: ", null)]
    public void ScreenScraperQueries_PreservesMeaningfulTitleContent(string title, string first, string? fallback) =>
        Assert.Equal((first, fallback), GameSearchTitle.ScreenScraperQueries(title));

    [Fact]
    public async Task ManualLookup_OtherProviderUsesExistingQueriesWithoutScreenScraperVariants()
    {
        var provider = new StubGameProvider();
        await GameMetadataLookupHelper.SearchAsync(provider, "Animal Crossing: New Leaf", "nintendo.3ds", null,
            allowTitleAlternatives: true);

        Assert.Equal(["Animal Crossing: New Leaf", "New Leaf", "Animal Crossing"],
            provider.SystemQueries.Select(request => request.Query));
    }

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
