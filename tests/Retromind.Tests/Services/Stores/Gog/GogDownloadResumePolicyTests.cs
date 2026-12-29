using System.Net;
using System.Net.Http.Headers;
using Retromind.Helpers;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogDownloadResumePolicyTests
{
    private static readonly LinuxFileSystemHelper.EntryIdentity Entry = new(1, 2, 3, 4, 0x8000);
    private static readonly GogDownloadIdentity Saved = new(1, "request", "final", "\"A\"", 10, Entry, 4, "digest");

    [Theory]
    [InlineData("missing")]
    [InlineData("version")]
    [InlineData("request")]
    [InlineData("file")]
    [InlineData("length")]
    [InlineData("weak")]
    [InlineData("wildcard")]
    [InlineData("malformed")]
    [InlineData("complete")]
    [InlineData("oversize")]
    public void MismatchedCheckpointDoesNotQualifyForPrefixVerification(string scenario)
    {
        var saved = scenario switch
        {
            "missing" => null,
            "version" => Saved with { Version = 2 },
            "request" => Saved with { RequestKey = "other" },
            "file" => Saved with { PartEntry = Entry with { Inode = 5 } },
            "length" => Saved with { PartLength = 3 },
            "weak" => Saved with { ETag = "W/\"A\"" },
            "wildcard" => Saved with { ETag = "*" },
            "malformed" => Saved with { ETag = "A" },
            "complete" => Saved with { TotalSize = 4 },
            "oversize" => Saved with { TotalSize = 3 },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        Assert.Null(GogDownloadResumePolicy.MatchPrefix(saved, "request", Entry, 4));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(10L)]
    public void CheckpointNeedsVerifiedContentBeforeIfRange(long? total)
    {
        var candidate = GogDownloadResumePolicy.MatchPrefix(Saved with { TotalSize = total }, "request", Entry, 4);
        Assert.NotNull(candidate);
        Assert.Equal("digest", candidate.Value.PartSha256);
        Assert.Equal(default, GogDownloadResumePolicy.SelectStart(4, total, false, null));
        var start = GogDownloadResumePolicy.SelectStart(4, total, false, candidate.Value.Validator);
        Assert.Equal(4, start.Offset);
        Assert.Equal(Saved.ETag, start.IfRange?.Tag);
    }

    [Theory]
    [InlineData(0L, 10L, 0L)]
    [InlineData(4L, 10L, 4L)]
    [InlineData(4L, null, 4L)]
    [InlineData(10L, 10L, 0L)]
    [InlineData(11L, 10L, 0L)]
    public void ProviderChecksumAllowsOnlyIncompleteRangesWithoutIfRange(long length, long? expected, long offset)
    {
        var start = GogDownloadResumePolicy.SelectStart(length, expected, true, null);
        Assert.Equal(offset, start.Offset);
        Assert.Null(start.IfRange);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(10L)]
    [InlineData(11L)]
    public void VerifiedPrefixCannotOverrideSizeBoundary(long length)
    {
        Assert.Equal(default, GogDownloadResumePolicy.SelectStart(length, 10, false, new(Saved.ETag)));
    }

    [Theory]
    [InlineData(null, 10L, 10L)]
    [InlineData(10L, null, 10L)]
    [InlineData(null, null, null)]
    public void FullResponseCanReplaceAPartialTransfer(long? length, long? expected, long? required)
    {
        using var content = new ByteArrayContent([]);
        content.Headers.ContentLength = length;
        content.Headers.ContentEncoding.Add("Identity");
        var result = GogDownloadResumePolicy.ClassifyInstallerResponse(HttpStatusCode.OK, content.Headers,
            4, expected, false, "other", null, Saved, 0);
        Assert.Equal(new GogDownloadResponse(GogDownloadResponseKind.Full, length, required), result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bytes */10")]
    [InlineData("bytes 4-9/*")]
    [InlineData("bytes 3-9/10")]
    [InlineData("bytes 4-8/10")]
    [InlineData("bytes 4-10/11")]
    [InlineData("items 4-9/10")]
    public void IncompleteOrConflictingRangesNeverAppendEvenWithChecksum(string? range)
    {
        using var content = new ByteArrayContent([]);
        content.Headers.ContentLength = null;
        content.Headers.ContentRange = range == null ? null : ContentRangeHeaderValue.Parse(range);
        var result = GogDownloadResumePolicy.ClassifyInstallerResponse(HttpStatusCode.PartialContent, content.Headers,
            4, 10, true, "final", null, null, 0);
        Assert.Equal(GogDownloadResponseKind.Retry, result.Kind);
    }

    [Theory]
    [InlineData("final", "\"A\"", null, true)]
    [InlineData("final", "\"A\"", 10L, true)]
    [InlineData("final", "\"A\"", 11L, false)]
    [InlineData("request", "\"A\"", 10L, false)]
    [InlineData("other", "\"A\"", 10L, false)]
    [InlineData("final", null, 10L, false)]
    [InlineData("final", "W/\"A\"", 10L, false)]
    [InlineData("final", "\"B\"", 10L, false)]
    public void PartialResponseBindsTheFinalResourceAndLearnsAnUnknownTotal(
        string key, string? tag, long? savedTotal, bool append)
    {
        using var content = new ByteArrayContent([]);
        content.Headers.ContentLength = 6;
        content.Headers.ContentRange = new(4, 9, 10);
        var result = GogDownloadResumePolicy.ClassifyInstallerResponse(HttpStatusCode.PartialContent, content.Headers,
            4, null, false, key, tag == null ? null : EntityTagHeaderValue.Parse(tag), Saved with { TotalSize = savedTotal }, 0);
        Assert.Equal(append ? GogDownloadResponseKind.Append : GogDownloadResponseKind.Retry, result.Kind);
        if (append)
            Assert.Equal(10, result.RequiredLength);
    }

    [Fact]
    public void OnlyProviderChecksumsAllowAppendWithoutResponseIdentity()
    {
        using var content = new ByteArrayContent([]);
        content.Headers.ContentLength = null;
        content.Headers.ContentRange = new(4, 9, 10);
        GogDownloadResponse Evaluate(bool md5) => GogDownloadResumePolicy.ClassifyInstallerResponse(
            HttpStatusCode.PartialContent, content.Headers, 4, null, md5, "final", null, null, 0);
        Assert.Equal(GogDownloadResponseKind.Retry, Evaluate(false).Kind);
        Assert.Equal(new GogDownloadResponse(GogDownloadResponseKind.Append, null, 10), Evaluate(true));
    }

    [Theory]
    [InlineData(200, 0, 9, false, false)]
    [InlineData(200, 0, 10, true, false)]
    [InlineData(200, 0, 10, false, true)]
    [InlineData(206, 0, 6, true, false)]
    [InlineData(206, 4, 5, true, false)]
    [InlineData(206, 4, 6, true, true)]
    public void InconsistentSuccessCanRetryOnlyOnce(int status, int offset, int length, bool range, bool encoded)
    {
        using var content = new ByteArrayContent([]);
        content.Headers.ContentLength = length;
        if (range)
            content.Headers.ContentRange = new(4, 9, 10);
        if (encoded)
            content.Headers.ContentEncoding.Add("gzip");
        GogDownloadResponse Evaluate(int attempt) => GogDownloadResumePolicy.ClassifyInstallerResponse(
            (HttpStatusCode)status, content.Headers, offset, 10, true, "final", null, null, attempt);
        Assert.Equal(GogDownloadResponseKind.Retry, Evaluate(0).Kind);
        Assert.Equal(GogDownloadResponseKind.Rejected, Evaluate(1).Kind);
    }

    [Fact]
    public void OnlyTheFirstRangeRequestCanRecoverFrom416()
    {
        const HttpStatusCode refused = HttpStatusCode.RequestedRangeNotSatisfiable;
        Assert.True(GogDownloadResumePolicy.RetryWithoutRange(refused, 4, 0));
        Assert.False(GogDownloadResumePolicy.RetryWithoutRange(refused, 4, 1));
        Assert.False(GogDownloadResumePolicy.RetryWithoutRange(refused, 0, 0));
        Assert.False(GogDownloadResumePolicy.RetryWithoutRange(HttpStatusCode.Forbidden, 4, 0));
    }
}
