using Retromind.Models;
using Retromind.Services.Scrapers;

namespace Retromind.Tests.Services;

public sealed class ScraperMatchEvaluatorTests
{
    [Theory]
    [InlineData("PlayStation", "Sony PlayStation")]
    [InlineData("PS1", "PlayStation 1")]
    [InlineData("PC", "PC (Microsoft Windows)")]
    [InlineData("Mega Drive", "Genesis")]
    [InlineData("PC Engine", "TurboGrafx-16")]
    [InlineData("GBA", "Nintendo Game Boy Advance")]
    [InlineData("MAME", "Arcade (MAME)")]
    public void SelectBestMatch_UnambiguousPlatformAliasesReceiveBonus(
        string itemPlatform,
        string resultPlatform)
    {
        var decision = Evaluate(itemPlatform, resultPlatform);

        Assert.Equal(ScraperMatchStatus.Match, decision.Status);
        Assert.Equal(1.04, decision.Score, precision: 10);
    }

    [Theory]
    [InlineData("PlayStation", "PlayStation 2")]
    [InlineData("PC", "PC Engine")]
    [InlineData("Nintendo DS", "Nintendo Switch")]
    [InlineData("Game Boy", "Game Boy Color")]
    [InlineData("Xbox", "Xbox 360")]
    [InlineData("Neo Geo", "Neo Geo CD")]
    public void SelectBestMatch_RelatedButDifferentPlatformsDoNotReceiveBonus(
        string itemPlatform,
        string resultPlatform)
    {
        var decision = Evaluate(itemPlatform, resultPlatform);

        Assert.Equal(ScraperMatchStatus.Match, decision.Status);
        Assert.Equal(1.0, decision.Score, precision: 10);
    }

    [Fact]
    public void SelectBestMatch_MultiPlatformResultMatchesAnExactAlternative()
    {
        var decision = Evaluate("Linux", "PC (Microsoft Windows), Linux");

        Assert.Equal(1.04, decision.Score, precision: 10);
    }

    [Theory]
    [InlineData("Game: Subtitle", "Game : Subtitle Deluxe Edition")]
    [InlineData("Game: Subtitle Deluxe Edition", "Game : Subtitle")]
    [InlineData("Game: Subtitle Deluxe Edition", "Game : Subtitle Director’s Cut")]
    [InlineData("Game: Subtitle", "Game : Subtitle (Gold Edition) (Europe)")]
    [InlineData("Game: Subtitle (Gold Edition) (En).xex", "Game : Subtitle")]
    [InlineData("Game: Subtitle", "Game : Subtitle Remastered")]
    [InlineData("Game: Subtitle Remastered Deluxe Edition", "Game : Subtitle Deluxe Edition")]
    [InlineData("Game: Subtitle GOTY", "Game : Subtitle Definitive Edition")]
    [InlineData("Game: Subtitle Deluxe Edition (Beta 1).rom", "Game : Subtitle (Beta 1)")]
    [InlineData("Game: Subtitle Deluxe Edition (Beta 1).rom", "Game : Subtitle Deluxe Edition (Beta 2)")]
    [InlineData("Animal Crossing: New Leaf", "Animal Crossing : New Leaf - Welcome Amiibo")]
    [InlineData("Animal Crossing: New Leaf (Welcome Amiibo)", "Animal Crossing : New Leaf")]
    [InlineData("Yakuza 3", "Yakuza 4")]
    [InlineData("Yakuza III", "Yakuza 4")]
    [InlineData("Game: Subtitle (Beta 1) (En).xex", "Game : Subtitle (Beta 2)")]
    [InlineData("Game: Subtitle (Beta 1).rvz", "Game : Subtitle")]
    [InlineData("Game: Subtitle (Prototype) (USA) (En).wua", "Game : Subtitle (Unlicensed)")]
    [InlineData("Game: Subtitle (Unlicensed).pkg", "Game : Subtitle")]
    [InlineData("Game: Subtitle", "Game : Subtitle (Prototype)")]
    [InlineData("Game: Subtitle", "Entirely unrelated title")]
    public void BulkMatch_RejectsWrongEditionsSequelsAndReleaseTags(string original, string candidate)
    {
        var decision = ScraperMatchEvaluator.SelectBestBulkMatch(original, GameSearchTitle.Clean(original),
            [new ScraperSearchResult { Title = candidate }], null, null);

        Assert.Equal(ScraperMatchStatus.NoMatch, decision.Status);
    }

