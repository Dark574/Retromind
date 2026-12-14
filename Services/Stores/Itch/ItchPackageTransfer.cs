using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchLocalPackage(long Length, string Sha256);

internal sealed class ItchPackageTransfer(HttpClient client, Uri api)
{
    internal const long MaxPackageBytes = 128L * 1024 * 1024 * 1024;
    private const int ProbeBytes = 16 * 1024;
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

    private sealed record PartialIdentity(string Resource, string Validator, long Length);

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
        CancellationToken ct)
    {
        var path = Path.Combine(workspace.Path, "package");
        var identityPath = Path.Combine(workspace.Path, "partial.json");
        try
        {
            using var initial = await OpenAsync(ArtifactAddress(plan.UploadId, plan.BuildId, downloadKey), credential, null, null, ct)
                .ConfigureAwait(false);
            if (initial.StatusCode != HttpStatusCode.OK || initial.Content.Headers.ContentRange != null ||
                HasNonIdentityEncoding(initial.Content.Headers))
                throw new ItchException(ItchFailure.InvalidPackage);

            var expected = initial.Content.Headers.ContentLength;
            if (expected is <= 0 or > MaxPackageBytes)
                throw new ItchException(ItchFailure.InvalidPackage);

            var observed = GetIdentity(initial, expected);
            var prior = ReadRecord<PartialIdentity>(workspace, identityPath);
            var priorFile = StoreDirectoryDeletionHelper.ReadRegularChild(workspace, path, singleLink: true);
            using var file = LinuxFileSystemHelper.OpenRegularFile(path,
                priorFile == null ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite, priorFile);

            long offset = 0;
            HttpResponseMessage? partial = null;
            if (observed != null && observed == prior && file.Length > 0 && file.Length <= observed.Length)
            {
                offset = file.Length;
                if (offset < observed.Length)
                {
                    var tag = initial.Headers.ETag!;
                    partial = await OpenAsync(initial.RequestMessage!.RequestUri!, credential, new RangeHeaderValue(offset, null), tag, ct)
                        .ConfigureAwait(false);
                    if (!IsValidRange(partial, observed, offset))
                    {
                        partial.Dispose();
                        partial = null;
                        offset = 0;
                    }
                }
            }

            try
            {
                if (offset == 0)
                {
                    // Retire the bytes before publishing the identity of a new representation.
                    file.SetLength(0);
                    file.Flush(flushToDisk: true);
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
                        throw new ItchException(ItchFailure.InsufficientSpace);
                    file.Position = offset;
                    var limit = expected ?? Math.Min(MaxPackageBytes, available - StoreDiskSpaceHelper.FreeSpaceReserveBytes);
                    await CopyAsync(partial ?? initial, file, offset, expected, limit, bytesPerSecond, progress, ct).ConfigureAwait(false);
                }

                if (file.Length <= 0 || expected != null && file.Length != expected)
                    throw new ItchException(ItchFailure.InvalidPackage);
                file.Flush(flushToDisk: true);
                file.Position = 0;
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
                var package = new ItchLocalPackage(file.Length, hash);
                WriteRecord(workspace, Path.Combine(workspace.Path, "package.json"), package);
                DeleteRecord(workspace, identityPath);
                return package;
            }
            finally
            {
                partial?.Dispose();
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
            if (Uri.Compare(address, api, UriComponents.SchemeAndServer, UriFormat.Unescaped,
                    StringComparison.OrdinalIgnoreCase) == 0)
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

    private static PartialIdentity? GetIdentity(HttpResponseMessage response, long? length)
    {
        return response.Headers.ETag is { IsWeak: false, Tag: not "*" } etag && length is > 0 &&
               response.RequestMessage?.RequestUri is { } uri
            ? new PartialIdentity(StoreInstallationReceipt.Hash(uri.AbsoluteUri),
                StoreInstallationReceipt.Hash(etag.ToString()), length.Value)
            : null;
    }

    private static bool IsValidRange(HttpResponseMessage response, PartialIdentity identity, long start)
    {
        var headers = response.Content.Headers;
        return response.StatusCode == HttpStatusCode.PartialContent && !HasNonIdentityEncoding(headers) &&
               headers.ContentRange is { Unit: "bytes" } range && range.From == start && range.To == identity.Length - 1 &&
               range.Length == identity.Length && headers.ContentLength == identity.Length - start &&
               GetIdentity(response, range.Length) == identity;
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
                        ? ItchFailure.InsufficientSpace : ItchFailure.InvalidPackage);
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
