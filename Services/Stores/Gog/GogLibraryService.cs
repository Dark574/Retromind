using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models.Stores;
using Retromind.Services.Stores.Gog.Auth;

namespace Retromind.Services.Stores.Gog;

public sealed class GogLibraryService
{
    private static readonly Uri FilteredProductsEndpoint = new("https://embed.gog.com/account/getFilteredProducts");
    private static readonly TimeSpan OwnedGamesCacheTtl = TimeSpan.FromMinutes(3);
    private readonly GogAuthService _authService;
    private readonly HttpClient _httpClient;
    private sealed class CatalogCache
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal volatile CatalogSnapshot? Snapshot;
    }

    private sealed record CatalogSnapshot(IReadOnlyList<StoreGameRecord> Games, DateTimeOffset ExpiresAt);
    private readonly ConditionalWeakTable<object, CatalogCache> _catalogs = new();

    public GogLibraryService(GogAuthService authService, HttpClient httpClient)
    {
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public async Task<IReadOnlyList<StoreGameRecord>> GetOwnedGamesAsync(CancellationToken ct = default)
    {
        var session = await _authService.GetCatalogSessionAsync(ct).ConfigureAwait(false);
        if (session == null)
            return [];
        return await GetOwnedGamesAsync(session, ct).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<StoreGameRecord>> GetOwnedGamesAsync(
        GogAuthService.CatalogSession session, CancellationToken ct, Action? requestStarted = null, bool refresh = false,
        GogArchiveResponseObserver? observeResponse = null)
    {
        var cache = _catalogs.GetValue(session.Generation, static _ => new CatalogCache());
        if (!refresh && cache.Snapshot is { } snapshot && snapshot.ExpiresAt > DateTimeOffset.UtcNow)
            return _authService.IsCurrentCatalogSession(session) ? snapshot.Games : [];

        await cache.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_authService.IsCurrentCatalogSession(session))
                return [];
            if (!refresh && cache.Snapshot is { } cached && cached.ExpiresAt > DateTimeOffset.UtcNow)
                return cached.Games;

            var records = new List<StoreGameRecord>();
            var seenGameIds = new HashSet<string>(StringComparer.Ordinal);

            var page = 1;
            var totalPages = 1;
            const int maxPages = 200;

            while (page <= totalPages && page <= maxPages)
            {
                requestStarted?.Invoke();
                var pageRoot = await GetFilteredProductsPageAsync(session.AccessToken, page, refresh, ct, observeResponse)
                    .ConfigureAwait(false);
                if (!_authService.IsCurrentCatalogSession(session))
                    return [];

                var parsedTotalPages = GogJsonValueReader.ReadInt32(pageRoot, "totalPages");
                if (refresh && (parsedTotalPages is not (> 0 and <= maxPages)))
                    throw new InvalidOperationException("GOG library pagination is incomplete.");
                if (parsedTotalPages.HasValue && parsedTotalPages.Value > 0)
                    totalPages = parsedTotalPages.Value;

                if (!pageRoot.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array)
                {
                    if (refresh)
                        throw new InvalidOperationException("GOG library products are incomplete.");
                    break;
                }

                foreach (var product in products.EnumerateArray())
                {
                    var storeGameId = GogJsonValueReader.ReadString(product, "id");
                    if (string.IsNullOrWhiteSpace(storeGameId))
                    {
                        if (refresh)
                            throw new InvalidOperationException("GOG library contains an unidentified product.");
                        continue;
                    }

                    if (!seenGameIds.Add(storeGameId))
                        continue;

                    var title = GogJsonValueReader.ReadString(product, "title");
                    if (string.IsNullOrWhiteSpace(title))
                        title = $"GOG {storeGameId}";

                    var platform = InferPlatform(product);
                    records.Add(new StoreGameRecord(StoreProviderIds.Gog, storeGameId, title, platform, null));
                }

                page++;
            }

            ct.ThrowIfCancellationRequested();
            if (!_authService.IsCurrentCatalogSession(session))
                return [];
            var result = records.AsReadOnly();
            cache.Snapshot = new(result, DateTimeOffset.UtcNow.Add(OwnedGamesCacheTtl));
            return _authService.IsCurrentCatalogSession(session) ? result : [];
        }
        catch (Exception ex) when ((ex is HttpRequestException or JsonException or InvalidOperationException) &&
                                   !_authService.IsCurrentCatalogSession(session))
        {
            return [];
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    private async Task<JsonElement> GetFilteredProductsPageAsync(string accessToken, int page, bool strict, CancellationToken ct,
        GogArchiveResponseObserver? observeResponse)
    {
        var requestUri = new Uri($"{FilteredProductsEndpoint}?mediaType=1&page={page}");

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        observeResponse?.Invoke(GogArchiveApiEndpoint.Library, request, response);
        if (strict)
        {
            GogArchiveRateLimit.ThrowIfLimited(response);
            response.EnsureSuccessStatusCode();
        }
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"GOG library request failed (HTTP {(int)response.StatusCode}).");

        var responseBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var json = JsonDocument.Parse(responseBody);
        return json.RootElement.Clone();
    }

    private static string? InferPlatform(JsonElement product)
    {
        if (!product.TryGetProperty("worksOn", out var worksOn) || worksOn.ValueKind != JsonValueKind.Object)
            return null;

        var supportsLinux = ReadBool(worksOn, "Linux");
        var supportsWindows = ReadBool(worksOn, "Windows");
        var supportsMac = ReadBool(worksOn, "Mac");

        if (supportsLinux)
            return "Linux";
        if (supportsWindows)
            return "Windows";
        if (supportsMac)
            return "Mac";

        return null;
    }

    private static bool ReadBool(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
            return false;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.TryGetInt32(out var numberValue) && numberValue != 0,
            JsonValueKind.String => bool.TryParse(value.GetString(), out var boolValue) && boolValue,
            _ => false
        };
    }

}
