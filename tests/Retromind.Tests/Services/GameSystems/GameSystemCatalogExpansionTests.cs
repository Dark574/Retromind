using Retromind.Models;
using Retromind.Services.GameSystems;
using Retromind.Services.Scrapers;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.GameSystems;

public sealed class GameSystemCatalogExpansionTests
{
    [Theory]
    [InlineData("nintendo.3ds", new int[] { 17 }, new int[] { 37 }, new int[] { 4912 })]
    [InlineData("nintendo.new-3ds", new int[] { }, new int[] { 137 }, new int[] { })]
    [InlineData("nintendo.switch-2", new int[] { 296 }, new int[] { 508 }, new int[] { 5021 })]
    [InlineData("microsoft.xbox-series", new int[] { }, new int[] { 169 }, new int[] { 4981 })]
    [InlineData("commodore.16", new int[] { 99 }, new int[] { 93 }, new int[] { 5006 })]
    [InlineData("commodore.plus-4", new int[] { 99 }, new int[] { 94 }, new int[] { 5007 })]
    [InlineData("commodore.128", new int[] { }, new int[] { 15 }, new int[] { 4946 })]
    [InlineData("msx.msx2-plus", new int[] { 117 }, new int[] { }, new int[] { })]
    [InlineData("msx.turbo-r", new int[] { 118 }, new int[] { }, new int[] { })]
    [InlineData("atari.8-bit", new int[] { 43 }, new int[] { 65 }, new int[] { 4943, 30 })]
    [InlineData("nintendo.game-and-watch", new int[] { }, new int[] { 307 }, new int[] { 4950 })]
    public void ExpandedCatalogUsesProviderSpecificScopes(string id, int[] screen, int[] igdb, int[] gamesDb)
    {
        Assert.Equal(id, GameSystemCatalog.Find(id)?.Id);
        Assert.Equal(screen.Length > 0, ScreenScraperSystemCatalog.TryGetSystemIds(id, out var screenIds));
        Assert.Equal(igdb.Length > 0, IgdbSystemCatalog.TryGetPlatformIds(id, out var igdbIds));
        Assert.Equal(gamesDb.Length > 0, TheGamesDbSystemCatalog.TryGetPlatformIds(id, out var gamesDbIds));
        Assert.Equal(screen, screenIds);
        Assert.Equal(igdb, igdbIds);
        Assert.Equal(gamesDb, gamesDbIds);
    }

    [Fact]
    public void SharedProviderGroupsRemainSearchableButCannotConfirmNarrowSystemsInBulk()
    {
        using var client = new HttpClient();
        var config = new ScraperConfig();
        var screen = new ScreenScraperProvider(config, client);
        var igdb = new IgdbProvider(config, client);
        var gamesDb = new TheGamesDbProvider(config, client);

        Assert.True(screen.SupportsGameSystem("commodore.16"));
        Assert.Empty(((IGameSystemPlatformMatcher)screen).GetBulkPlatformIds("commodore.16"));
        Assert.True(igdb.SupportsGameSystem("commodore.128"));
        Assert.Empty(((IGameSystemPlatformMatcher)igdb).GetBulkPlatformIds("commodore.128"));
        Assert.True(gamesDb.SupportsGameSystem("msx.msx2"));
        Assert.Empty(((IGameSystemPlatformMatcher)gamesDb).GetBulkPlatformIds("msx.msx2"));
        Assert.Equal(new[] { 4943, 30 }, ((IGameSystemPlatformMatcher)gamesDb).GetBulkPlatformIds("atari.8-bit"));
        Assert.Equal(new[] { 137 }, ((IGameSystemPlatformMatcher)igdb).GetBulkPlatformIds("nintendo.new-3ds"));
    }

    [Fact]
    public void ChoicesCanFindSystemsByNameAndIdAndKeepUnknownAssignments()
    {
        var options = GameSystemSelectionOption.Create("Inherit", "future.custom");
        Assert.True(options.Count > 100);
        Assert.Null(options[0].Id);
        Assert.Equal("future.custom", GameSystemSelectionOption.Find(options, "future.custom")?.Id);
        Assert.Equal("nintendo.new-3ds", Assert.Single(options, x => x.Matches("new 3DS")).Id);
        Assert.Equal("sony.playstation-5", Assert.Single(options, x => x.Matches("playstation-5")).Id);
        Assert.DoesNotContain(options, x => x.Matches("unlisted model"));
    }
}
