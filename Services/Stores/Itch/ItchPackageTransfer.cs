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
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchLocalPackage(long Length, string Sha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchLaunchHint[]? LaunchTargets = null);

internal sealed class ItchPackageTransfer(HttpClient client, Uri api)
{
    internal const long MaxPackageBytes = 128L * 1024 * 1024 * 1024;
    private const int ProbeBytes = 16 * 1024;
    private const string ItchMirrorHost = "itchio-mirror.cb031a832f44726753d6267436f3b414.r2.cloudflarestorage.com";
    private static readonly string[] PresignParameters =
    [
        "X-Amz-Algorithm", "X-Amz-Credential", "X-Amz-Date", "X-Amz-Expires", "X-Amz-Signature", "X-Amz-SignedHeaders"
    ];
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(45);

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

    internal async Task<ItchUpload> ProbeHostedArchiveAsync(ItchUpload upload, long? downloadKey, string credential,
        CancellationToken ct)
    {
        if (upload.Status != ItchUploadStatus.ProbeRequired || upload.BuildId != null)
            return upload;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await OpenAsync(ArtifactAddress(upload.Id, null, downloadKey), credential,
                new RangeHeaderValue(0, ProbeBytes - 1), null, timeout.Token).ConfigureAwait(false);
            var headers = response.Content.Headers;
            var length = response.StatusCode switch
            {
                HttpStatusCode.OK when headers.ContentRange == null => headers.ContentLength,
                HttpStatusCode.PartialContent when headers.ContentRange is { Unit: "bytes", From: 0, To: >= 0 } range &&
                                                  range.To < ProbeBytes && range.Length > range.To &&
                                                  (headers.ContentLength == null || headers.ContentLength == range.To + 1) => range.Length,
                _ => -1
            };
            if (length is <= 0 or > MaxPackageBytes || HasNonIdentityEncoding(headers))
                return upload with { Status = ItchUploadStatus.FormatUnverified };

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var prefix = new byte[ProbeBytes];
            const int signatureLength = 8;
            var count = await stream.ReadAtLeastAsync(prefix.AsMemory(0, signatureLength), signatureLength,
                throwOnEndOfStream: false, cancellationToken: timeout.Token).ConfigureAwait(false);
            var format = ItchArchiveReader.FromMagic(prefix.AsSpan(0, count));
            // Self-identifying containers need only their signature. TAR needs a real header.
            var wanted = format switch
            {
                ItchArchiveFormat.TarGzip or ItchArchiveFormat.TarBzip2 or ItchArchiveFormat.TarXz => ProbeBytes,
                ItchArchiveFormat.Unknown when !prefix.AsSpan(0, count).StartsWith("MZ"u8) => 512,
                _ => count
            };
            if (count < wanted)
                count += await stream.ReadAtLeastAsync(prefix.AsMemory(count, wanted - count), wanted - count,
                    throwOnEndOfStream: false, cancellationToken: timeout.Token).ConfigureAwait(false);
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

    internal async Task<ItchLocalPackage> DownloadAsync(StoreDirectoryDeletionHelper.DirectoryIdentity workspace,
        ItchDownloadPlan plan, long? downloadKey, string credential, long bytesPerSecond, Action<DownloadProgress> progress,
        CancellationToken ct, Action<string>? reportRestart = null, ItchLaunchHint[]? launchTargets = null)
    {
        var path = Path.Combine(workspace.Path, "package");
        var identityPath = Path.Combine(workspace.Path, "partial.json");
        try
        {
            var address = ArtifactAddress(plan.UploadId, plan.BuildId, downloadKey);
            using var initial = await OpenAsync(address, credential, null, null, ct)
                .ConfigureAwait(false);
            var expected = GetFullLength(initial);

            var observed = GetIdentity(initial, expected);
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
                                partial = await OpenAsync(initial.RequestMessage!.RequestUri!, credential, range, tag, ct)
                                    .ConfigureAwait(false);
                            }
                            catch (ItchException exception) when (exception.Failure == ItchFailure.DownloadDenied &&
                                !IsApiOrigin(initial.RequestMessage!.RequestUri!))
                            {
                                // The CDN link can expire between reading the headers and requesting the range.
                                partial = await OpenAsync(address, credential, range, tag, ct).ConfigureAwait(false);
                            }
                            restart = GetRangeRestartReason(partial, observed, offset);
                            if (restart != null)
                            {
                                partial.Dispose();
                                partial = null;
                                offset = 0;
                                initial.Dispose();
                                replacement = await OpenAsync(address, credential, null, null, ct).ConfigureAwait(false);
                                expected = GetFullLength(replacement);
                                observed = GetIdentity(replacement, expected);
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
                    await CopyAsync(partial ?? replacement ?? initial, file, offset, expected, limit, bytesPerSecond, progress, ct).ConfigureAwait(false);
                }

                if (file.Length <= 0 || expected != null && file.Length != expected)
                    throw new ItchException(ItchFailure.InvalidPackage);
                file.Flush(flushToDisk: true);
                file.Position = 0;
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
                var package = new ItchLocalPackage(file.Length, hash, launchTargets);
                WriteRecord(workspace, Path.Combine(workspace.Path, "package.json"), package);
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
        catch (HttpRequestException)
        {
            throw new ItchException(ItchFailure.Offline);
        }
    }

    private Uri ArtifactAddress(long uploadId, long? buildId, long? downloadKey)
    {
        var path = buildId is { } build ? $"builds/{build}/download/archive/default" : $"uploads/{uploadId}/download";
        if (downloadKey is { } key)
            path += $"?download_key_id={key.ToString(CultureInfo.InvariantCulture)}";
        return new Uri(api, path);
    }

    private async Task<HttpResponseMessage> OpenAsync(Uri address, string credential, RangeHeaderValue? range,
        EntityTagHeaderValue? validator, CancellationToken ct)
    {
        for (var hop = 0; hop <= 5; hop++)
        {
            if (address.Scheme != "https" || address.Port != 443 || !string.IsNullOrEmpty(address.UserInfo) ||
                !string.IsNullOrEmpty(address.Fragment))
                throw new ItchException(ItchFailure.DownloadDenied);

            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            request.Headers.UserAgent.ParseAdd("Retromind/itch.io");
            if (IsApiOrigin(address))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            else if (Uri.UnescapeDataString(address.PathAndQuery).Contains(credential, StringComparison.Ordinal))
                throw new ItchException(ItchFailure.DownloadDenied);

            request.Headers.Range = range;
            if (validator != null)
                request.Headers.IfRange = new RangeConditionHeaderValue(validator);

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            try
            {
                // Capture the URI on custom handlers as well as on the application HTTP transport.
                response.RequestMessage ??= request;
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } redirect)
                {
                    address = new Uri(address, redirect);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.OK &&
                    response.Content.Headers.ContentType?.MediaType == "application/json")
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
                    var result = response;
                    response = null!;
                    return result;
                }
                throw new ItchException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized when request.Headers.Authorization != null => ItchFailure.InvalidCredentials,
                    HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized => ItchFailure.DownloadDenied,
                    _ => ItchFailure.Offline
                });
            }
            catch (Exception ex) when (ex is JsonException or UriFormatException)
            {
                throw new ItchException(ItchFailure.DownloadDenied);
            }
            finally { response?.Dispose(); }
        }

        throw new ItchException(ItchFailure.DownloadDenied);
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

    private static PartialIdentity? GetIdentity(HttpResponseMessage response, long? length)
    {
        return response.Headers.ETag is { IsWeak: false, Tag: not "*" } etag && length is > 0 &&
               response.RequestMessage?.RequestUri is { } uri
            ? new PartialIdentity(GetResourceHash(uri), StoreInstallationReceipt.Hash(etag.ToString()), length.Value)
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

    private static string? GetRangeRestartReason(HttpResponseMessage response, PartialIdentity identity, long start)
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
        var current = GetIdentity(response, range.Length);
        if (current == null || current.Validator != identity.Validator)
            return "The range response did not confirm the original strong ETag.";
        return current.Resource != identity.Resource ? "The range response came from a different artifact resource." : null;
    }

    private static bool HasNonIdentityEncoding(HttpContentHeaders headers) =>
        headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase));

    private static async Task CopyAsync(HttpResponseMessage response, FileStream output, long offset, long? expected,
        long limit, long bytesPerSecond, Action<DownloadProgress> progress, CancellationToken ct)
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
            while (true)
            {
                idle.CancelAfter(ReadTimeout);
                int count;
                try { count = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
                catch (IOException) { throw new ItchException(ItchFailure.Offline); }
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (count == 0)
                    break;
                if (total + count > limit)
                    throw new ItchException(expected == null && limit < MaxPackageBytes
                        ? ItchFailure.InsufficientDownloadSpace : ItchFailure.InvalidPackage);
                await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                if (limiter != null)
                    await limiter.WaitAsync(count, ct).ConfigureAwait(false);
                total += count;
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
    }

    internal static T? ReadRecord<T>(StoreDirectoryDeletionHelper.DirectoryIdentity directory, string path) where T : class
    {
        var entry = StoreDirectoryDeletionHelper.ReadRegularChild(directory, path, singleLink: true);
        if (entry == null)
            return null;
        using var file = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
        if (file.Length > 16384)
            throw new ItchException(ItchFailure.Storage);
        try { return JsonSerializer.Deserialize<T>(file); }
        catch (JsonException) { throw new ItchException(ItchFailure.Storage); }
    }

    internal static void WriteRecord<T>(StoreDirectoryDeletionHelper.DirectoryIdentity directory, string path, T record)
    {
        StoreDirectoryDeletionHelper.WriteRegularChildAtomically(directory, path, stream =>
        {
            JsonSerializer.Serialize(stream, record);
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
