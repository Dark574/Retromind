using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Helpers;
using Retromind.Resources;

namespace Retromind.Services.Scrapers;

/// <summary>
/// IGDB metadata provider implementing IMetadataProvider.
/// Handles authentication and search for game metadata.
/// </summary>
public class IgdbProvider : IMetadataProvider, IGameSystemMetadataProvider, IGameSystemPlatformMatcher, IMetadataResultEnricher
{
    private readonly ScraperConfig _config;
    // Use a shared static HttpClient to prevent socket exhaustion
    private readonly HttpClient _httpClient;
    private string? _accessToken;
    private DateTime _tokenExpiry;

    // Serialize token acquisition to avoid concurrent login races.
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly MetadataRequestRateGate _requestRateGate =
        new(TimeSpan.FromMilliseconds(275));

    private const string TwitchTokenUrl = "https://id.twitch.tv/oauth2/token";
    private const string IgdbApiUrl = "https://api.igdb.com/v4/";
    private const int TokenExpiryBufferSeconds = 60; // Buffer to avoid edge-case expirations
    private const int MaxRetries = 3;
    private const int MaxSearchResults = 40;

    private static readonly string[] IgdbExtendedFields =
    {
        "name",
        "slug",
        "category",
        "summary",
        "first_release_date",
        "total_rating",
        "cover.url",
        "artworks.url",
        "screenshots.url",
        "genres.name",
        "collection.name",
        "franchises.name",
        "game_modes.name",
        "involved_companies.developer",
        "involved_companies.publisher",
        "involved_companies.company.name",
        "platforms.id",
        "platforms.name"
    };

    public IgdbProvider(ScraperConfig config, HttpClient httpClient)
    {
        _config = config;
        _httpClient = httpClient;
    }

    /// <summary>
    /// Retrieves effective credentials from the scraper configuration only.
    /// Throws if credentials are invalid or missing.
    /// </summary>
    private (string ClientId, string ClientSecret) GetCredentials()
    {
        var clientId = _config.ClientId;
        var clientSecret = _config.ClientSecret;

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            throw new Exception("IGDB requires Client ID and Client Secret. Please enter them in the scraper settings.");

        return (clientId, clientSecret);
    }

