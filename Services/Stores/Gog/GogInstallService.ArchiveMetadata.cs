using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Retromind.Services.Stores.Gog.Auth;

namespace Retromind.Services.Stores.Gog;

internal sealed class GogArchiveRateLimit(DateTimeOffset? retryAt) : HttpRequestException(
    "GOG rate limited the archive metadata request.", null, HttpStatusCode.TooManyRequests)
{
    internal DateTimeOffset? RetryAt { get; } = retryAt;

    internal static void ThrowIfLimited(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests)
            return;
        var retry = response.Headers.RetryAfter;
        throw new GogArchiveRateLimit(retry?.Delta is { } delta ? DateTimeOffset.UtcNow + delta : retry?.Date);
    }
}

public sealed partial class GogInstallService
{
    private const int MaxMislabeledChecksumBytes = 64 * 1024;

    private static readonly HttpClient ArchiveMetadataClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        MaxResponseDrainSize = 0
    }) { Timeout = TimeSpan.FromSeconds(25) };

    private readonly HttpClient? _archiveMetadataOverride;

    internal GogInstallService(GogAuthService authService, HttpClient httpClient, HttpClient downloadHttpClient,
        HttpClient archiveMetadataClient) : this(authService, httpClient, downloadHttpClient) =>
        _archiveMetadataOverride = archiveMetadataClient;

    private async Task<HttpResponseMessage> SendArchiveMetadataAsync(HttpRequestMessage request, CancellationToken ct,
        GogArchiveApiEndpoint endpoint, GogArchiveResponseObserver? observeResponse)
    {
        if (request.Headers.UserAgent.Count == 0)
            foreach (var userAgent in _httpClient.DefaultRequestHeaders.UserAgent)
                request.Headers.UserAgent.Add(userAgent);
        var response = await (_archiveMetadataOverride ?? ArchiveMetadataClient)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        observeResponse?.Invoke(endpoint, request, response);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            using (response)
                GogArchiveRateLimit.ThrowIfLimited(response);
        }
        return response;
    }

    private static Uri RequireArchiveDownlinkUri(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !string.Equals(uri.IdnHost, ApiBaseUri.IdnHost, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The installer download link does not point to the GOG API.");
        return uri;
    }

    private async Task<JsonDocument> ParseArchiveJsonAsync(HttpResponseMessage response, bool metadataOnly, CancellationToken ct)
    {
        if (!metadataOnly)
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
        }
        return JsonDocument.Parse(await ReadArchiveJsonAsync(response, ct).ConfigureAwait(false));
    }

    private Task<byte[]> ReadArchiveJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType is not { } mediaType ||
            !mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) &&
            !mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GOG did not return JSON installer metadata.");
        return ReadLimitedChecksumMetadataAsync(response.Content, ct);
    }

    internal async Task<GogArchiveFileMetadata> ReadComparisonPartAsync(ArchivePart part, string accessToken,
        IDictionary<string, GogDownloadChecksum?> checksums, Action downlinkStarted, Action checksumStarted, CancellationToken ct,
        bool nameOnly = false, GogArchiveResponseObserver? observeResponse = null) =>
        (await ResolveArchivePartAsync(part, accessToken, checksums, downlinkStarted, checksumStarted, ct, nameOnly, observeResponse)
            .ConfigureAwait(false)).Metadata;

    private async Task<(GogArchiveFileMetadata Metadata, GogResolvedDownloadLink? Link)> ResolveArchivePartAsync(
        ArchivePart part, string accessToken, IDictionary<string, GogDownloadChecksum?> checksums,
        Action downlinkStarted, Action checksumStarted, CancellationToken ct, bool nameOnly = false,
        GogArchiveResponseObserver? observeResponse = null)
    {
        var (metadata, link) = await ResolveArchivePartNameAsync(part, accessToken, downlinkStarted, ct, observeResponse)
            .ConfigureAwait(false);
        return (nameOnly ? metadata : await ReadResolvedArchiveChecksumAsync(part, metadata, link, checksums,
            checksumStarted, ct, observeResponse).ConfigureAwait(false), link);
    }

    internal async Task<(GogArchiveFileMetadata Metadata, GogResolvedDownloadLink? Link)> ResolveArchivePartNameAsync(
        ArchivePart part, string accessToken, Action downlinkStarted, CancellationToken ct,
        GogArchiveResponseObserver? observeResponse)
    {
        var result = new GogArchiveFileMetadata(null, null, null, null);
        if (string.IsNullOrWhiteSpace(part.Downlink))
            return (result with { Problem = new(GogArchiveCheckIssue.MissingInstallerLink, GogArchiveApiEndpoint.Downlink) }, null);

        using var request = CreateAuthorizedRequest(RequireArchiveDownlinkUri(part.Downlink), accessToken);
        downlinkStarted();
        using var response = await SendArchiveMetadataAsync(request, ct, GogArchiveApiEndpoint.Downlink, observeResponse)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var link = ParseResolvedDownlink(System.Text.Encoding.UTF8.GetString(
            await ReadArchiveJsonAsync(response, ct).ConfigureAwait(false)));
        if (link == null)
            return (result with { Problem = new(GogArchiveCheckIssue.IncompleteMetadata, GogArchiveApiEndpoint.Downlink) }, null);

        var name = ResolveFileName(link.DownloadUrl, string.Empty);
        if (string.IsNullOrWhiteSpace(name) || GogInstallerStagingPathHelper.SanitizeFileName(name) != name ||
            name is "." or ".." || name.StartsWith(".retromind-", StringComparison.OrdinalIgnoreCase))
            return (result with { Problem = new(GogArchiveCheckIssue.InvalidMetadata, GogArchiveApiEndpoint.Downlink) }, null);
        return (result with { Name = name }, link);
    }

    internal async Task<GogArchiveFileMetadata> ReadResolvedArchiveChecksumAsync(ArchivePart part, GogArchiveFileMetadata result,
        GogResolvedDownloadLink? link, IDictionary<string, GogDownloadChecksum?> checksums, Action checksumStarted,
        CancellationToken ct, GogArchiveResponseObserver? observeResponse)
    {
        if (result.Name is not { } name || link == null || !Uri.TryCreate(link.ChecksumUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort || !Uri.TryCreate(link.DownloadUrl, UriKind.Absolute, out var payload) ||
            Uri.Compare(payload, uri, UriComponents.SchemeAndServer | UriComponents.Path,
                UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0)
            return result with { Problem = result.Problem ?? new(string.IsNullOrWhiteSpace(link?.ChecksumUrl)
                ? GogArchiveCheckIssue.MissingChecksumLink : GogArchiveCheckIssue.InvalidMetadata, GogArchiveApiEndpoint.Checksum) };

        GogArchiveCheckProblem? problem = null;
        if (!checksums.TryGetValue(uri.AbsoluteUri, out var checksum))
        {
            checksums.Add(uri.AbsoluteUri, null);
            checksumStarted();
            using var xmlRequest = new HttpRequestMessage(HttpMethod.Get, uri);
            using var xmlResponse = await SendArchiveMetadataAsync(xmlRequest, ct, GogArchiveApiEndpoint.Checksum, observeResponse)
                .ConfigureAwait(false);
            xmlResponse.EnsureSuccessStatusCode();
            var mediaType = xmlResponse.Content.Headers.ContentType?.MediaType;
            var mislabeledXml = IsMislabeledChecksumXml(xmlResponse, uri, name, part.Size);
            if (mislabeledXml || string.Equals(mediaType, "application/xml", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mediaType, "text/xml", StringComparison.OrdinalIgnoreCase) ||
                mediaType?.EndsWith("+xml", StringComparison.OrdinalIgnoreCase) == true)
            {
                try
                {
                    var xml = await ReadLimitedChecksumMetadataAsync(xmlResponse.Content, ct,
                        maximumBytes: mislabeledXml ? xmlResponse.Content.Headers.ContentLength : null).ConfigureAwait(false);
                    using var stream = new MemoryStream(xml, writable: false);
                    using var reader = XmlReader.Create(stream, CreateChecksumXmlReaderSettings());
                    if (TryParseDownloadChecksum(reader, out var parsed))
                        checksum = parsed;
                    else
                        problem = new(GogArchiveCheckIssue.InvalidMetadata, GogArchiveApiEndpoint.Checksum);
                }
                catch (Exception ex) when (ex is XmlException or InvalidDataException)
                { problem = new(GogArchiveCheckIssue.InvalidMetadata, GogArchiveApiEndpoint.Checksum); }
            }
            else
                problem = new(GogArchiveCheckIssue.InvalidMetadata, GogArchiveApiEndpoint.Checksum);
            checksums[uri.AbsoluteUri] = checksum;
        }
        return result with { Size = checksum?.TotalSize, Md5 = checksum?.Md5,
            Problem = problem ?? (checksum is { TotalSize: > 0, Md5: { Length: 32 } } ? null :
                new(GogArchiveCheckIssue.IncompleteChecksum, GogArchiveApiEndpoint.Checksum)) };
    }

    private static bool IsMislabeledChecksumXml(HttpResponseMessage response, Uri checksumUri,
        string installerName, long? catalogSize)
    {
        var headers = response.Content.Headers;
        // GOG may serve the named XML checksum document as binary/octet-stream.
        return string.Equals(headers.ContentType?.MediaType, "binary/octet-stream", StringComparison.OrdinalIgnoreCase) &&
            response.StatusCode == HttpStatusCode.OK && response.Headers.Location == null &&
            headers.ContentRange == null && headers.ContentDisposition == null && headers.ContentEncoding.Count == 0 &&
            headers.ContentLength is > 0 and <= MaxMislabeledChecksumBytes && headers.ContentLength < catalogSize &&
            string.Equals(Uri.UnescapeDataString(checksumUri.Segments[^1]), installerName + ".xml", StringComparison.OrdinalIgnoreCase);
    }
}
