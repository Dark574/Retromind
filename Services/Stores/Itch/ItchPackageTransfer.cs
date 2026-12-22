using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchLocalPackage(long Length, string Sha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchLaunchHint[]? LaunchTargets = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchInstalledUpload? InstalledUpload = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchArchiveEvidence? ArchiveEvidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ArchiveGeneration = null);

internal sealed class ItchPackageTransfer(HttpClient client, Uri api, HttpClient? externalClient = null)
{
    internal const long MaxPackageBytes = 128L * 1024 * 1024 * 1024;
    internal const long MaxPackageRecordBytes = 1024 * 1024;
    private const int ProbeBytes = 16 * 1024;
    private const string ItchMirrorHost = "itchio-mirror.cb031a832f44726753d6267436f3b414.r2.cloudflarestorage.com";
    private static readonly string[] PresignParameters =
    [
        "X-Amz-Algorithm", "X-Amz-Credential", "X-Amz-Date", "X-Amz-Expires", "X-Amz-Signature", "X-Amz-SignedHeaders"
    ];
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(45);
    private static readonly HttpClient PublicClient = ItchExternalHttp.CreateClient();

    internal static ItchPackageTransfer Shared { get; } = new(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        MaxResponseDrainSize = 0,
        ConnectTimeout = TimeSpan.FromSeconds(20)
    })
    { Timeout = ReadTimeout }, new Uri("https://api.itch.io/"));

    internal sealed record PartialIdentity(string Resource, string Validator, long Length);

    internal async Task<JsonElement[]> ReadBuildsAsync(long uploadId, long? buildId, long? downloadKey, string credential,
        CancellationToken ct)
    {
        var path = buildId is { } id ? $"builds/{id}" : $"uploads/{uploadId}/builds";
        if (downloadKey is { } key)
            path += $"?download_key_id={key.ToString(CultureInfo.InvariantCulture)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(api, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        request.Headers.UserAgent.ParseAdd("Retromind/itch.io");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new ItchException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => ItchFailure.InvalidCredentials,
                    HttpStatusCode.Forbidden or HttpStatusCode.NotFound => ItchFailure.DownloadDenied,
                    HttpStatusCode.TooManyRequests => ItchFailure.RateLimited,
                    _ => ItchFailure.Offline
                }, RetryAt(response));
            await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            using var result = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false));
            return buildId == null ? ItchJson.Items(result.RootElement, "builds").Select(build => build.Clone()).ToArray() :
                [ItchJson.Field(result.RootElement, "build").Clone()];
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ItchException(ItchFailure.Offline);
        }
        catch (HttpRequestException exception) { throw ToTransferError(exception); }
        catch (JsonException) { throw new ItchException(ItchFailure.Catalog); }
    }

    internal async Task<PartialIdentity?> ReadClassicValidatorAsync(long uploadId, long? downloadKey, string credential,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await OpenAsync(ArtifactAddress(uploadId, null, downloadKey), credential,
                new RangeHeaderValue(0, 0), null, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.PartialContent || IsBrowserContent(response) ||
                response.Content.Headers.ContentRange is not { Unit: "bytes", From: 0, To: 0 } range)
                return null;
            var length = GetProbeLength(response);
            return length is > 0 and <= MaxPackageBytes ? GetIdentity(response, range.Length, external: false) : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ItchException(ItchFailure.Offline);
        }
        catch (HttpRequestException exception)
        {
            throw ToTransferError(exception);
        }
    }

    internal async Task<ItchUpload> ProbeHostedArchiveAsync(ItchUpload upload, long? downloadKey, string credential,
        CancellationToken ct)
    {
        if (upload.Status != ItchUploadStatus.ProbeRequired || upload.BuildId != null)
            return upload;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await OpenAsync(ArtifactAddress(upload.Id ?? throw new ItchException(ItchFailure.DownloadDenied), null, downloadKey), credential,
                new RangeHeaderValue(0, ProbeBytes - 1), null, timeout.Token).ConfigureAwait(false);
            var headers = response.Content.Headers;
            var length = GetProbeLength(response);
            if (length is <= 0 or > MaxPackageBytes)
                return upload with { Status = ItchUploadStatus.FormatUnverified };

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var (prefix, count, format) = await ReadArchivePrefixAsync(stream, timeout.Token).ConfigureAwait(false);
            var name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName;
            var suggestedName = ItchUpload.ReadDisplayLabel(name?.Trim('"'));
            if (suggestedName?.IndexOfAny(['/', '\\', '?', '#']) >= 0)
                suggestedName = null;
            return upload with
            {
                Status = ItchPackageExtractor.IsSupportedPrefix(prefix, count, timeout.Token)
                    ? ItchUploadStatus.Ready : ItchArchiveReader.RequiresReader(format) && !ItchArchiveReader.IsAvailable(format)
                        ? ItchUploadStatus.ArchiveReaderUnavailable : ItchUploadStatus.UnsupportedFormat,
                Size = length ?? upload.Size,
                Filename = suggestedName ?? upload.Filename
            };
        }
        catch (ItchException exception)
        {
            return upload with { Status = exception.Failure is ItchFailure.InvalidCredentials or ItchFailure.DownloadDenied
                ? ItchUploadStatus.Unavailable : ItchUploadStatus.FormatUnverified };
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException ||
                                          exception is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return upload with { Status = ItchUploadStatus.FormatUnverified };
        }
    }

    internal async Task ProbeExternalArchiveAsync(ItchDownloadPlan plan, long? downloadKey, string credential, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await OpenAsync(ArtifactAddress(plan.UploadId ?? throw new ItchException(ItchFailure.DownloadDenied), null, downloadKey), credential,
                new RangeHeaderValue(0, ProbeBytes - 1), null, timeout.Token, external: true).ConfigureAwait(false);
            if (GetProbeLength(response) is <= 0 or > MaxPackageBytes)
                throw new ItchException(ItchFailure.ExternalUnsupportedArchive);
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await VerifyExternalPrefixAsync(input, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ItchException(ItchFailure.Offline);
        }
        catch (HttpRequestException exception)
        {
            throw ToTransferError(exception);
        }
        catch (IOException)
        {
            throw new ItchException(ItchFailure.Offline);
        }
    }

    private static long? GetProbeLength(HttpResponseMessage response)
    {
        var headers = response.Content.Headers;
        if (HasNonIdentityEncoding(headers))
            return -1;
        return response.StatusCode switch
        {
            HttpStatusCode.OK when headers.ContentRange == null => headers.ContentLength,
            HttpStatusCode.PartialContent when headers.ContentRange is { Unit: "bytes", From: 0, To: >= 0 } range &&
                                              range.To < ProbeBytes && range.Length > range.To &&
                                              (headers.ContentLength == null || headers.ContentLength == range.To + 1) => range.Length,
            _ => -1
        };
    }

    private static async Task<(byte[] Bytes, int Count, ItchArchiveFormat Format)> ReadArchivePrefixAsync(Stream stream, CancellationToken ct)
    {
        var prefix = new byte[ProbeBytes];
        const int signatureLength = 8;
        var count = await stream.ReadAtLeastAsync(prefix.AsMemory(0, signatureLength), signatureLength,
            throwOnEndOfStream: false, cancellationToken: ct).ConfigureAwait(false);
        var format = ItchArchiveReader.FromMagic(prefix.AsSpan(0, count));
        var wanted = format switch
        {
            ItchArchiveFormat.TarGzip or ItchArchiveFormat.TarBzip2 or ItchArchiveFormat.TarXz => ProbeBytes,
            ItchArchiveFormat.Unknown when !prefix.AsSpan(0, count).StartsWith("MZ"u8) => 512,
            _ => count
        };
        if (count < wanted)
            count += await stream.ReadAtLeastAsync(prefix.AsMemory(count, wanted - count), wanted - count,
                throwOnEndOfStream: false, cancellationToken: ct).ConfigureAwait(false);
        return (prefix, count, format);
    }

    private static async Task<ReadOnlyMemory<byte>> VerifyExternalPrefixAsync(Stream stream, CancellationToken ct)
    {
        var (bytes, count, _) = await ReadArchivePrefixAsync(stream, ct).ConfigureAwait(false);
        if (!ItchPackageExtractor.IsSupportedPrefix(bytes, count, ct))
        {
            var start = bytes.AsSpan(0, count);
            if (start.StartsWith("\ufeff"u8))
                start = start[3..];
            var text = Encoding.ASCII.GetString(start).TrimStart();
            throw new ItchException(text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("<html", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<head", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("<body", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<script", StringComparison.OrdinalIgnoreCase)
                    ? ItchFailure.ExternalBrowserRequired : ItchFailure.ExternalUnsupportedArchive);
        }
        return bytes.AsMemory(0, count);
    }

    internal async Task<ItchLocalPackage> DownloadAsync(StoreDirectoryDeletionHelper.DirectoryIdentity workspace,
        ItchDownloadPlan plan, long? downloadKey, string credential, long bytesPerSecond, Action<DownloadProgress> progress,
        CancellationToken ct, Action<string>? reportRestart = null, ItchLaunchHint[]? launchTargets = null,
        ItchUpload? providerUpload = null)
    {
        var path = Path.Combine(workspace.Path, "package");
        var identityPath = Path.Combine(workspace.Path, "partial.json");
        void VerifyCheckedOffer(PartialIdentity? identity, long? length)
        {
            if (plan.Archive?.SourceValidator is { } pinned)
            {
                if (identity != pinned) throw new ItchException(ItchFailure.ArchiveChanged);
            }
            else if (plan.Archive?.Update?.Offer is { Build: null, Metadata.CatalogLength: { } size } && length != size)
                throw new ItchException(ItchFailure.ArchiveChanged);
        }
        try
        {
            var address = ArtifactAddress(plan.UploadId ?? throw new ItchException(ItchFailure.DownloadDenied), plan.BuildId, downloadKey);
            var external = plan.ExternalDownload;
            using var initial = await OpenAsync(address, credential, null, null, ct, external)
                .ConfigureAwait(false);
            var expected = GetFullLength(initial);

            var observed = GetIdentity(initial, expected, external);
            VerifyCheckedOffer(observed, expected);
            var prior = ReadRecord<PartialIdentity>(workspace, identityPath);
            var priorFile = StoreDirectoryDeletionHelper.ReadRegularChild(workspace, path, singleLink: true);
            using var file = LinuxFileSystemHelper.OpenRegularFile(path,
                priorFile == null ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite, priorFile);

            long offset = 0;
            HttpResponseMessage? partial = null;
            HttpResponseMessage? replacement = null;
            string? restart = null;
            try
            {
                if (file.Length > 0)
                {
                    restart = GetRestartReason(initial, observed, prior, file.Length);
                    if (restart == null)
                    {
                        offset = file.Length;
                        if (offset < observed!.Length)
                        {
                            var tag = initial.Headers.ETag!;
                            var range = new RangeHeaderValue(offset, null);
                            try
                            {
                                partial = await OpenAsync(initial.RequestMessage!.RequestUri!, credential, range, tag, ct, external)
                                    .ConfigureAwait(false);
                            }
                            catch (ItchException exception) when (exception.Failure == ItchFailure.DownloadDenied &&
                                !IsApiOrigin(initial.RequestMessage!.RequestUri!))
                            {
                                // The CDN link can expire between reading the headers and requesting the range.
                                partial = await OpenAsync(address, credential, range, tag, ct, external).ConfigureAwait(false);
                            }
                            restart = GetRangeRestartReason(partial, observed, offset, external);
                            if (restart != null)
                            {
                                partial.Dispose();
                                partial = null;
                                offset = 0;
                                initial.Dispose();
                                replacement = await OpenAsync(address, credential, null, null, ct, external).ConfigureAwait(false);
                                expected = GetFullLength(replacement);
                                observed = GetIdentity(replacement, expected, external);
                                VerifyCheckedOffer(observed, expected);
                            }
                        }
                    }
                }

                if (offset == 0)
                {
                    // Retire the bytes before publishing the identity of a new representation.
                    file.SetLength(0);
                    file.Flush(flushToDisk: true);
                    if (restart != null)
                        reportRestart?.Invoke(restart);
                    if (observed != null)
                        WriteRecord(workspace, identityPath, observed);
                    else
                        DeleteRecord(workspace, identityPath);
                }

                if (offset != expected)
                {
                    var remaining = expected.GetValueOrDefault() - offset;
                    workspace.Verify();
                    if (!StoreDiskSpaceHelper.TryGetAvailableBytes(workspace.Path, out var available) ||
                        available < Math.Max(0, remaining) + StoreDiskSpaceHelper.FreeSpaceReserveBytes)
                        throw new ItchException(ItchFailure.InsufficientDownloadSpace);
                    file.Position = offset;
                    var limit = expected ?? Math.Min(MaxPackageBytes, available - StoreDiskSpaceHelper.FreeSpaceReserveBytes);
                    await CopyAsync(partial ?? replacement ?? initial, file, offset, expected, limit, bytesPerSecond, progress,
                        verifyPrefix: external && offset == 0, ct).ConfigureAwait(false);
                }

                if (file.Length <= 0 || expected != null && file.Length != expected)
                    throw new ItchException(ItchFailure.InvalidPackage);
                file.Flush(flushToDisk: true);
                file.Position = 0;
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
                var installedUpload = !external && providerUpload != null
                    ? ItchInstalledUpload.Capture(providerUpload, file.Length, observed) : null;
                var archiveEvidence = providerUpload == null ? null :
                    new ItchArchiveEvidence(ItchArchiveOffer.From(providerUpload), observed?.Length == file.Length ? observed : null);
                var package = new ItchLocalPackage(file.Length, hash, launchTargets, installedUpload, archiveEvidence);
                WriteRecord(workspace, Path.Combine(workspace.Path, "package.json"), package, MaxPackageRecordBytes);
                DeleteRecord(workspace, identityPath);
                return package;
            }
            finally
            {
                partial?.Dispose();
                replacement?.Dispose();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ItchException(ItchFailure.Offline);
        }
        catch (HttpRequestException exception)
        {
            throw ToTransferError(exception);
        }
    }

    private static DateTimeOffset? RetryAt(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.TooManyRequests || response.Headers.RetryAfter is not { } retry)
            return null;
        var now = DateTimeOffset.UtcNow;
        return retry.Date ?? (retry.Delta is { } delay
            ? delay > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay : null);
    }

    private static ItchException ToTransferError(HttpRequestException exception)
    {
        for (var cause = exception.InnerException; cause != null; cause = cause.InnerException)
            if (cause is ItchException itch)
                return itch;
        return new ItchException(ItchFailure.Offline);
    }

    private Uri ArtifactAddress(long uploadId, long? buildId, long? downloadKey)
    {
        var path = buildId is { } build ? $"builds/{build}/download/archive/default" : $"uploads/{uploadId}/download";
        if (downloadKey is { } key)
            path += $"?download_key_id={key.ToString(CultureInfo.InvariantCulture)}";
        return new Uri(api, path);
    }

    private async Task<HttpResponseMessage> OpenAsync(Uri address, string credential, RangeHeaderValue? range,
        EntityTagHeaderValue? validator, CancellationToken ct, bool external = false)
    {
        var allowResolver = IsApiOrigin(address);
        for (var hop = 0; hop <= 5; hop++)
        {
            var isApi = IsApiOrigin(address);
            if (external && !isApi)
                ItchExternalHttp.RequirePublicHttps(address);
            else if (address.Scheme != "https" || address.Port != 443 || address.UserInfo.Length != 0 || address.Fragment.Length != 0)
                throw new ItchException(ItchFailure.DownloadDenied);

            if (isApi && external && !allowResolver)
                throw new ItchException(ItchFailure.ExternalUnsafeAddress);
            if (external)
                allowResolver = false; // An external redirect chain never re-enters the authenticated API.

            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (external && !isApi)
                request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            request.Headers.AcceptEncoding.ParseAdd("identity");
            request.Headers.UserAgent.ParseAdd("Retromind/itch.io");
            if (isApi)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            else if (external ? CarriesResolverCredential(address, credential) :
                     Uri.UnescapeDataString(address.PathAndQuery).Contains(credential, StringComparison.Ordinal))
                throw new ItchException(external ? ItchFailure.ExternalUnsafeAddress : ItchFailure.DownloadDenied);

            request.Headers.Range = range;
            if (validator != null)
                request.Headers.IfRange = new RangeConditionHeaderValue(validator);

            var transport = external && !isApi ? externalClient ?? PublicClient : client;
            var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            try
            {
                // Capture the URI on custom handlers as well as on the application HTTP transport.
                response.RequestMessage ??= request;
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } redirect)
                {
                    address = new Uri(address, redirect);
                    continue;
                }

                if ((!external || isApi) && response.StatusCode == HttpStatusCode.OK &&
                    string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(ReadTimeout);
                    // The resolver can also return a short {url} body. Never buffer an unbounded response.
                    await response.Content.LoadIntoBufferAsync(65536, timeout.Token).ConfigureAwait(false);
                    using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false));
                    var url = ItchJson.Text(json.RootElement, "url");
                    if (string.IsNullOrEmpty(url) || !Uri.TryCreate(address, url, out var next))
                        throw new ItchException(ItchFailure.DownloadDenied);
                    address = next;
                    continue;
                }

                if ((int)response.StatusCode is 200 or 206 or 416)
                {
                    if (external && (isApi || IsBrowserContent(response)))
                        throw new ItchException(ItchFailure.ExternalBrowserRequired);
                    var result = response;
                    response = null!;
                    return result;
                }
                throw new ItchException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized when request.Headers.Authorization != null => ItchFailure.InvalidCredentials,
                    HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests or
                        HttpStatusCode.UnavailableForLegalReasons when external && !isApi => ItchFailure.ExternalBrowserRequired,
                    HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized => ItchFailure.DownloadDenied,
                    HttpStatusCode.TooManyRequests => ItchFailure.RateLimited,
                    _ => ItchFailure.Offline
                }, RetryAt(response));
            }
            catch (Exception ex) when (ex is JsonException or UriFormatException)
            {
                throw new ItchException(ItchFailure.DownloadDenied);
            }
            finally { response?.Dispose(); }
        }

        throw new ItchException(external ? ItchFailure.ExternalUnsafeAddress : ItchFailure.DownloadDenied);
    }

    private static bool IsBrowserContent(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is "text/html" or "application/xhtml+xml" or "application/json";

    private static bool CarriesResolverCredential(Uri address, string credential)
    {
        if (address.Query.TrimStart('?').Split('&').Any(parameter =>
                Uri.UnescapeDataString(parameter.Split('=', 2)[0]).ToLowerInvariant() is "download_key_id" or "api_key"))
            return true;
        var target = address.PathAndQuery;
        for (var depth = 0; depth < 8; depth++)
        {
            if (target.Contains(credential, StringComparison.Ordinal))
                return true;
            var decoded = Uri.UnescapeDataString(target);
            if (decoded == target)
                return false;
            target = decoded;
        }
        return true;
    }

    private static long? GetFullLength(HttpResponseMessage response)
    {
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.OK || headers.ContentRange != null || HasNonIdentityEncoding(headers) ||
            headers.ContentLength is <= 0 or > MaxPackageBytes)
            throw new ItchException(ItchFailure.InvalidPackage);
        return headers.ContentLength;
    }

    private bool IsApiOrigin(Uri address) => Uri.Compare(address, api, UriComponents.SchemeAndServer,
        UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static PartialIdentity? GetIdentity(HttpResponseMessage response, long? length, bool external)
    {
        return response.Headers.ETag is { IsWeak: false, Tag: not "*" } etag && length is > 0 &&
               response.RequestMessage?.RequestUri is { } uri
            ? new PartialIdentity(external ? StoreInstallationReceipt.Hash(uri.AbsoluteUri) : GetResourceHash(uri),
                StoreInstallationReceipt.Hash(etag.ToString()), length.Value)
            : null;
    }

    private static string GetResourceHash(Uri uri)
    {
        // This is the verified itch.io R2 mirror. Its SigV4 fields authorize a GET on the object
        // named by the origin and path. Keep every other parameter, including versionId and partNumber.
        if (uri.IdnHost != ItchMirrorHost || uri.Query.Length == 0)
            return StoreInstallationReceipt.Hash(uri.AbsoluteUri);

        var resourceParameters = new List<string>();
        var signature = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in uri.Query[1..].Split('&'))
        {
            var equals = parameter.IndexOf('=');
            if (equals < 0 || !PresignParameters.Contains(parameter[..equals], StringComparer.Ordinal))
                resourceParameters.Add(parameter);
            else if (!signature.TryAdd(parameter[..equals], parameter[(equals + 1)..]) || equals == parameter.Length - 1)
                return StoreInstallationReceipt.Hash(uri.AbsoluteUri);
        }
        if (signature.Count != PresignParameters.Length || signature["X-Amz-Algorithm"] != "AWS4-HMAC-SHA256" ||
            signature["X-Amz-SignedHeaders"] != "host")
            return StoreInstallationReceipt.Hash(uri.AbsoluteUri);

        var objectUri = uri.GetLeftPart(UriPartial.Path);
        if (resourceParameters.Count != 0)
            objectUri += "?" + string.Join('&', resourceParameters);
        return StoreInstallationReceipt.Hash(objectUri);
    }

    private static string? GetRestartReason(HttpResponseMessage response, PartialIdentity? current, PartialIdentity? prior, long offset)
    {
        if (response.Content.Headers.ContentLength == null)
            return "The server did not provide the package size.";
        if (current == null)
            return "The server did not provide a strong ETag.";
        if (prior == null)
            return "The saved bytes have no verified package identity.";
        if (prior.Resource != current.Resource)
            return "The artifact resource changed or its identity could not be verified.";
        if (prior.Length != current.Length)
            return "The package size changed.";
        if (prior.Validator != current.Validator)
            return "The package ETag changed.";
        return offset > current.Length ? "The saved bytes exceed the package size." : null;
    }

    private static string? GetRangeRestartReason(HttpResponseMessage response, PartialIdentity identity, long start, bool external)
    {
        if (response.StatusCode == HttpStatusCode.OK)
            return "The server returned a full response instead of the requested byte range (HTTP 200).";
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            return "The server rejected the requested byte range (HTTP 416).";
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.PartialContent || HasNonIdentityEncoding(headers) ||
            headers.ContentRange is not { Unit: "bytes" } range || range.From != start || range.To != identity.Length - 1 ||
            range.Length != identity.Length || headers.ContentLength != identity.Length - start)
            return "The range response did not confirm the requested byte offset and package size.";
        var current = GetIdentity(response, range.Length, external);
        if (current == null || current.Validator != identity.Validator)
            return "The range response did not confirm the original strong ETag.";
        return current.Resource != identity.Resource ? "The range response came from a different artifact resource." : null;
    }

    private static bool HasNonIdentityEncoding(HttpContentHeaders headers) =>
        headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase));

    private static async Task CopyAsync(HttpResponseMessage response, FileStream output, long offset, long? expected,
        long limit, long bytesPerSecond, Action<DownloadProgress> progress, bool verifyPrefix, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var lastUpdate = TimeSpan.Zero;
        var limiter = bytesPerSecond > 0 ? new DownloadRateLimiter(bytesPerSecond, TimeProvider.System) : null;
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[128 * 1024];
        var total = offset;
        progress(new DownloadProgress(total, expected));
        try
        {
            if (verifyPrefix)
            {
                idle.CancelAfter(ReadTimeout);
                ReadOnlyMemory<byte> prefix;
                try { prefix = await VerifyExternalPrefixAsync(input, idle.Token).ConfigureAwait(false); }
                catch (IOException) { throw new ItchException(ItchFailure.Offline); }
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                await WriteAsync(prefix).ConfigureAwait(false);
            }
            while (true)
            {
                idle.CancelAfter(ReadTimeout);
                int count;
                try { count = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
                catch (IOException) { throw new ItchException(ItchFailure.Offline); }
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (count == 0)
                    break;
                await WriteAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
                if (timer.Elapsed - lastUpdate < TimeSpan.FromMilliseconds(250))
                    continue;
                lastUpdate = timer.Elapsed;
                progress(new DownloadProgress(total, expected, (total - offset) / lastUpdate.TotalSeconds));
            }
        }
        finally
        {
            output.Flush(flushToDisk: true);
        }
        progress(new DownloadProgress(total, expected ?? total));

        async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes)
        {
            if (total + bytes.Length > limit)
                throw new ItchException(expected == null && limit < MaxPackageBytes
                    ? ItchFailure.InsufficientDownloadSpace : ItchFailure.InvalidPackage);
            await output.WriteAsync(bytes, ct).ConfigureAwait(false);
            if (limiter != null)
                await limiter.WaitAsync(bytes.Length, ct).ConfigureAwait(false);
            total += bytes.Length;
        }
    }

    internal static T? ReadRecord<T>(StoreDirectoryDeletionHelper.DirectoryIdentity directory, string path, long maxBytes = 16384) where T : class
    {
        var entry = StoreDirectoryDeletionHelper.ReadRegularChild(directory, path, singleLink: true);
        if (entry == null)
            return null;
        using var file = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
        if (file.Length > maxBytes)
            throw new ItchException(ItchFailure.Storage);
        try { return JsonSerializer.Deserialize<T>(file); }
        catch (JsonException) { throw new ItchException(ItchFailure.Storage); }
    }

    internal static void WriteRecord<T>(StoreDirectoryDeletionHelper.DirectoryIdentity directory, string path, T record, long maxBytes = long.MaxValue)
    {
        StoreDirectoryDeletionHelper.WriteRegularChildAtomically(directory, path, stream =>
        {
            JsonSerializer.Serialize(stream, record);
            if (stream.Length > maxBytes) throw new ItchException(ItchFailure.Storage);
            ((FileStream)stream).Flush(flushToDisk: true);
        }, singleLink: true);
        LinuxFileSystemHelper.FlushDirectory(directory.Path);
    }

    private static void DeleteRecord(StoreDirectoryDeletionHelper.DirectoryIdentity directory, string path)
    {
        if (StoreDirectoryDeletionHelper.ReadRegularChild(directory, path, singleLink: true) != null)
            LinuxFileSystemHelper.Unlink(path);
    }

    internal static bool IsValidHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
