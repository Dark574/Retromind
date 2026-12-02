using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Retromind.Models;

namespace Retromind.Services.Scrapers;

public enum ScraperMatchStatus
{
    Match,
    Ambiguous,
    NoMatch
}

public sealed record ScraperMatchDecision(
    ScraperMatchStatus Status,
    ScraperSearchResult? BestCandidate,
    double Score,
    ScraperSearchResult? RunnerUpCandidate,
    double? RunnerUpScore);

/// <summary>
/// Selects only sufficiently reliable automatic matches from scraper search results.
/// Provider ordering is retained as a final tie-breaker, but never establishes confidence by itself.
/// </summary>
public static class ScraperMatchEvaluator
{
    private const double MinimumAcceptedScore = 0.88;
    private const double MinimumLeadOverRunnerUp = 0.06;
    private const int ShortTitleLength = 4;

    private static readonly char[] PlatformSeparators = [',', '/', ';', '|', '&'];

    private static readonly HashSet<string> PlatformVendorPrefixes = new(StringComparer.Ordinal)
    {
        "atari",
        "bandai",
        "commodore",
        "mattel",
        "microsoft",
        "nec",
        "nintendo",
        "sega",
        "snk",
        "sony"
    };

    // Only unambiguous full-name aliases belong here. Platform matching is a
    // confidence bonus, so an unknown spelling is safer than a false match.
    private static readonly Dictionary<string, string> PlatformAliases = new(StringComparer.Ordinal)
    {
        ["pc"] = "pc",
        ["windows"] = "pc",
        ["microsoft windows"] = "pc",
        ["pc windows"] = "pc",
        ["pc microsoft windows"] = "pc",
        ["dos"] = "dos",
        ["ms dos"] = "dos",
        ["pc dos"] = "dos",
        ["pc ms dos"] = "dos",
        ["mac"] = "macos",
        ["mac os"] = "macos",
        ["macos"] = "macos",
        ["os x"] = "macos",
        ["playstation"] = "playstation",
        ["playstation 1"] = "playstation",
        ["ps1"] = "playstation",
        ["psx"] = "playstation",
        ["playstation 2"] = "playstation 2",
        ["ps2"] = "playstation 2",
        ["playstation portable"] = "playstation portable",
        ["psp"] = "playstation portable",
        ["nintendo entertainment system"] = "nes",
        ["nintendo entertainment system nes"] = "nes",
        ["entertainment system"] = "nes",
        ["nes"] = "nes",
        ["super nintendo"] = "snes",
        ["super nintendo entertainment system"] = "snes",
        ["super nintendo snes"] = "snes",
        ["super famicom"] = "snes",
        ["snes"] = "snes",
        ["nintendo 64"] = "nintendo 64",
        ["n64"] = "nintendo 64",
        ["nintendo ds"] = "nintendo ds",
        ["nds"] = "nintendo ds",
        ["ds"] = "nintendo ds",
        ["game boy"] = "game boy",
        ["gb"] = "game boy",
        ["game boy color"] = "game boy color",
        ["gbc"] = "game boy color",
        ["game boy advance"] = "game boy advance",
        ["gba"] = "game boy advance",
        ["gamecube"] = "gamecube",
        ["mega drive"] = "mega drive",
        ["genesis"] = "mega drive",
        ["sega cd"] = "mega cd",
        ["mega cd"] = "mega cd",
        ["pc engine"] = "pc engine",
        ["turbografx 16"] = "pc engine",
        ["pc engine cd"] = "pc engine cd",
        ["turbografx cd"] = "pc engine cd",
        ["commodore 64"] = "c64",
        ["c64"] = "c64",
        ["mame"] = "arcade",
        ["arcade mame"] = "arcade"
    };

