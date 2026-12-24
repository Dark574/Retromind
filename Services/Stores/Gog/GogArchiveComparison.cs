using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveUpdateStatus
{
    Unchecked, Current, UpdateAvailable, Historical, NoInstallerProven, OfferWithoutReceipt, Unverifiable,
    PossibleChange, Ambiguous, NotOffered, NotInAccount, NotRegistered, MetadataError, Stale
}

internal enum GogArchiveComparisonStatus { Complete, Partial, SignInRequired, AccessDenied, RateLimited, AccountChanged, ArchiveChanged, Unavailable }
internal enum GogArchivePlanKind { ReplaceDifferentPackage, ArchiveCurrentOffer, RestrictedArchiveOffer }

internal enum GogArchiveCheckIssue
{
    MissingReceipt, NoMatchingOffer, NotOwned, AmbiguousVariant, UnconfirmedRelationship, ConflictingEvidence,
    PublicationPending, IncompleteMetadata, InvalidMetadata, Network, Timeout, SignInRequired, AccessDenied,
    RateLimited, HttpError, Unknown, MissingInstallerLink, MissingChecksumLink, IncompleteChecksum,
    ChecksumDocumentEmpty, ChecksumDocumentInvalid, ChecksumUnavailable, ChecksumSizeMissing, ChecksumSizeInvalid,
    ChecksumDigestMissing, ChecksumDigestInvalid, ChecksumFormatUnsupported, ChecksumMetadataTooLarge,
    ChecksumMetadataIncomplete, ChecksumLinkInvalid
}

internal enum GogArchiveCheckField { ChecksumLink, Document, Root, ContentType, ContentLength, ResponseHeaders, TotalSize, Md5, Available, FileList }
internal enum GogChecksumResponseFormat { Xml, BinaryOctetStream, ApplicationOctetStream, Other, Missing }

// Persist only the classified cause and request stage. Exception messages, response bodies,
// URLs and credentials must never become part of a stored comparison.
internal sealed record GogArchiveCheckProblem(GogArchiveCheckIssue Issue, GogArchiveApiEndpoint? Endpoint = null,
    int? HttpStatus = null, GogArchiveCheckField? Field = null, long? ExpectedBytes = null, long? ObservedBytes = null,
    GogChecksumResponseFormat? ResponseFormat = null)
{
    internal bool IsSkipped => Issue == GogArchiveCheckIssue.PublicationPending;
    internal bool IsFailure => Issue is GogArchiveCheckIssue.IncompleteMetadata or GogArchiveCheckIssue.InvalidMetadata or
        GogArchiveCheckIssue.Network or GogArchiveCheckIssue.Timeout or GogArchiveCheckIssue.SignInRequired or
        GogArchiveCheckIssue.AccessDenied or GogArchiveCheckIssue.RateLimited or GogArchiveCheckIssue.HttpError or GogArchiveCheckIssue.Unknown or
        GogArchiveCheckIssue.MissingInstallerLink or GogArchiveCheckIssue.MissingChecksumLink or GogArchiveCheckIssue.IncompleteChecksum or
        GogArchiveCheckIssue.ChecksumDocumentEmpty or GogArchiveCheckIssue.ChecksumDocumentInvalid or GogArchiveCheckIssue.ChecksumUnavailable or
        GogArchiveCheckIssue.ChecksumSizeMissing or GogArchiveCheckIssue.ChecksumSizeInvalid or GogArchiveCheckIssue.ChecksumDigestMissing or
        GogArchiveCheckIssue.ChecksumDigestInvalid or GogArchiveCheckIssue.ChecksumFormatUnsupported or GogArchiveCheckIssue.ChecksumMetadataTooLarge or
        GogArchiveCheckIssue.ChecksumMetadataIncomplete or GogArchiveCheckIssue.ChecksumLinkInvalid;

    // Only explicit absence, never an invalid or conflicting checksum or a temporary network failure.
    internal bool AllowsRestrictedDownload => Issue is GogArchiveCheckIssue.MissingChecksumLink or GogArchiveCheckIssue.ChecksumUnavailable or GogArchiveCheckIssue.ChecksumDigestMissing ||
        Issue == GogArchiveCheckIssue.ChecksumDocumentEmpty && HttpStatus == 204 ||
        Issue == GogArchiveCheckIssue.HttpError && Endpoint == GogArchiveApiEndpoint.Checksum && HttpStatus is 404 or 410;

    internal static GogArchiveCheckProblem FromException(Exception error, GogArchiveApiEndpoint? endpoint = null) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => new(GogArchiveCheckIssue.SignInRequired, endpoint, 401),
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => new(GogArchiveCheckIssue.AccessDenied, endpoint, 403),
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => new(GogArchiveCheckIssue.RateLimited, endpoint, 429),
        HttpRequestException { StatusCode: { } status } => new(GogArchiveCheckIssue.HttpError, endpoint, (int)status),
        TimeoutException or OperationCanceledException => new(GogArchiveCheckIssue.Timeout, endpoint),
        HttpRequestException => new(GogArchiveCheckIssue.Network, endpoint),
        JsonException or InvalidDataException or System.Xml.XmlException => new(GogArchiveCheckIssue.InvalidMetadata, endpoint),
        IOException => new(GogArchiveCheckIssue.Network, endpoint),
        _ => new(GogArchiveCheckIssue.Unknown, endpoint)
    };

    internal static GogArchiveCheckProblem? Legacy(GogArchiveUpdateStatus status, bool hasReceipt) => status switch
    {
        GogArchiveUpdateStatus.Current or GogArchiveUpdateStatus.UpdateAvailable or GogArchiveUpdateStatus.Unchecked => null,
        GogArchiveUpdateStatus.NoInstallerProven or GogArchiveUpdateStatus.OfferWithoutReceipt => new(GogArchiveCheckIssue.MissingReceipt),
        GogArchiveUpdateStatus.NotOffered => new(hasReceipt ? GogArchiveCheckIssue.NoMatchingOffer : GogArchiveCheckIssue.MissingReceipt),
        GogArchiveUpdateStatus.NotInAccount => new(GogArchiveCheckIssue.NotOwned),
        GogArchiveUpdateStatus.Ambiguous => new(GogArchiveCheckIssue.AmbiguousVariant),
        GogArchiveUpdateStatus.Unverifiable when !hasReceipt => new(GogArchiveCheckIssue.MissingReceipt),
        GogArchiveUpdateStatus.Unverifiable or GogArchiveUpdateStatus.MetadataError or GogArchiveUpdateStatus.PossibleChange => new(GogArchiveCheckIssue.Unknown),
        _ => null
    };
}

