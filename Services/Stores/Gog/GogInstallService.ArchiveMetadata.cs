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

internal sealed record GogArchiveChecksumResult(GogDownloadChecksum? Checksum, GogArchiveCheckProblem? Problem);

public sealed partial class GogInstallService
{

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
        IDictionary<string, GogArchiveChecksumResult> checksums, Action downlinkStarted, Action checksumStarted, CancellationToken ct,
        bool nameOnly = false, GogArchiveResponseObserver? observeResponse = null) =>
        (await ResolveArchivePartAsync(part, accessToken, checksums, downlinkStarted, checksumStarted, ct, nameOnly, observeResponse)
            .ConfigureAwait(false)).Metadata;

    private async Task<(GogArchiveFileMetadata Metadata, GogResolvedDownloadLink? Link)> ResolveArchivePartAsync(
        ArchivePart part, string accessToken, IDictionary<string, GogArchiveChecksumResult> checksums,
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
        if (!Uri.TryCreate(link.DownloadUrl, UriKind.Absolute, out var payload) || payload.Scheme != Uri.UriSchemeHttps ||
            payload.UserInfo.Length != 0 || !payload.IsDefaultPort)
            return (result with { Problem = new(GogArchiveCheckIssue.InvalidMetadata, GogArchiveApiEndpoint.Downlink) }, null);

        var name = ResolveFileName(link.DownloadUrl, string.Empty);
        if (string.IsNullOrWhiteSpace(name) || GogInstallerStagingPathHelper.SanitizeFileName(name) != name ||
            name is "." or ".." || name.StartsWith(".retromind-", StringComparison.OrdinalIgnoreCase))
            return (result with { Problem = new(GogArchiveCheckIssue.InvalidMetadata, GogArchiveApiEndpoint.Downlink) }, null);
        return (result with { Name = name }, link);
    }

    internal async Task<GogArchiveFileMetadata> ReadResolvedArchiveChecksumAsync(ArchivePart part, GogArchiveFileMetadata result,
        GogResolvedDownloadLink? link, IDictionary<string, GogArchiveChecksumResult> checksums, Action checksumStarted,
        CancellationToken ct, GogArchiveResponseObserver? observeResponse)
    {
        if (result.Problem != null)
            return result;
        if (string.IsNullOrWhiteSpace(link?.ChecksumUrl))
            return result with { Problem = new(GogArchiveCheckIssue.MissingChecksumLink, GogArchiveApiEndpoint.Checksum,
                Field: GogArchiveCheckField.ChecksumLink) };
        if (result.Name is not { } name || !Uri.TryCreate(link.ChecksumUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort || !Uri.TryCreate(link.DownloadUrl, UriKind.Absolute, out var payload) ||
            Uri.Compare(payload, uri, UriComponents.SchemeAndServer | UriComponents.Path,
                UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0)
            return result with { Problem = new(GogArchiveCheckIssue.ChecksumLinkInvalid, GogArchiveApiEndpoint.Checksum,
                Field: GogArchiveCheckField.ChecksumLink) };

        // A shared checksum URL is not sufficient to bind a document to a different file.
        var key = uri.AbsoluteUri + "\n" + name + "\n" + part.Size;
        if (!checksums.TryGetValue(key, out var resolved))
        {
            try
            {
                checksumStarted();
                using var xmlRequest = new HttpRequestMessage(HttpMethod.Get, uri);
                using var response = await SendArchiveMetadataAsync(xmlRequest, ct, GogArchiveApiEndpoint.Checksum, observeResponse)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                resolved = await ReadArchiveChecksumDocumentAsync(response, uri, name, part.Size, ct).ConfigureAwait(false);
                checksums.Add(key, resolved);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or
                TimeoutException or OperationCanceledException or InvalidDataException or InvalidOperationException)
            {
                // Repeated references to this checksum in the same comparison retain the
                // actual failure. Authentication and provider-limit exceptions still propagate.
                if (ex is GogArchiveRateLimit or HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
                    throw;
                resolved = new(null, GogArchiveCheckProblem.FromException(ex, GogArchiveApiEndpoint.Checksum));
                checksums[key] = resolved;
            }
        }
        return result with { Size = resolved.Checksum?.TotalSize, Md5 = resolved.Checksum?.Md5, Problem = resolved.Problem };
    }

    private async Task<GogArchiveChecksumResult> ReadArchiveChecksumDocumentAsync(HttpResponseMessage response, Uri checksumUri,
        string installerName, long? catalogSize, CancellationToken ct)
    {
        var headers = response.Content.Headers;
        var status = (int)response.StatusCode;
        var format = ChecksumResponseFormat(headers.ContentType?.MediaType);
        GogArchiveChecksumResult Reject(GogArchiveCheckIssue issue, GogArchiveCheckField field,
            long? expectedBytes = null, long? observedBytes = null) => new(null,
            new(issue, GogArchiveApiEndpoint.Checksum, status, field, expectedBytes, observedBytes, format));

        if (response.StatusCode == HttpStatusCode.NoContent || headers.ContentLength == 0)
            return Reject(GogArchiveCheckIssue.ChecksumDocumentEmpty, GogArchiveCheckField.Document);
        if (response.StatusCode != HttpStatusCode.OK || headers.ContentRange != null || response.Headers.Location != null)
            return Reject(GogArchiveCheckIssue.ChecksumMetadataIncomplete, GogArchiveCheckField.ResponseHeaders);

        long? maximumBytes = null;
        if (format == GogChecksumResponseFormat.BinaryOctetStream)
        {
            // Some GOG checksum XML is mislabeled as binary/octet-stream. Only accept the
            // explicitly named, complete metadata document, never the installer payload.
            if (headers.ContentDisposition != null || headers.ContentEncoding.Count != 0)
                return Reject(GogArchiveCheckIssue.ChecksumFormatUnsupported, GogArchiveCheckField.ResponseHeaders);
            if (!string.Equals(Uri.UnescapeDataString(checksumUri.Segments[^1]), installerName + ".xml", StringComparison.OrdinalIgnoreCase))
                return Reject(GogArchiveCheckIssue.ChecksumFormatUnsupported, GogArchiveCheckField.ChecksumLink);
            if (headers.ContentLength is not > 0 || catalogSize is not > 0 || headers.ContentLength >= catalogSize)
                return Reject(GogArchiveCheckIssue.ChecksumFormatUnsupported, GogArchiveCheckField.ContentLength, catalogSize, headers.ContentLength);
            // Large installers can have more than 64 KiB of legitimate chunk metadata.
            // Use the existing general checksum metadata limit and the declared document length.
            if (headers.ContentLength > _maxChecksumMetadataBytes)
                return Reject(GogArchiveCheckIssue.ChecksumMetadataTooLarge, GogArchiveCheckField.ContentLength,
                    _maxChecksumMetadataBytes, headers.ContentLength);
            maximumBytes = headers.ContentLength;
        }
        else if (format != GogChecksumResponseFormat.Xml)
            return Reject(GogArchiveCheckIssue.ChecksumFormatUnsupported, GogArchiveCheckField.ContentType);

        GogArchiveCheckProblem? problem = null;
        try
        {
            var bytes = await ReadLimitedChecksumMetadataAsync(response.Content, ct, maximumBytes, failure => problem = failure)
                .ConfigureAwait(false);
            if (bytes.Length == 0)
                return Reject(GogArchiveCheckIssue.ChecksumDocumentEmpty, GogArchiveCheckField.Document);
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(stream, CreateChecksumXmlReaderSettings());
            var valid = TryParseDownloadChecksum(reader, out var checksum, out problem, installerName);
            return new(valid ? checksum : null, problem == null ? null : problem with { HttpStatus = status, ResponseFormat = format });
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException || problem != null && ex is HttpIOException)
        {
            problem ??= new(GogArchiveCheckIssue.ChecksumDocumentInvalid, GogArchiveApiEndpoint.Checksum, Field: GogArchiveCheckField.Document);
            return new(null, problem with { HttpStatus = status, ResponseFormat = format });
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            var failure = GogArchiveCheckProblem.FromException(ex, GogArchiveApiEndpoint.Checksum);
            return new(null, failure with { HttpStatus = failure.HttpStatus ?? status, ResponseFormat = format, Field = GogArchiveCheckField.Document });
        }
    }

    private static GogChecksumResponseFormat ChecksumResponseFormat(string? mediaType)
    {
        if (string.Equals(mediaType, "application/xml", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, "text/xml", StringComparison.OrdinalIgnoreCase) ||
            mediaType?.EndsWith("+xml", StringComparison.OrdinalIgnoreCase) == true)
            return GogChecksumResponseFormat.Xml;
        if (string.Equals(mediaType, "binary/octet-stream", StringComparison.OrdinalIgnoreCase))
            return GogChecksumResponseFormat.BinaryOctetStream;
        if (string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            return GogChecksumResponseFormat.ApplicationOctetStream;
        return mediaType == null ? GogChecksumResponseFormat.Missing : GogChecksumResponseFormat.Other;
    }
}