    private static readonly (string Suffix, Edition Edition)[] EditionSuffixes =
    [
        (" game of the year edition", Edition.GameOfTheYear),
        (" game of the year", Edition.GameOfTheYear),
        (" collectors edition", Edition.Collectors),
        (" collector edition", Edition.Collectors),
        (" definitive edition", Edition.Definitive),
        (" complete edition", Edition.Complete),
        (" enhanced edition", Edition.Enhanced),
        (" special edition", Edition.Special),
        (" deluxe edition", Edition.Deluxe),
        (" gold edition", Edition.Gold),
        (" goty edition", Edition.GameOfTheYear),
        (" directors cut", Edition.DirectorsCut),
        (" director cut", Edition.DirectorsCut),
        (" remastered", Edition.Remastered),
        (" goty", Edition.GameOfTheYear)
    ];

    private static readonly Dictionary<string, string> RomanNumerals = new(StringComparer.Ordinal)
    {
        ["ii"] = "2",
        ["iii"] = "3",
        ["iv"] = "4",
        ["v"] = "5",
        ["vi"] = "6",
        ["vii"] = "7",
        ["viii"] = "8",
        ["ix"] = "9",
        ["x"] = "10"
    };

    public static ScraperMatchDecision SelectBestMatch(
        string title,
        IReadOnlyList<ScraperSearchResult> results,
        string? platform = null,
        DateTime? releaseDate = null) =>
        SelectBestMatch(title, results, platform, releaseDate, originalBulkTitle: null);

    internal static ScraperMatchDecision SelectBestBulkMatch(
        string originalTitle,
        string searchTitle,
        IReadOnlyList<ScraperSearchResult> results,
        string? platform,
        DateTime? releaseDate) =>
        SelectBestMatch(searchTitle, results, platform, releaseDate, originalTitle);

    private static ScraperMatchDecision SelectBestMatch(
        string title,
        IReadOnlyList<ScraperSearchResult> results,
        string? platform,
        DateTime? releaseDate,
        string? originalBulkTitle)
    {
        if (string.IsNullOrWhiteSpace(title) || results.Count == 0)
            return new ScraperMatchDecision(ScraperMatchStatus.NoMatch, null, 0, null, null);

        var validateBulk = originalBulkTitle != null;
        var (baseTitle, releaseTags) = validateBulk ? GameSearchTitle.ParseForMatching(originalBulkTitle) : default;
        var scoringTitle = GetScoringTitle(releaseTags != null ? baseTitle : title, baseTitle);
        if (scoringTitle.Normalized.Length == 0)
            return new ScraperMatchDecision(ScraperMatchStatus.NoMatch, null, 0, null, null);

        var scored = results
            .Select((result, index) => new ScoredResult(
                result,
                ScoreCandidate(scoringTitle, result, platform, releaseDate, validateBulk, releaseTags),
                index))
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.ProviderOrder)
            .ToList();

        var best = scored[0];
        var runnerUp = scored.Count > 1 ? scored[1] : null;
        var runnerUpScore = runnerUp?.Score;
        if (best.Score < MinimumAcceptedScore)
        {
            return new ScraperMatchDecision(
                ScraperMatchStatus.NoMatch,
                best.Result,
                best.Score,
                runnerUp?.Result,
                runnerUpScore);
        }

        if (runnerUpScore.HasValue && best.Score - runnerUpScore.Value < MinimumLeadOverRunnerUp)
        {
            return new ScraperMatchDecision(
                ScraperMatchStatus.Ambiguous,
                best.Result,
                best.Score,
                runnerUp?.Result,
                runnerUpScore);
        }

