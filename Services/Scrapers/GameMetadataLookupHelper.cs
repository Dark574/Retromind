using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.GameSystems;

namespace Retromind.Services.Scrapers;

/// <summary>
/// Applies exact-file-first lookup and the provider's game-system constraints.
/// </summary>
internal static class GameMetadataLookupHelper
{
    public static async Task<GameMetadataLookupResult> SearchAsync(
        IMetadataProvider provider,
        string query,
        string? gameSystemId,
        string? gameFilePath,
        CancellationToken cancellationToken = default,
        bool useBulkSearch = false,
        bool allowTitleAlternatives = false)
    {
        gameSystemId = GameSystemCatalog.NormalizeId(gameSystemId);
        var systemProvider = provider as IGameSystemMetadataProvider;
        var filter = systemProvider?.SupportsGameSystem(gameSystemId) == true ? gameSystemId : null;
        IReadOnlyList<int>? expectedPlatforms = null;

        if (useBulkSearch && gameSystemId != null && systemProvider != null)
        {
            if (filter == null)
                return new([], false, query, GameMetadataLookupStatus.UnsupportedSystem);

            if (provider is IGameSystemPlatformMatcher matcher)
            {
                expectedPlatforms = matcher.GetBulkPlatformIds(gameSystemId);
                if (expectedPlatforms.Count == 0)
                    return new([], false, query, GameMetadataLookupStatus.AmbiguousSystem);
            }
        }

        if (provider is IGameFileMetadataProvider fileProvider && filter != null &&
            !string.IsNullOrWhiteSpace(gameFilePath) && File.Exists(gameFilePath))
        {
            var identified = await fileProvider.IdentifyGameFileAsync(filter, gameFilePath, cancellationToken)
                .ConfigureAwait(false);
            if (identified != null)
            {
                if (useBulkSearch)
                    return MatchesPlatform(identified, expectedPlatforms)
                        ? new([identified], true, query)
                        : new([], false, query, GameMetadataLookupStatus.NoCompatiblePlatform);

                var manualPlatforms = (provider as IGameSystemPlatformMatcher)?.GetFileLookupPlatformIds(filter);
                if (identified.ProviderPlatformIds.Count == 0 || manualPlatforms is not { Count: > 0 } ||
                    MatchesPlatform(identified, manualPlatforms))
                    return new([identified], true, query);

                // A contradictory response is not proof of a file match. Continue with the
                // ordinary system-filtered title search so the user can still select a result.
            }
        }

        var matchTitle = systemProvider != null ? GameSearchTitle.Clean(query) : query;
        var (searchTitle, fallbackTitle) = provider is ScreenScraperProvider
            ? GameSearchTitle.ScreenScraperQueries(matchTitle)
            : (matchTitle, null);
        var results = await SearchTitleAsync(searchTitle).ConfigureAwait(false);
        if (results.Count == 0 && fallbackTitle != null)
        {
            searchTitle = fallbackTitle;
            results = await SearchTitleAsync(searchTitle).ConfigureAwait(false);
        }

        if (results.Count == 0 && !useBulkSearch && allowTitleAlternatives && systemProvider != null)
        {
            foreach (var alternative in GameSearchTitle.Alternatives(matchTitle))
            {
                results = await SearchTitleAsync(alternative).ConfigureAwait(false);
                if (results.Count > 0)
                {
                    searchTitle = alternative;
                    break;
                }
            }
        }

        if (expectedPlatforms != null && results.Count > 0)
        {
            results = results.Where(candidate => MatchesPlatform(candidate, expectedPlatforms)).ToList();
            if (results.Count == 0)
                return new(results, false, searchTitle, GameMetadataLookupStatus.NoCompatiblePlatform)
                    { MatchTitle = matchTitle };
        }

        return new(results, false, searchTitle) { MatchTitle = matchTitle };

        Task<List<ScraperSearchResult>> SearchTitleAsync(string title)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (useBulkSearch && filter != null && provider is IBulkGameSystemMetadataProvider bulkSystemProvider)
                return bulkSystemProvider.SearchForBulkByGameSystemAsync(title, filter, cancellationToken);
            if (filter != null)
                return systemProvider!.SearchByGameSystemAsync(title, filter, cancellationToken);
            return useBulkSearch && provider is IBulkMetadataProvider bulkProvider
                ? bulkProvider.SearchForBulkAsync(title, cancellationToken)
                : provider.SearchAsync(title, cancellationToken);
        }
    }

    private static bool MatchesPlatform(ScraperSearchResult result, IReadOnlyList<int>? expectedPlatforms) =>
        expectedPlatforms == null || result.ProviderPlatformIds.Any(expectedPlatforms.Contains);
}

internal enum GameMetadataLookupStatus
{
    Completed,
    UnsupportedSystem,
    AmbiguousSystem,
    NoCompatiblePlatform
}

internal readonly record struct GameMetadataLookupResult(
    List<ScraperSearchResult> Results,
    bool IsExactMatch,
    string SearchTitle,
    GameMetadataLookupStatus Status = GameMetadataLookupStatus.Completed)
{
    public string MatchTitle { get; init; } = SearchTitle;
}
