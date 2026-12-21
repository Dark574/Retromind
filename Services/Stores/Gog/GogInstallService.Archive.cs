using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveProduct(string Id, string Title, string? BaseProductId)
{
    internal bool HasKnownTitle => IsKnownTitle(Id, Title);

    internal static bool IsKnownTitle(string id, string? title) =>
        !string.IsNullOrWhiteSpace(title) && !string.Equals(title.Trim(), $"GOG {id}", StringComparison.OrdinalIgnoreCase);
}
internal sealed record GogArchiveFileMetadata(string? Id, string? Name, long? Size, string? Md5)
{
    internal GogArchiveCheckProblem? Problem { get; init; }
}
internal sealed record GogArchiveVariant(GogInstallPlatform Platform, string Language, string? GroupId,
    string Version, IReadOnlyList<GogArchiveFileMetadata> Files);

public sealed partial class GogInstallService
{
    internal sealed record ArchivePart(string? Id, long? Size, string? Downlink)
    {
        public override string ToString() => nameof(ArchivePart);
    }

    internal sealed record ArchiveGroup(GogInstallPlatform Platform, string Language, string? Id, string Version,
        ArchivePart[] Parts, bool HasConsistentFileList);

    internal sealed record ArchiveProductMetadata(string Title, ArchiveGroup[] Groups, string[] DlcIds, bool HasInstallerList,
        bool HasCompleteVariantList, bool HasUnknownPlatform, string? BaseProductId, IReadOnlyDictionary<string, string> DlcTitles);