internal sealed record GogArchiveOfferPart(string Name, long Size, string? Md5);
internal sealed record GogArchiveOffer(GogInstallPlatform Platform, string Language, string? GroupId,
    string VersionLabel, ImmutableArray<GogArchiveOfferPart> Files);
internal sealed record GogArchiveUpdatePlan(string ArchiveId, string ProductId, string? BaseProductId,
    string? RelativeDirectory, GogArchiveOffer Offer, ImmutableArray<string> GenerationIds, GogArchivePlanKind Kind,
    GogArchivePredecessor? Predecessor = null);

internal sealed record GogArchiveVariantComparison(string ProductId, GogInstallPlatform? Platform, string? Language,
    GogArchiveUpdateStatus Status, string? CurrentVersion = null, GogArchiveUpdatePlan? Plan = null)
{
    internal GogArchiveOffer? ObservedOffer { get; init; }
    internal string? MatchingGeneration { get; init; }
    internal DateTimeOffset? CheckedAt { get; init; }
    internal GogArchiveCheckProblem? Problem { get; init; }
}
internal sealed record GogArchiveComparisonMetrics(int LibraryRequests, int OwnershipRequests, int ProductRequests,
    int DownlinkRequests, int ChecksumRequests, TimeSpan Elapsed)
{
    internal int Requests => LibraryRequests + OwnershipRequests + ProductRequests + DownlinkRequests + ChecksumRequests;
}
internal sealed record GogArchiveComparisonProgress(int ProductsCompared, int ProductsToCompare, int Requests, string? ProductTitle = null);
internal sealed record GogArchiveComparison(GogArchiveComparisonStatus Status, object AccountGeneration,
    IReadOnlyList<GogArchiveProduct> AccountProducts, IReadOnlyList<GogArchiveVariantComparison> Variants,
    GogArchiveComparisonMetrics Metrics, DateTimeOffset? RetryAt = null)
{
    internal IReadOnlyList<GogArchiveVariantComparison>? ObservedVariants { get; init; }
    internal GogArchiveCheckProblem? Problem { get; init; }
}
