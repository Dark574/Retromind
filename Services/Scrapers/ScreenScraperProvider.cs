using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.GameIdentification;

namespace Retromind.Services.Scrapers;

/// <summary>
/// Metadata provider for the ScreenScraper Web API v2.
/// Supports regular title search and explicit ROM identification through
/// provider-neutral game-system assignments and raw file fingerprints.
/// </summary>
public sealed class ScreenScraperProvider : IMetadataProvider, IGameFileMetadataProvider, IGameSystemPlatformMatcher
{
    private const string BaseUrl = "https://api.screenscraper.fr/api2";
    private const string SoftwareName = "Retromind";
    private const int MaxSearchResults = 30;

    private readonly ScraperConfig _config;
    private readonly HttpClient _httpClient;
    private readonly ScreenScraperApplicationCredentials? _applicationCredentials;
    private readonly IGameFileFingerprintService _fingerprintService;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private int _isConnected;

    public ScreenScraperProvider(ScraperConfig config, HttpClient httpClient)
        : this(
            config,
            httpClient,
            ScreenScraperApplicationCredentials.Resolve(),
            new GameFileFingerprintService())
    {
    }

    internal ScreenScraperProvider(
        ScraperConfig config,
        HttpClient httpClient,
        ScreenScraperApplicationCredentials? applicationCredentials)
        : this(config, httpClient, applicationCredentials, new GameFileFingerprintService())
    {
    }

