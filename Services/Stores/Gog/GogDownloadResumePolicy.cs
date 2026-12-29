using System;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogDownloadIdentity(int Version, string RequestKey, string ResponseKey, string ETag, long? TotalSize,
    LinuxFileSystemHelper.EntryIdentity PartEntry, long PartLength, string PartSha256);

internal readonly record struct GogDownloadStart(long Offset, EntityTagHeaderValue? IfRange);

internal enum GogDownloadResponseKind { Rejected, Retry, Full, Append }

internal readonly record struct GogDownloadResponse(
    GogDownloadResponseKind Kind, long? ResponseLength = null, long? RequiredLength = null);

internal static class GogDownloadResumePolicy
{
    // The original request identifies the candidate prefix. Its bytes still need verification.
    internal static (EntityTagHeaderValue Validator, string PartSha256)? MatchPrefix(GogDownloadIdentity? saved, string requestKey,
        LinuxFileSystemHelper.EntryIdentity entry, long length) =>
        saved is { Version: 1 } && saved.RequestKey == requestKey && saved.PartEntry == entry &&
        saved.PartLength == length && EntityTagHeaderValue.TryParse(saved.ETag, out var tag) &&
        IsStrongETag(tag) && (saved.TotalSize == null || length < saved.TotalSize)
            ? (tag, saved.PartSha256) : null;

    internal static bool IsStrongETag(EntityTagHeaderValue tag) => !tag.IsWeak && tag.Tag != "*";

    internal static GogDownloadStart SelectStart(long length, long? expectedSize, bool hasProviderMd5,
        EntityTagHeaderValue? verifiedValidator)
    {
        if (length <= 0 || length >= expectedSize || !hasProviderMd5 && verifiedValidator == null)
            return default;
        return new(length, hasProviderMd5 ? null : verifiedValidator);
    }

    internal static bool RetryWithoutRange(HttpStatusCode status, long offset, int attempt) =>
        offset > 0 && status == HttpStatusCode.RequestedRangeNotSatisfiable && attempt == 0;

    internal static GogDownloadResponse ClassifyInstallerResponse(HttpStatusCode status, HttpContentHeaders headers,
        long offset, long? expectedSize, bool hasProviderMd5, string responseKey, EntityTagHeaderValue? validator,
        GogDownloadIdentity? saved, int attempt)
    {
        var rejected = new GogDownloadResponse(attempt == 0
            ? GogDownloadResponseKind.Retry : GogDownloadResponseKind.Rejected);
        if (!headers.ContentEncoding.All(encoding =>
                string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase)))
            return rejected;

        var responseLength = headers.ContentLength;
        var range = headers.ContentRange;
        if (status == HttpStatusCode.OK && range == null &&
            (!expectedSize.HasValue || !responseLength.HasValue || responseLength == expectedSize))
            return new(GogDownloadResponseKind.Full, responseLength, responseLength ?? expectedSize);

        if (status != HttpStatusCode.PartialContent || offset <= 0 ||
            !IsCompleteRange(range, offset, expectedSize, responseLength))
            return rejected;

        // A redirect may have changed the final resource even for an identical request.
        var total = range?.Length;
        if (!hasProviderMd5 &&
            (saved == null || saved.ResponseKey != responseKey ||
             validator is not { IsWeak: false } || validator.Tag != saved.ETag ||
             (saved.TotalSize.HasValue && total != saved.TotalSize)))
            return rejected;

        return new(GogDownloadResponseKind.Append, responseLength, total);
    }

    private static bool IsCompleteRange(ContentRangeHeaderValue? range, long offset, long? expected, long? length) =>
        range is { From: long start, To: long end, Length: long total } &&
        string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) &&
        start == offset && start >= 0 && start <= end && total > 0 && end == total - 1 &&
        (!expected.HasValue || expected == total) && (!length.HasValue || length == total - start);
}