    internal async Task<HashSet<string>> ReadOwnedProductIdsAsync(string accessToken, CancellationToken ct,
        bool requireOwnedList = false, bool metadataOnly = false, GogArchiveResponseObserver? observeResponse = null)
    {
        var uri = new Uri(EmbedBaseUri, "user/data/games");
        using var request = CreateAuthorizedRequest(uri, accessToken);
        using var response = metadataOnly
            ? await SendArchiveMetadataAsync(request, ct, GogArchiveApiEndpoint.Ownership, observeResponse).ConfigureAwait(false)
            : await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (requireOwnedList)
                throw new HttpRequestException("GOG ownership request failed.", null, response.StatusCode);
            var detail = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"GOG owned-products request failed ({(int)response.StatusCode} {response.ReasonPhrase}): {ExtractErrorDetail(detail)}");
        }

        using var json = await ParseArchiveJsonAsync(response, metadataOnly, ct).ConfigureAwait(false);
        if (requireOwnedList && (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("owned", out var owned) || owned.ValueKind != JsonValueKind.Array ||
            owned.EnumerateArray().Any(id => !TryGetString(id, out var value) || !IsArchiveProductId(value))))
            throw new InvalidDataException("GOG returned an invalid ownership list.");
        return ExtractOwnedProductIds(json.RootElement);
    }

    internal async Task<ArchiveProductMetadata> ReadArchiveProductAsync(string productId, string accessToken,
        CancellationToken ct, bool metadataOnly = false, GogArchiveResponseObserver? observeResponse = null)
    {
        var uri = new Uri(ApiBaseUri, $"products/{Uri.EscapeDataString(productId)}?expand=downloads,expanded_dlcs");
        using var request = CreateAuthorizedRequest(uri, accessToken);
        using var response = metadataOnly
            ? await SendArchiveMetadataAsync(request, ct, GogArchiveApiEndpoint.Product, observeResponse).ConfigureAwait(false)
            : await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = await ParseArchiveJsonAsync(response, metadataOnly, ct).ConfigureAwait(false);
        var product = json.RootElement;
        if (product.ValueKind != JsonValueKind.Object || GetString(product, "id") != productId)
            throw new InvalidDataException("GOG returned metadata for an unexpected product.");

        JsonElement installers = default;
        var hasInstallers = product.TryGetProperty("downloads", out var downloads) &&
            downloads.ValueKind == JsonValueKind.Object && downloads.TryGetProperty("installers", out installers) &&
            installers.ValueKind == JsonValueKind.Array;
        var groups = new List<ArchiveGroup>();
        var completeVariantList = hasInstallers;
        var unknownPlatform = false;
        foreach (var group in hasInstallers ? installers.EnumerateArray() : Enumerable.Empty<JsonElement>())
        {
            if (group.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("GOG returned an invalid installer group.");

            var os = GetString(group, "os")?.Trim().ToLowerInvariant();
            var platform = os switch
            {
                "linux" => GogInstallPlatform.Linux,
                "windows" => GogInstallPlatform.Windows,
                _ => (GogInstallPlatform?)null
            };
            if (platform == null)
            {
                if (os is not ("mac" or "macos" or "osx"))
                {
                    completeVariantList = false;
                    unknownPlatform = true;
                }
                continue;
            }

            if (!group.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array ||
                files.GetArrayLength() == 0)
                throw new InvalidDataException("GOG returned an empty installer group.");

            var parts = files.EnumerateArray().Select(file =>
            {
                if (file.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("GOG returned an invalid installer part.");
                return new ArchivePart(GetString(file, "id"), GetLong(file, "size"), GetString(file, "downlink"));
            }).ToArray();
            var advertisedCount = GetLong(group, "count");
            var consistent = (!group.TryGetProperty("count", out _) || advertisedCount == parts.Length) &&
                parts.Select(part => part.Downlink).Distinct(StringComparer.Ordinal).Count() == parts.Length;
            var language = GogInstallerFingerprint.NormalizeLanguage(GetString(group, "language"));
            completeVariantList &= language.Length > 0 && consistent;
            groups.Add(new ArchiveGroup(platform.Value, language,
                GetString(group, "id"), GogInstallerFingerprint.NormalizeVersion(GetString(group, "version")), parts, consistent));
        }

        var dlcIds = new HashSet<string>(StringComparer.Ordinal);
        var dlcTitles = new Dictionary<string, string>(StringComparer.Ordinal);
        AddDlcIds(product, "expanded_dlcs");
        if (product.TryGetProperty("dlcs", out var dlcs) && dlcs.ValueKind == JsonValueKind.Object)
            AddDlcIds(dlcs, "products");

        var baseId = product.TryGetProperty("base_product", out var baseProduct) && baseProduct.ValueKind == JsonValueKind.Object
            ? GetString(baseProduct, "id") : null;
        return new ArchiveProductMetadata(GetString(product, "title") ?? string.Empty, groups.ToArray(), dlcIds.ToArray(),
            hasInstallers, completeVariantList, unknownPlatform, baseId != productId && IsArchiveProductId(baseId) ? baseId : null,
            dlcTitles);

        void AddDlcIds(JsonElement parent, string property)
        {
            if (!parent.TryGetProperty(property, out var children) || children.ValueKind != JsonValueKind.Array)
                return;
            foreach (var child in children.EnumerateArray())
                if (child.ValueKind == JsonValueKind.Object && GetString(child, "id") is { } id &&
                    id != productId && IsArchiveProductId(id))
                {
                    dlcIds.Add(id);
                    if (GetString(child, "title") is { } title && !string.IsNullOrWhiteSpace(title))
                        dlcTitles.TryAdd(id, title);
                }
        }
    }

    internal async Task<GogArchiveFileMetadata> ReadArchivePartAsync(ArchivePart part, string accessToken,
        Action requestStarted, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(part.Downlink))
            return new GogArchiveFileMetadata(part.Id, null, null, null);
        requestStarted();
        var link = await ResolveDownlinkAsync(part.Downlink, accessToken, ct).ConfigureAwait(false);
        if (link == null)
            return new GogArchiveFileMetadata(part.Id, null, null, null);

        var name = ResolveFileName(link.DownloadUrl, string.Empty);
        if (string.IsNullOrWhiteSpace(name) || !string.Equals(
                GogInstallerStagingPathHelper.SanitizeFileName(name), name, StringComparison.Ordinal) ||
            name is "." or ".." || name.StartsWith(".retromind-", StringComparison.OrdinalIgnoreCase))
            name = string.Empty;

        GogDownloadChecksum? checksum = null;
        if (Uri.TryCreate(link.ChecksumUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            requestStarted();
            try
            {
                checksum = await FetchDownloadChecksumAsync(link.ChecksumUrl!, ct).ConfigureAwait(false);
            }
            catch (GogInstallerChecksumException)
            {
                // Preserve the part name for the inventory even if its digest is unavailable.
            }
        }

        return new GogArchiveFileMetadata(part.Id, name.Length == 0 ? null : name, checksum?.TotalSize, checksum?.Md5);
    }

    internal static bool IsArchiveProductId(string? id) =>
        id is { Length: > 0 and <= 24 } && id.All(char.IsAsciiDigit);
}