    internal ScreenScraperProvider(
        ScraperConfig config,
        HttpClient httpClient,
        ScreenScraperApplicationCredentials? applicationCredentials,
        IGameFileFingerprintService fingerprintService)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _applicationCredentials = applicationCredentials;
        _fingerprintService = fingerprintService ?? throw new ArgumentNullException(nameof(fingerprintService));
    }

    public async Task<bool> ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _isConnected) != 0)
            return true;

        EnsureCredentials();
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _isConnected) != 0)
                return true;

            var hasMember = !string.IsNullOrWhiteSpace(_config.Username);
            var endpoint = hasMember ? "ssuserInfos.php" : "ssinfraInfos.php";
            var response = await GetJsonAsync(
                    endpoint, Array.Empty<KeyValuePair<string, string>>(), cancellationToken)
                .ConfigureAwait(false) ?? throw InvalidResponse();
            if (hasMember)
                ValidateMemberConnection(response);
            else if (FindNode(response, "serveurs") is not JsonObject)
                throw InvalidResponse();

            Volatile.Write(ref _isConnected, 1);
            return true;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    public async Task<List<ScraperSearchResult>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        return await SearchCoreAsync(query, systemId: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<ScraperSearchResult>> SearchByGameSystemAsync(
        string query,
        string gameSystemId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameSystemId);
        if (!ScreenScraperSystemCatalog.TryGetSystemIds(gameSystemId, out var systemIds))
            throw new NotSupportedException($"ScreenScraper does not support the game system '{gameSystemId}'.");

        if (systemIds.Count == 1)
        {
            return await SearchCoreAsync(
                    query,
                    systemIds[0],
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var resultSets = new List<List<ScraperSearchResult>>();

        foreach (var systemId in systemIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            resultSets.Add(
                await SearchCoreAsync(
                        query,
                        systemId,
                        cancellationToken)
                    .ConfigureAwait(false));
        }

        return MergeSystemSearchResults(resultSets);
    }

    private async Task<List<ScraperSearchResult>> SearchCoreAsync(
        string query,
        int? systemId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<ScraperSearchResult>();

        EnsureCredentials();

        var parameters = new List<KeyValuePair<string, string>>
        {
            new("recherche", query.Trim())
        };
        if (systemId.HasValue)
        {
            parameters.Add(new KeyValuePair<string, string>(
                "systemeid",
                systemId.Value.ToString(CultureInfo.InvariantCulture)));
        }

        var root = await GetJsonAsync(
                "jeuRecherche.php",
                parameters,
                cancellationToken)
            .ConfigureAwait(false);

        if (root == null || FindNode(root, "jeux") is not JsonArray games)
            throw InvalidResponse();

        // ScreenScraper sends an empty object as the sole entry for some no-match searches.
        if (games.Count == 0 || games.Count == 1 && games[0] is JsonObject { Count: 0 })
            return new List<ScraperSearchResult>();

        var results = new List<ScraperSearchResult>(Math.Min(games.Count, MaxSearchResults));
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var language = LanguageCodeHelper.NormalizePrimaryCode(_config.Language);

        foreach (var game in games)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (game is not JsonObject gameObject)
                continue;

            var result = ParseGame(gameObject, language);
            if (result == null || !seenIds.Add(result.Id))
                continue;

            results.Add(result);
            if (results.Count >= MaxSearchResults)
                break;
        }

        return results.Count > 0 ? results : throw InvalidResponse();
    }

    private static List<ScraperSearchResult> MergeSystemSearchResults(
        IReadOnlyList<List<ScraperSearchResult>> resultSets)
    {
        var merged = new List<ScraperSearchResult>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var largestResultSet = resultSets.Count == 0
            ? 0
            : resultSets.Max(results => results.Count);

        // Mix the result sets so that 30 DOS matches cannot displace every Windows match.
        for (var index = 0;
            index < largestResultSet && merged.Count < MaxSearchResults;
            index++)
        {
            foreach (var resultSet in resultSets)
            {
                if (index >= resultSet.Count)
                    continue;

                var result = resultSet[index];
                if (seenIds.Add(result.Id))
                    merged.Add(result);

                if (merged.Count >= MaxSearchResults)
                    break;
            }
        }

        return merged;
    }

    public bool SupportsGameSystem(string? gameSystemId) =>
        ScreenScraperSystemCatalog.TryGetSystemIds(gameSystemId, out _);

    IReadOnlyList<int> IGameSystemPlatformMatcher.GetBulkPlatformIds(string gameSystemId) =>
        gameSystemId is not ("apple.ii" or "commodore.16" or "commodore.plus-4") &&
        ScreenScraperSystemCatalog.TryGetSystemIds(gameSystemId, out var ids) ? ids : Array.Empty<int>();

    IReadOnlyList<int> IGameSystemPlatformMatcher.GetFileLookupPlatformIds(string gameSystemId) =>
        ScreenScraperSystemCatalog.TryGetSystemIds(gameSystemId, out var ids) ? ids : Array.Empty<int>();

    public async Task<ScraperSearchResult?> IdentifyGameFileAsync(
        string gameSystemId,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameSystemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        EnsureCredentials();

        if (!ScreenScraperSystemCatalog.TryGetSystemIds(gameSystemId, out var systemIds))
        {
            throw new NotSupportedException(
                $"ScreenScraper does not support the game system '{gameSystemId}'.");
        }

        if (systemIds.Count != 1)
            return null;

        var systemId = systemIds[0];

        var fingerprint = await _fingerprintService
            .CalculateAsync(filePath, cancellationToken)
            .ConfigureAwait(false);
        var parameters = new[]
        {
            new KeyValuePair<string, string>("systemeid", systemId.ToString(CultureInfo.InvariantCulture)),
            new KeyValuePair<string, string>("romtype", "rom"),
            new KeyValuePair<string, string>("romnom", Path.GetFileName(filePath)),
            new KeyValuePair<string, string>("romtaille", fingerprint.FileSize.ToString(CultureInfo.InvariantCulture)),
            new KeyValuePair<string, string>("crc", fingerprint.Crc32.ToUpperInvariant()),
            new KeyValuePair<string, string>("md5", fingerprint.Md5.ToUpperInvariant()),
            new KeyValuePair<string, string>("sha1", fingerprint.Sha1.ToUpperInvariant())
        };

        var root = await GetJsonAsync(
                "jeuInfos.php",
                parameters,
                cancellationToken,
                allowNotFound: true)
            .ConfigureAwait(false);
        if (root == null)
            return null;
        if (FindNode(root, "jeu") is not JsonObject game)
            throw InvalidResponse();

        return ParseGame(game, LanguageCodeHelper.NormalizePrimaryCode(_config.Language)) ?? throw InvalidResponse();
    }

    private void EnsureCredentials()
    {
        if (_applicationCredentials == null ||
            string.IsNullOrWhiteSpace(_config.Username) != string.IsNullOrWhiteSpace(_config.Password))
        {
            throw Failure(ScreenScraperFailure.Configuration,
                "ScreenScraper application access is unavailable or the optional member credentials are incomplete.");
        }
    }

    private void ValidateMemberConnection(JsonNode root)
    {
        if (FindNode(root, "ssuser") is not JsonObject member)
            throw InvalidResponse();

        var confirmedUsername = ReadText(member["id"]);
        if (string.IsNullOrWhiteSpace(confirmedUsername) ||
            !string.Equals(confirmedUsername, _config.Username!.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw Failure(ScreenScraperFailure.Authentication, "ScreenScraper rejected the configured credentials.");
        }
    }

    private async Task<JsonNode?> GetJsonAsync(
        string endpoint,
        IEnumerable<KeyValuePair<string, string>> parameters,
        CancellationToken cancellationToken,
        bool allowNotFound = false)
    {
        var query = new List<KeyValuePair<string, string>>
        {
            new("devid", _applicationCredentials!.DeveloperId),
            new("devpassword", _applicationCredentials.DeveloperPassword),
            new("softname", SoftwareName),
            new("output", "json")
        };

        if (!string.IsNullOrWhiteSpace(_config.Username))
        {
            query.Add(new KeyValuePair<string, string>("ssid", _config.Username.Trim()));
            query.Add(new KeyValuePair<string, string>("sspassword", _config.Password!));
        }

        query.AddRange(parameters);
        var queryString = string.Join("&", query.Select(pair =>
            $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                using var response = await _httpClient
                    .GetAsync($"{BaseUrl}/{endpoint}?{queryString}", cancellationToken)
                    .ConfigureAwait(false);

                if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)
                    return null;

                if (!response.IsSuccessStatusCode)
                    throw ErrorForStatus((int)response.StatusCode);

                var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                JsonNode? root;
                try
                {
                    root = JsonNode.Parse(payload);
                }
                catch (JsonException)
                {
                    throw InvalidResponse();
                }

                if (root is not JsonObject || HasApiError(FindNode(root, "erreur")) ||
                    HasApiError(FindNode(root, "error")))
                {
                    throw InvalidResponse();
                }

                return root;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw Failure(ScreenScraperFailure.Timeout, "The ScreenScraper request timed out.");
            }
            catch (HttpRequestException)
            {
                // Transport errors and provider error bodies can contain authenticated URLs.
                throw Failure(ScreenScraperFailure.Network, "The ScreenScraper service could not be reached.");
            }
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private static Exception ErrorForStatus(int statusCode) => statusCode switch
    {
        401 => Failure(ScreenScraperFailure.Restricted,
            "ScreenScraper is temporarily restricting access to the API for this account."),
        403 => Failure(ScreenScraperFailure.Authentication, "ScreenScraper rejected the configured credentials."),
        408 or 504 => Failure(ScreenScraperFailure.Timeout, "The ScreenScraper request timed out."),
        423 or 502 or 503 => Failure(ScreenScraperFailure.Unavailable, "The ScreenScraper API is temporarily unavailable."),
        426 => Failure(ScreenScraperFailure.ClientBlocked, "ScreenScraper has blocked this version of Retromind."),
        429 => new MetadataQuotaExceededException(ScreenScraperException.MessageFor(
            "RateLimit", "The ScreenScraper request limit for concurrent or recent requests has been reached. Try again later.")),
        430 => new MetadataQuotaExceededException(ScreenScraperException.MessageFor(
            "DailyLimit", "The ScreenScraper daily request limit has been reached.")),
        431 => new MetadataQuotaExceededException(ScreenScraperException.MessageFor(
            "MissLimit", "The ScreenScraper daily request limit for unrecognized games has been reached.")),
        _ => new ScreenScraperException(ScreenScraperFailure.Http, string.Format(
            ScreenScraperException.MessageFor("Http", "ScreenScraper returned HTTP {0}."), statusCode))
    };

    private static ScreenScraperException InvalidResponse() =>
        Failure(ScreenScraperFailure.Response, "ScreenScraper returned an invalid response.");

    private static ScreenScraperException Failure(ScreenScraperFailure failure, string fallback) =>
        new(failure, ScreenScraperException.MessageFor(failure.ToString(), fallback));

    private static bool HasApiError(JsonNode? error) =>
        error is JsonObject { Count: > 0 } or JsonArray { Count: > 0 } ||
        !string.IsNullOrWhiteSpace(ReadText(error));

    private static JsonNode? FindNode(JsonNode root, string name)
    {
        if (root is JsonObject rootObject && rootObject.TryGetPropertyValue(name, out var direct))
            return direct;

        if (root is JsonObject container &&
            container["response"] is JsonObject responseObject &&
            responseObject.TryGetPropertyValue(name, out var nested))
        {
            return nested;
        }

        return null;
    }

    private static ScraperSearchResult? ParseGame(JsonObject game, string language)
    {
        var id = game["id"] is JsonValue scalarId && scalarId.GetValueKind() is JsonValueKind.String or JsonValueKind.Number
            ? ReadText(scalarId) : null;
        var title = SelectLocalizedText(game["noms"], language, isRegion: true, stringsOnly: true)
                    ?? ReadText(game["nom"], stringsOnly: true);
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
            return null;

        var artwork = SelectPackaging(game["medias"], language);
        return new ScraperSearchResult
        {
            Source = "ScreenScraper",
            Id = id,
            Title = ScraperText.Decode(title),
            Description = ScraperText.Decode(SelectLocalizedText(game["synopsis"], language, isRegion: false)) ?? string.Empty,
            Developer = ScraperText.Decode(ReadText(game["developpeur"])),
            Publisher = ScraperText.Decode(ReadText(game["editeur"])),
            MaxPlayers = ScraperText.Decode(ReadText(game["joueurs"])),
            Platform = ScraperText.Decode(ReadText(game["systeme"])),
            ProviderPlatformIds = int.TryParse(ReadText((game["systeme"] as JsonObject)?["id"]),
                NumberStyles.None, CultureInfo.InvariantCulture, out var systemId) && systemId > 0
                ? new[] { systemId } : Array.Empty<int>(),
            Genre = ScraperText.Decode(SelectGenre(game["genres"], language)),
            ReleaseDate = SelectReleaseDate(game["dates"], language),
            Rating = NormalizeRating(game["note"]),
            CoverUrl = artwork.GetValueOrDefault(AssetType.Cover)?.Url,
            Box3DUrl = artwork.GetValueOrDefault(AssetType.Box3D)?.Url,
            CoverSpineUrl = artwork.GetValueOrDefault(AssetType.CoverSpine)?.Url,
            CoverBackUrl = artwork.GetValueOrDefault(AssetType.CoverBack)?.Url,
            PackagingRegions = artwork.Where(entry => entry.Value.Region != null)
                .ToDictionary(entry => entry.Key, entry => entry.Value.Region!),
            PackagingRegion = artwork.Values.Select(entry => entry.Region).FirstOrDefault(region => region != null),
            WallpaperUrl = SelectMediaUrl(game["medias"], language, "fanart"),
            ScreenshotUrl = SelectMediaUrl(game["medias"], language, "ss", "sstitle"),
            LogoUrl = SelectMediaUrl(game["medias"], language, "wheel-hd", "wheel"),
            VideoUrl = SelectMediaUrl(game["medias"], language, "video"),
            MarqueeUrl = SelectMediaUrl(game["medias"], language, "marquee", "screenmarquee"),
            BezelUrl = SelectMediaUrl(game["medias"], language, "bezel-16-9", "bezel-16-10", "bezel-4-3"),
            ControlPanelUrl = SelectMediaUrl(game["medias"], language, "cpanel", "controlpanel"),
            Documents = ReadDocuments(game["medias"])
        };
    }

    private static List<ScraperDocument> ReadDocuments(JsonNode? medias)
    {
        var documents = new List<ScraperDocument>();
        var urls = new HashSet<string>(StringComparer.Ordinal);

        void AddDocument(JsonNode? node, string? region = null)
        {
            if (node is JsonArray variants)
            {
                foreach (var variant in variants)
                    AddDocument(variant, region);
                return;
            }

            var entry = node as JsonObject;
            var url = entry != null ? ReadText(entry["url"]) : ReadText(node);
            var format = entry != null ? ReadText(entry["format"]) : null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
                (!string.IsNullOrWhiteSpace(format) && !string.Equals(format, "pdf", StringComparison.OrdinalIgnoreCase)) ||
                !urls.Add(url!))
                return;

            documents.Add(new ScraperDocument
            {
                Url = url!,
                Title = entry != null
                    ? ScraperText.Decode(ReadText(entry["nom"]) ?? ReadText(entry["name"]) ?? ReadText(entry["title"]))
                    : null,
                Region = entry != null ? ReadText(entry["region"]) ?? region : region,
                Number = documents.Count + 1
            });
        }

        if (medias is JsonArray entries)
        {
            foreach (var entry in entries.OfType<JsonObject>())
            {
                if (string.Equals(ReadText(entry["type"]), "manuel", StringComparison.OrdinalIgnoreCase))
                    AddDocument(entry);
            }
        }
        else if (medias is JsonObject mediaObject && mediaObject["media_manuel"] is JsonObject manuals)
        {
            const string prefix = "media_manuel_";
            foreach (var pair in manuals)
            {
                // The documented object form also contains checksum fields, not download URLs.
                if (!pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    pair.Key.EndsWith("_crc", StringComparison.OrdinalIgnoreCase) ||
                    pair.Key.EndsWith("_md5", StringComparison.OrdinalIgnoreCase) ||
                    pair.Key.EndsWith("_sha1", StringComparison.OrdinalIgnoreCase))
                    continue;

                AddDocument(pair.Value, pair.Key[prefix.Length..]);
            }
        }

        return documents;
    }

    private static string? ReadText(JsonNode? node, bool stringsOnly = false)
    {
        if (node == null)
            return null;

        if (node is JsonValue scalar)
        {
            if (stringsOnly && scalar.GetValueKind() != JsonValueKind.String)
                return null;
            return scalar.ToString().Trim() is { Length: > 0 } value ? value : null;
        }

        if (node is JsonObject obj)
        {
            foreach (var key in new[] { "text", "nom", "name", "value" })
            {
                var value = ReadText(obj[key], stringsOnly);
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }
        }

        return null;
    }

    private static string? SelectLocalizedText(JsonNode? node, string language, bool isRegion, bool stringsOnly = false)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in BuildLocalizedObjectKeys(language, isRegion))
            {
                var value = ReadText(obj[key], stringsOnly);
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }

            return ReadText(obj, stringsOnly);
        }

        if (node is not JsonArray entries)
            return ReadText(node, stringsOnly);

        var preferredCodes = BuildPreferredCodes(language, isRegion);
        foreach (var code in preferredCodes)
        {
            foreach (var entry in entries.OfType<JsonObject>())
            {
                var entryCode = ReadText(entry[isRegion ? "region" : "langue"])
                                ?? ReadText(entry["language"]);
                if (string.Equals(entryCode, code, StringComparison.OrdinalIgnoreCase) &&
                    (ReadText(entry["text"], stringsOnly) ?? ReadText(entry, stringsOnly)) is { } localized)
                    return localized;
            }
        }

        return entries.OfType<JsonObject>()
            .Select(entry => ReadText(entry["text"], stringsOnly) ?? ReadText(entry, stringsOnly))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    private static IReadOnlyList<string> BuildPreferredCodes(string language, bool isRegion)
    {
        if (!isRegion)
            return language == "de" ? new[] { "de", "en", "fr" } : new[] { "en", "de", "fr" };

        return language == "de"
            ? new[] { "de", "eu", "wor", "ss", "us" }
            : new[] { "wor", "us", "eu", "ss", "uk" };
    }

    private static IEnumerable<string> BuildLocalizedObjectKeys(string language, bool isRegion)
    {
        var prefix = isRegion ? "nom_" : "synopsis_";
        return BuildPreferredCodes(language, isRegion).Select(code => prefix + code);
    }

    private static string? SelectGenre(JsonNode? node, string language)
    {
        if (node is JsonObject genreObject)
        {
            var mainGenreIndex = FindMainGenreIndex(genreObject["genres_id"] as JsonArray);
            foreach (var code in BuildPreferredCodes(language, isRegion: false))
            {
                if (genreObject[$"genres_{code}"] is not JsonArray localizedGenres || localizedGenres.Count == 0)
                    continue;

                var selectedIndex = Math.Clamp(mainGenreIndex, 0, localizedGenres.Count - 1);
                var value = ReadText((localizedGenres[selectedIndex] as JsonObject)?[$"genre_{code}"])
                            ?? ReadText(localizedGenres[selectedIndex]);
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }

            return null;
        }

        if (node is not JsonArray genres)
            return SelectLocalizedText(node, language, isRegion: false);

        var genre = genres.OfType<JsonObject>()
                        .FirstOrDefault(item => ReadText(item["principale"]) == "1")
                    ?? genres.OfType<JsonObject>().FirstOrDefault();
        if (genre == null)
            return null;

        return SelectLocalizedText(genre["noms"], language, isRegion: false)
               ?? ReadText(genre["nom"])
               ?? ReadText(genre["nomcourt"]);
    }

    private static DateTime? SelectReleaseDate(JsonNode? node, string language)
    {
        string? value;
        if (node is JsonObject dates)
        {
            value = BuildPreferredCodes(language, isRegion: true)
                .Select(code => ReadText(dates[$"date_{code}"]))
                .FirstOrDefault(date => !string.IsNullOrWhiteSpace(date));
        }
        else
        {
            value = SelectLocalizedText(node, language, isRegion: true);
        }

        if (string.IsNullOrWhiteSpace(value))
            return null;

        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
    }

    private static double? NormalizeRating(JsonNode? node)
    {
        var text = ReadText(node);
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var rating))
            return null;

        return Math.Clamp(rating * 5.0, 0, 100);
    }

    private sealed record PackagingImage(string Url, string? Region, string? Edition);

    private static readonly (AssetType Type, string ApiType, string LegacyType)[] PackagingTypes =
    [
        (AssetType.Cover, "box-2D", "2d"),
        (AssetType.Box3D, "box-3D", "3d"),
        (AssetType.CoverSpine, "box-2D-side", "2d_side"),
        (AssetType.CoverBack, "box-2D-back", "2d_back")
    ];

    private static Dictionary<AssetType, PackagingImage> SelectPackaging(JsonNode? node, string language)
    {
        var selected = new Dictionary<AssetType, PackagingImage>();
        var regions = BuildPreferredCodes(language, isRegion: true)
            .Select((region, index) => (region, index))
            .ToDictionary(entry => entry.region, entry => entry.index, StringComparer.OrdinalIgnoreCase);
        PackagingImage? reference = null;
        foreach (var (type, apiType, legacyType) in PackagingTypes)
        {
            var candidates = node switch
            {
                JsonArray array => array.OfType<JsonObject>()
                    .Where(media => string.Equals(ReadText(media["type"]), apiType, StringComparison.OrdinalIgnoreCase))
                    .Select(media => Candidate(ReadText(media["url"]), ReadText(media["region"]),
                        ReadText(media["version"]), ReadText(media["support"] ?? media["numsupport"]))),
                JsonObject obj => ReadLegacyPackaging(obj, apiType, legacyType),
                _ => []
            };
            var matched = candidates.OfType<PackagingImage>()
                .OrderByDescending(image => reference?.Region != null && Same(image.Region, reference.Region))
                .ThenByDescending(image => reference?.Edition != null && Same(image.Edition, reference.Edition))
                .ThenBy(image => image.Region != null ? regions.GetValueOrDefault(image.Region, int.MaxValue) : int.MaxValue)
                .FirstOrDefault();
            if (matched == null)
                continue;
            selected[type] = matched;
            if (reference == null || reference.Region == null && matched.Region != null)
                reference = matched;
        }
        return selected;

        static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static PackagingImage? Candidate(string? url, string? region, string? version = null, string? support = null) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? new(url!, region, version != null || support != null ? $"{support}:{version}" : null)
            : null;

    private static IEnumerable<PackagingImage?> ReadLegacyPackaging(JsonObject media, string apiType, string legacyType)
    {
        var boxes = media["media_boitiers"] as JsonObject;
        var fields = legacyType switch
        {
            "2d_side" => new[] { legacyType, "2d-side", "2dside", "side" },
            "2d_back" => new[] { legacyType, "2d-back", "2dback", "back" },
            _ => new[] { legacyType }
        };
        foreach (var name in fields)
        {
            var field = $"media_boitiers_{name}";
            var prefix = $"media_boitier_{name}_";
            foreach (var candidate in Read(boxes?[field] ?? media[field], [prefix]))
                yield return candidate;
        }
        foreach (var candidate in Read(boxes?[apiType] ?? media[apiType],
                     fields.Select(name => $"media_boitier_{name}_").ToArray()))
            yield return candidate;

        static IEnumerable<PackagingImage?> Read(JsonNode? node, string[] prefixes)
        {
            if (node is not JsonObject regional)
            {
                yield return Candidate(ReadText(node), null);
                yield break;
            }
            if (ReadText(regional["url"]) is { } url)
                yield return Candidate(url, ReadText(regional["region"]), ReadText(regional["version"]));
            foreach (var (key, value) in regional)
            {
                // Older responses encode the region in the exact role's field name.
                var prefix = prefixes.FirstOrDefault(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (prefix != null)
                    yield return Candidate(ReadText(value), key[prefix.Length..]);
            }
        }
    }

    private static string? SelectMediaUrl(JsonNode? node, string language, params string[] types)
    {
        if (node is JsonObject mediaObject)
            return SelectObjectMediaUrl(mediaObject, language, types);

        if (node is not JsonArray mediaEntries)
            return null;

        foreach (var type in types)
        {
            var candidates = mediaEntries
                .OfType<JsonObject>()
                .Where(media => string.Equals(ReadText(media["type"]), type, StringComparison.OrdinalIgnoreCase))
                .Select(media => new
                {
                    Url = ReadText(media["url"]),
                    Region = ReadText(media["region"])
                })
                .Where(media => !string.IsNullOrWhiteSpace(media.Url))
                .ToList();

            foreach (var region in BuildPreferredCodes(language, isRegion: true))
            {
                var preferred = candidates.FirstOrDefault(media =>
                    string.Equals(media.Region, region, StringComparison.OrdinalIgnoreCase));
                if (preferred != null)
                    return preferred.Url;
            }

            if (candidates.Count > 0)
                return candidates[0].Url;
        }

        return null;
    }

    private static int FindMainGenreIndex(JsonArray? genreIds)
    {
        if (genreIds == null)
            return 0;

        for (var index = 0; index < genreIds.Count; index++)
        {
            if (genreIds[index] is JsonObject genre && ReadText(genre["principale"]) == "1")
                return index;
        }

        return 0;
    }

    private static string? SelectObjectMediaUrl(JsonObject medias, string language, IReadOnlyList<string> types)
    {
        foreach (var type in types)
        {
            var value = type switch
            {
                "ss" or "sstitle" => ReadText(medias["media_screenshot"]),
                "fanart" => ReadText(medias["media_fanart"]),
                "video" => ReadText(medias["media_video"]),
                "marquee" => ReadText(medias["media_marquee"]),
                "screenmarquee" => ReadText(medias["media_screenmarquee"]),
                "wheel" or "wheel-hd" => SelectRegionalMedia(
                    medias["media_wheels"], "media_wheel_", language),
                "bezel-4-3" => SelectRegionalMedia(
                    (medias["media_bezels"] as JsonObject)?["media_bezel4-3"], "media_bezel4-3_", language),
                "bezel-16-9" => SelectRegionalMedia(
                    (medias["media_bezels"] as JsonObject)?["media_bezel16-9"], "media_bezel16-9_", language),
                "bezel-16-10" => SelectRegionalMedia(
                    (medias["media_bezels"] as JsonObject)?["media_bezel16-10"], "media_bezel16-10_", language),
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }

    private static string? SelectRegionalMedia(JsonNode? node, string keyPrefix, string language)
    {
        if (node is not JsonObject media)
            return ReadText(node);

        foreach (var region in BuildPreferredCodes(language, isRegion: true))
        {
            var value = ReadText(media[keyPrefix + region]);
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return media
            .Where(pair => pair.Key.StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(pair => ReadText(pair.Value))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }
}