    [Theory]
    [InlineData("Game: Subtitle GOTY", "Game : Subtitle (Game of the Year Edition)")]
    [InlineData("Game: Subtitle - Game-of-the-Year", "Game : Subtitle (GOTY Edition) (Europe)")]
    [InlineData("Game: Subtitle [Deluxe Edition] (En).wua", "Game — Subtitle: Deluxe Edition")]
    [InlineData("Game: Subtitle (Director's Cut)", "Game : Subtitle — Director Cut")]
    [InlineData("Game: Subtitle (Collector's Edition)", "Game : Subtitle — Collector Edition")]
    [InlineData("Game: Subtitle Remastered Deluxe Edition", "Game : Subtitle Deluxe Edition Remastered")]
    [InlineData("Game: Subtitle Deluxe Edition (Beta 1).rom", "Game : Subtitle Deluxe Edition (Beta 1)")]
    [InlineData("Game: Subtitle", "Game : Subtitle")]
    [InlineData("Director's Cut", "Director’s Cut")]
    public void BulkMatch_AcceptsSameEditionAndExplicitAliases(string original, string candidate)
    {
        var decision = ScraperMatchEvaluator.SelectBestBulkMatch(original, GameSearchTitle.Clean(original),
            [new ScraperSearchResult { Title = candidate }], null, null);

        Assert.Equal(ScraperMatchStatus.Match, decision.Status);
    }

    [Theory]
    [InlineData("Pokémon Gold", "Pokémon Silver")]
    [InlineData("Mystical Quest Complete", "Mystical Quest")]
    [InlineData("Agent Special", "Agent")]
    [InlineData("Gold Edition Quest", "Gold Editions Quest")]
    public void BulkMatch_KeepsMeaningfulWordsInTitleScoring(string original, string candidate)
    {
        var candidates = new[] { new ScraperSearchResult { Title = candidate } };
        var ordinary = ScraperMatchEvaluator.SelectBestMatch(original, candidates);
        var bulk = ScraperMatchEvaluator.SelectBestBulkMatch(original, GameSearchTitle.Clean(original),
            candidates, null, null);

        Assert.True(ordinary.Score > 0);
        Assert.Equal(ordinary, bulk);
    }

    [Fact]
    public void BulkMatch_SelectsOnlyMatchingEditionFromMultipleCandidates()
    {
        var correct = new ScraperSearchResult { Title = "Game : Subtitle Game of the Year Edition" };
        var baseGame = new ScraperSearchResult { Title = "Game : Subtitle" };
        var otherEdition = new ScraperSearchResult { Title = "Game : Subtitle Deluxe Edition" };

        var decision = ScraperMatchEvaluator.SelectBestBulkMatch("Game: Subtitle GOTY", "Game: Subtitle GOTY",
            [baseGame, otherEdition, correct], null, null);

        Assert.Equal(ScraperMatchStatus.Match, decision.Status);
        Assert.Same(correct, decision.BestCandidate);
        Assert.Equal(0d, decision.RunnerUpScore);

        var incompatible = ScraperMatchEvaluator.SelectBestBulkMatch("Game: Subtitle GOTY", "Game: Subtitle GOTY",
            [baseGame, otherEdition], null, null);

        Assert.Equal(ScraperMatchStatus.NoMatch, incompatible.Status);
    }

    [Fact]
    public void BulkMatch_PrefersNewLeafOverWelcomeAmiibo()
    {
        var original = new ScraperSearchResult { Title = "Animal Crossing : New Leaf" };
        var variant = new ScraperSearchResult { Title = "Animal Crossing : New Leaf - Welcome Amiibo" };
        var decision = ScraperMatchEvaluator.SelectBestBulkMatch("Animal Crossing: New Leaf (En).3ds",
            "Animal Crossing: New Leaf", [variant, original], null, null);

        Assert.Equal(ScraperMatchStatus.Match, decision.Status);
        Assert.Same(original, decision.BestCandidate);
    }

    [Fact]
    public void BulkMatch_DoesNotAutomaticallyPickBetweenIdenticalCandidates()
    {
        var decision = ScraperMatchEvaluator.SelectBestBulkMatch("Game: Subtitle", "Game: Subtitle",
            [new ScraperSearchResult { Id = "1", Title = "Game : Subtitle" },
                new ScraperSearchResult { Id = "2", Title = "Game - Subtitle" }], null, null);

        Assert.Equal(ScraperMatchStatus.Ambiguous, decision.Status);
    }

    private static ScraperMatchDecision Evaluate(string itemPlatform, string resultPlatform)
    {
        return ScraperMatchEvaluator.SelectBestMatch(
            "Test Game",
            [new ScraperSearchResult { Title = "Test Game", Platform = resultPlatform }],
            itemPlatform);
    }
}