        return new ScraperMatchDecision(
            ScraperMatchStatus.Match,
            best.Result,
            best.Score,
            runnerUp?.Result,
            runnerUpScore);
    }

    private static double ScoreCandidate(
        ScoringTitle title,
        ScraperSearchResult result,
        string? platform,
        DateTime? releaseDate,
        bool validateBulk,
        HashSet<string>? releaseTags)
    {
        string? candidateBaseTitle = null;
        if (validateBulk)
        {
            var (baseTitle, candidateTags) = GameSearchTitle.ParseForMatching(result.Title);
            // A cleaned query can find other releases. Only compare base titles after confirming the qualifiers.
            if (releaseTags == null ? candidateTags != null : candidateTags == null || !releaseTags.SetEquals(candidateTags))
                return 0;

            candidateBaseTitle = baseTitle;
        }

        var candidate = GetScoringTitle(releaseTags != null ? candidateBaseTitle! : result.Title, candidateBaseTitle);
        if (candidate.Normalized.Length == 0 || (validateBulk && title.Editions != candidate.Editions))
            return 0;

        var titleScore = ScoreTitles(title, candidate);
        if (titleScore <= 0)
            return 0;

        var score = titleScore;

        if (PlatformsMatch(platform, result.Platform))
            score += 0.04;

        if (releaseDate.HasValue && result.ReleaseDate.HasValue)
        {
            var yearDifference = Math.Abs(releaseDate.Value.Year - result.ReleaseDate.Value.Year);
            score += yearDifference switch
            {
                0 => 0.04,
                1 => 0.02,
                > 2 => -0.04,
                _ => 0
            };
        }

        return score;
    }

    private static double ScoreTitles(ScoringTitle left, ScoringTitle right)
    {
        if (string.Equals(left.Normalized, right.Normalized, StringComparison.Ordinal))
            return 1.0;

        var leftCore = left.Core;
        var rightCore = right.Core;
        if (string.Equals(leftCore, rightCore, StringComparison.Ordinal))
            return 0.97;

        // Very short titles are too ambiguous for fuzzy automatic matching.
        if (leftCore.Replace(" ", string.Empty, StringComparison.Ordinal).Length <= ShortTitleLength ||
            rightCore.Replace(" ", string.Empty, StringComparison.Ordinal).Length <= ShortTitleLength)
        {
            return 0;
        }

        var leftTokens = leftCore.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var rightTokens = rightCore.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var editSimilarity = CalculateEditSimilarity(leftCore, rightCore);
        var tokenSimilarity = CalculateTokenDiceCoefficient(leftTokens, rightTokens);
        var score = editSimilarity * 0.55 + tokenSimilarity * 0.45;
        var leftNumbers = GetNumericTokens(leftTokens);
        var rightNumbers = GetNumericTokens(rightTokens);

        if (Math.Min(leftTokens.Length, rightTokens.Length) >= 2 &&
            leftNumbers.Count > 0 &&
            leftNumbers.SetEquals(rightNumbers) &&
            IsTokenSubset(leftTokens, rightTokens))
        {
            // Covers numbered titles with subtitle differences such as
            // "The Witcher 3" and "The Witcher 3 Wild Hunt". An unrestricted
            // subset rule would incorrectly equate titles such as "Super Mario"
            // and "Super Mario Kart".
            score = Math.Max(score, 0.90);
        }

        if (!leftNumbers.SetEquals(rightNumbers))
        {
            // A differing sequel number is a strong signal that this is another game.
            score -= leftNumbers.Count > 0 && rightNumbers.Count > 0 ? 0.35 : 0.22;
        }

        return Math.Max(0, score);
    }

    private static string NormalizeTitle(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);

        foreach (var character in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category == UnicodeCategory.NonSpacingMark)
                continue;

            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
            else if (character == '&')
            {
                builder.Append(" and ");
            }
            else if (character is '\'' or '\u2019')
            {
                // Possessive apostrophes should not split a word: "Meier's" -> "meiers".
            }
            else
            {
                builder.Append(' ');
            }
        }

        var tokens = builder
            .ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(token => RomanNumerals.TryGetValue(token, out var number) ? number : token);

        return string.Join(' ', tokens);
    }

    private static ScoringTitle GetScoringTitle(string title, string? baseTitle)
    {
        var normalized = NormalizeTitle(title);
        // Technical filename tags can follow an edition label. Keep the existing scoring title when no label is found.
        var core = baseTitle != null && !string.Equals(baseTitle, title, StringComparison.Ordinal)
            ? NormalizeTitle(baseTitle)
            : normalized;
        var editions = Edition.None;
        bool stripped;
        do
        {
            stripped = false;
            foreach (var (suffix, edition) in EditionSuffixes)
            {
                if (core.Length <= suffix.Length || !core.EndsWith(suffix, StringComparison.Ordinal))
                    continue;

                core = core[..^suffix.Length];
                editions |= edition;
                stripped = true;
                break;
            }
        }
        while (stripped);

        return new ScoringTitle(normalized, editions == Edition.None ? normalized : core, editions);
    }

    private static bool IsTokenSubset(string[] left, string[] right)
    {
        var leftSet = new HashSet<string>(left, StringComparer.Ordinal);
        var rightSet = new HashSet<string>(right, StringComparer.Ordinal);
        return leftSet.IsSubsetOf(rightSet) || rightSet.IsSubsetOf(leftSet);
    }

    private static HashSet<string> GetNumericTokens(IEnumerable<string> tokens)
    {
        return tokens
            .Where(token => token.All(char.IsDigit))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static double CalculateTokenDiceCoefficient(string[] left, string[] right)
    {
        var leftSet = new HashSet<string>(left, StringComparer.Ordinal);
        var rightSet = new HashSet<string>(right, StringComparer.Ordinal);
        if (leftSet.Count == 0 || rightSet.Count == 0)
            return 0;

        var intersectionCount = leftSet.Count(rightSet.Contains);
        return 2d * intersectionCount / (leftSet.Count + rightSet.Count);
    }

    private static double CalculateEditSimilarity(string left, string right)
    {
        var distance = CalculateLevenshteinDistance(left, right);
        return 1d - (double)distance / Math.Max(left.Length, right.Length);
    }

    private static int CalculateLevenshteinDistance(string left, string right)
    {
        if (left.Length == 0) return right.Length;
        if (right.Length == 0) return left.Length;

        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var column = 0; column <= right.Length; column++)
            previous[column] = column;

        for (var row = 1; row <= left.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= right.Length; column++)
            {
                var substitutionCost = left[row - 1] == right[column - 1] ? 0 : 1;
                current[column] = Math.Min(
                    Math.Min(current[column - 1] + 1, previous[column] + 1),
                    previous[column - 1] + substitutionCost);
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }

    private static bool PlatformsMatch(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;

        var leftNames = NormalizePlatformNames(left);
        if (leftNames.Count == 0)
            return false;

        return NormalizePlatformNames(right).Any(leftNames.Contains);
    }

    private static HashSet<string> NormalizePlatformNames(string value)
    {
        return value
            .Split(PlatformSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizePlatformName)
            .Where(name => name.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string NormalizePlatformName(string value)
    {
        var normalized = NormalizeTitle(value);
        if (PlatformAliases.TryGetValue(normalized, out var alias))
            return alias;

        var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length > 1 && PlatformVendorPrefixes.Contains(tokens[0]))
        {
            var withoutVendor = string.Join(' ', tokens.Skip(1));
            // Keep numeric-only platform names qualified (for example Atari
            // 2600), since a bare number is not a reliable platform identity.
            if (withoutVendor.Any(char.IsLetter))
                normalized = withoutVendor;
        }

        return PlatformAliases.TryGetValue(normalized, out alias)
            ? alias
            : normalized;
    }

    [Flags]
    private enum Edition
    {
        None = 0,
        GameOfTheYear = 1 << 0,
        Collectors = 1 << 1,
        Definitive = 1 << 2,
        Complete = 1 << 3,
        Enhanced = 1 << 4,
        Special = 1 << 5,
        Deluxe = 1 << 6,
        Gold = 1 << 7,
        DirectorsCut = 1 << 8,
        Remastered = 1 << 9
    }

    private readonly record struct ScoringTitle(string Normalized, string Core, Edition Editions);
    private sealed record ScoredResult(ScraperSearchResult Result, double Score, int ProviderOrder);
}