    /// <summary>
    /// Authenticates with IGDB via Twitch API if not already connected.
    /// Returns true if connected successfully.
    /// </summary>
    public async Task<bool> ConnectAsync(CancellationToken cancellationToken = default)
    {
        // Fast path: token still valid.
        if (!string.IsNullOrEmpty(_accessToken) && DateTime.Now < _tokenExpiry)
            return true;

        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Re-check after acquiring the gate (another caller may have refreshed already).
            if (!string.IsNullOrEmpty(_accessToken) && DateTime.Now < _tokenExpiry)
                return true;

            var creds = GetCredentials();

            using var tokenRequestContent = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("client_id", creds.ClientId),
                new KeyValuePair<string, string>("client_secret", creds.ClientSecret),
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });
            using var response = await _httpClient.PostAsync(TwitchTokenUrl, tokenRequestContent, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var doc = JsonNode.Parse(json);

            _accessToken = doc?["access_token"]?.ToString() ?? "";
            var seconds = doc?["expires_in"]?.GetValue<int>() ?? 3600;
            _tokenExpiry = DateTime.Now.AddSeconds(seconds - TokenExpiryBufferSeconds);

            return !string.IsNullOrEmpty(_accessToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Preserve the original exception as InnerException for easier debugging.
            throw new Exception($"IGDB login failed: {ex.Message}", ex);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    IReadOnlyList<int> IGameSystemPlatformMatcher.GetBulkPlatformIds(string gameSystemId) =>
        gameSystemId is not ("commodore.64" or "commodore.128" or "texas-instruments.ti-99-4a") &&
        IgdbSystemCatalog.TryGetPlatformIds(gameSystemId, out var ids) ? ids : Array.Empty<int>();

    public bool SupportsGameSystem(string? gameSystemId) =>
        IgdbSystemCatalog.TryGetPlatformIds(gameSystemId, out _);

    public Task<List<ScraperSearchResult>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default) =>
        SearchCoreAsync(
            query,
            platformIds: null,
            cancellationToken: cancellationToken);

    public Task<List<ScraperSearchResult>> SearchByGameSystemAsync(
        string query,
        string gameSystemId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameSystemId);

        if (!IgdbSystemCatalog.TryGetPlatformIds(gameSystemId, out var platformIds))
        {
            throw new NotSupportedException(
                $"IGDB does not support the game system '{gameSystemId}'.");
        }

        return SearchCoreAsync(query, platformIds, cancellationToken);
    }

    /// <summary>
    /// Searches IGDB for games matching the query.
    /// Returns up to <see cref="MaxSearchResults"/> results with metadata.
    /// </summary>
    private async Task<List<ScraperSearchResult>> SearchCoreAsync(string query, IReadOnlyList<int>? platformIds, CancellationToken cancellationToken)
    {
        // Ensure we are logged in
        var connected = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        if (!connected)
            throw new Exception("IGDB login failed.");

        var creds = GetCredentials();

        try
        {
            var escapedQuery = EscapeIgdbSearchQuery(query);
            var igdbQuery = BuildIgdbQuery(escapedQuery, IgdbExtendedFields, platformIds);
            using var response = await SendIgdbQueryAsync("games", igdbQuery, creds.ClientId, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new MetadataQuotaExceededException(ShelfStrings.Text("IgdbRequestLimit"));
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var items = JsonNode.Parse(json)?.AsArray();

            var results = new List<ScraperSearchResult>();

            if (items == null) return results;

            foreach (var node in items)
            {
                if (node == null) continue;

                var platforms = node["platforms"] as JsonArray;
                var res = new ScraperSearchResult
                {
                    ProviderPlatformIds = platforms?.Select(platform =>
                            int.TryParse(((platform as JsonObject)?["id"] ?? platform)?.ToString(),
                                NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
                        .Where(id => id > 0).Distinct().ToArray() ?? Array.Empty<int>(),
                    Source = "IGDB",
                    Id = node["id"]?.ToString() ?? "",
                    Title = ScraperText.Decode(node["name"]?.ToString()) ?? "Unknown",
                    Description = ScraperText.Decode(node["summary"]?.ToString()) ?? "",
                    Rating = (double?)node["total_rating"],
                    SortTitle = ScraperText.Decode(node["name"]?.ToString()),
                    ReleaseType = MapIgdbCategory(node["category"]),
                    Series = ScraperText.Decode(FirstNonEmpty(
                        node["collection"]?["name"]?.ToString(),
                        node["franchise"]?["name"]?.ToString(),
                        node["franchises"]?[0]?["name"]?.ToString()))
                };

                // Parse release date
                if (node["first_release_date"] is JsonNode dateNode && dateNode.GetValue<long>() is long unixTime)
                {
                    res.ReleaseDate = DateTimeOffset.FromUnixTimeSeconds(unixTime).DateTime;
                }

                // Flatten genres
                if (node["genres"] is JsonArray genresArr)
                {
                    res.Genre = ScraperText.Decode(string.Join(", ", genresArr.Select(n => n?["name"]?.ToString()).Where(s => !string.IsNullOrEmpty(s))));
                }

                if (node["involved_companies"] is JsonArray companiesArr && companiesArr.Count > 0)
                {
                    var developers = new List<string>();
                    var publishers = new List<string>();

                    foreach (var companyNode in companiesArr)
                    {
                        if (companyNode == null) continue;

                        var companyName = companyNode["company"]?["name"]?.ToString();
                        if (string.IsNullOrWhiteSpace(companyName))
                            continue;

                        if (IsTruthy(companyNode["developer"]))
                            developers.Add(companyName);

                        if (IsTruthy(companyNode["publisher"]))
                            publishers.Add(companyName);
                    }

                    if (developers.Count > 0)
                        res.Developer = ScraperText.Decode(string.Join(", ", developers.Distinct(StringComparer.OrdinalIgnoreCase)));
                    else
                        res.Developer = ScraperText.Decode(companiesArr[0]?["company"]?["name"]?.ToString());

                    if (publishers.Count > 0)
                        res.Publisher = ScraperText.Decode(string.Join(", ", publishers.Distinct(StringComparer.OrdinalIgnoreCase)));
                }

                // Platforms (comma-separated)
                if (platforms is { Count: > 0 })
                {
                    res.Platform = ScraperText.Decode(string.Join(", ",
                        platforms.OfType<JsonObject>()
                            .Select(p => p["name"]?.ToString())
                            .Where(n => !string.IsNullOrWhiteSpace(n))));
                }

                if (node["game_modes"] is JsonArray modesArr && modesArr.Count > 0)
                {
                    var modes = modesArr
                        .Select(m => m?["name"]?.ToString())
                        .Where(m => !string.IsNullOrWhiteSpace(m))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (modes.Count > 0)
                        res.PlayMode = ScraperText.Decode(string.Join(", ", modes!));
                }

                var slug = node["slug"]?.ToString();
                if (!string.IsNullOrWhiteSpace(slug))
                    res.CustomFields["IGDB.Slug"] = slug;
                
                // Cover image
                if (node["cover"]?["url"]?.ToString() is string coverUrl && !string.IsNullOrEmpty(coverUrl))
                {
                    res.CoverUrl = FixIgdbImageUrl(coverUrl, "t_cover_big");
                }

                // Wallpaper (prefer artwork, fallback to screenshot)
                string? wallpaperRaw = null;
                if (node["artworks"] is JsonArray artworkArr && artworkArr.Count > 0)
                {
                    wallpaperRaw = artworkArr[0]?["url"]?.ToString();
                }
                else if (node["screenshots"] is JsonArray screenshotArr && screenshotArr.Count > 0)
                {
                    wallpaperRaw = screenshotArr[0]?["url"]?.ToString();
                }

                if (node["screenshots"] is JsonArray screenshotAssets && screenshotAssets.Count > 0)
                {
                    var screenshotRaw = screenshotAssets[0]?["url"]?.ToString();
                    if (!string.IsNullOrEmpty(screenshotRaw))
                        res.ScreenshotUrl = FixIgdbImageUrl(screenshotRaw, "t_1080p");
                }

                if (!string.IsNullOrEmpty(wallpaperRaw))
                {
                    res.WallpaperUrl = FixIgdbImageUrl(wallpaperRaw, "t_1080p");
                }

                results.Add(res);
            }

            return results;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MetadataQuotaExceededException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new Exception($"IGDB search error: {ex.Message}", ex);
        }
    }

    public Task EnrichAsync(ScraperSearchResult result, CancellationToken cancellationToken = default) =>
        EnrichAsync(result, MetadataEnrichmentRequest.All, cancellationToken);

    public async Task EnrichAsync(ScraperSearchResult result, MetadataEnrichmentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!request.Logo || !string.IsNullOrWhiteSpace(result.LogoUrl) ||
            !long.TryParse(result.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var gameId) || gameId <= 0)
            return;

        try
        {
            if (!await ConnectAsync(cancellationToken).ConfigureAwait(false))
                throw new HttpRequestException();
            var body = FormattableString.Invariant(
                $"fields game,alpha_channel,animated,image_id,image_type.name,url,width,height; where game = {gameId}; limit 100;");
            using var response = await SendIgdbQueryAsync("logos", body, GetCredentials().ClientId, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new MetadataQuotaExceededException(ShelfStrings.Text("IgdbLogoRateLimit"));
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (JsonNode.Parse(json) is not JsonArray logos)
                throw new System.Text.Json.JsonException();
            result.LogoUrl = logos.OfType<JsonObject>()
                .Where(logo => long.TryParse(logo["game"]?.ToString(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var associatedGame) && associatedGame == gameId)
                .Select(logo => (Logo: logo, Url: GetLogoUrl(logo)))
                .Where(entry => entry.Url != null)
                .OrderBy(entry => IsTruthy(entry.Logo["animated"]))
                .ThenByDescending(entry => IsTruthy(entry.Logo["alpha_channel"]))
                .ThenByDescending(entry => IsColorLogo(entry.Logo["image_type"]))
                .ThenByDescending(entry => LogoResolution(entry.Logo))
                .Select(entry => entry.Url)
                .FirstOrDefault();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (MetadataQuotaExceededException) { throw; }
        catch (Exception ex)
        {
            if (ex is HttpRequestException { StatusCode: { } status })
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                    ShelfStrings.Text("IgdbLogoHttpError"), (int)status));
            throw new InvalidOperationException(ShelfStrings.Text("IgdbLogoError"));
        }
    }

    private static bool IsColorLogo(JsonNode? imageType)
    {
        var type = (imageType as JsonObject)?["name"]?.ToString() ?? imageType?.ToString() ?? "";
        return type.Contains("color", StringComparison.OrdinalIgnoreCase) ||
               type.Contains("colour", StringComparison.OrdinalIgnoreCase);
    }

    private static long LogoResolution(JsonObject logo) =>
        Dimension(logo["width"], 1920) * Dimension(logo["height"], 1080);

    private static long Dimension(JsonNode? value, int maximum) =>
        int.TryParse(value?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            ? Math.Min(size, maximum) : 0;

    private static string? GetLogoUrl(JsonObject logo)
    {
        var imageId = logo["image_id"]?.ToString();
        if (imageId is not { Length: > 0 })
        {
            var url = logo["url"]?.ToString();
            if (url?.StartsWith("//", StringComparison.Ordinal) == true)
                url = "https:" + url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                !uri.Host.Equals("images.igdb.com", StringComparison.OrdinalIgnoreCase))
                return null;
            imageId = System.IO.Path.GetFileNameWithoutExtension(uri.AbsolutePath);
        }

        // Request PNG explicitly so an alpha channel is never flattened by a JPG URL.
        return imageId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') && imageId.Length != 0
            ? $"https://images.igdb.com/igdb/image/upload/t_1080p/{imageId}.png" : null;
    }

    private string FixIgdbImageUrl(string url, string size)
    {
        if (url.StartsWith("//")) url = "https:" + url;
        return url.Replace("t_thumb", size);
    }

    /// <summary>
    /// Sends an HTTP request with retry logic for rate limits.
    /// </summary>
    private async Task<HttpResponseMessage?> SendWithRetryAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> sendAction,
        CancellationToken cancellationToken)
    {
        for (int retry = 0; retry <= MaxRetries; retry++)
        {
            await _requestRateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            var response = await sendAction(cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.TooManyRequests &&
                retry < MaxRetries)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta ??
                    response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;
                var delay = TimeSpan.FromSeconds(Math.Pow(2, retry));
                if (retryAfter is { } wait && wait > delay)
                    delay = wait;
                if (delay > TimeSpan.FromSeconds(30))
                    return response;
                response.Dispose();
                await Task.Delay(delay, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            return response;
        }

        return null;
    }

    private async Task<HttpResponseMessage> SendIgdbQueryAsync(string endpoint, string body, string clientId, CancellationToken cancellationToken)
    {
        var response = await SendWithRetryAsync(async token =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, IgdbApiUrl + endpoint);
            request.Headers.Add("Client-ID", clientId);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            request.Content = new StringContent(body, Encoding.UTF8, "text/plain");
            return await _httpClient.SendAsync(request, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        return response ?? throw new Exception("No response from IGDB.");
    }

    private static string BuildIgdbQuery(string escapedQuery, IEnumerable<string> fields, IReadOnlyList<int>? platformIds)
    {
        var fieldList = string.Join(", ", fields);
        // IGDB interprets the values ​​in parentheses as OR, the game must have been released for at least one of the relevant platforms.
        var platformFilter = platformIds is { Count: > 0 }
            ? $" where platforms = ({string.Join(",", platformIds)});"
            : string.Empty;
        return
            $"search \"{escapedQuery}\"; fields {fieldList};" +
            $"{platformFilter} limit {MaxSearchResults};";
    }

    private static string EscapeIgdbSearchQuery(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    private static bool IsTruthy(JsonNode? node)
    {
        if (node == null) return false;

        if (node is JsonValue value)
        {
            try
            {
                if (value.TryGetValue<bool>(out var boolValue))
                    return boolValue;
            }
            catch
            {
                // ignored
            }

            try
            {
                if (value.TryGetValue<int>(out var intValue))
                    return intValue != 0;
            }
            catch
            {
                // ignored
            }
        }

        return string.Equals(node.ToString(), "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(node.ToString(), "1", StringComparison.OrdinalIgnoreCase);
    }

    private static string? MapIgdbCategory(JsonNode? categoryNode)
    {
        if (categoryNode == null || !int.TryParse(categoryNode.ToString(), out var category))
            return null;

        return category switch
        {
            0 => "Main Game",
            1 => "DLC / Addon",
            2 => "Expansion",
            3 => "Bundle",
            4 => "Standalone Expansion",
            5 => "Mod",
            6 => "Episode",
            7 => "Season",
            8 => "Remake",
            9 => "Remaster",
            10 => "Expanded Game",
            11 => "Port",
            12 => "Fork",
            13 => "Pack",
            14 => "Update",
            _ => null
        };
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }
}
