using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveUpdateStatus
{
    Unchecked, Current, UpdateAvailable, Historical, NoInstallerProven, OfferWithoutReceipt, Unverifiable,
    PossibleChange, Ambiguous, NotOffered, NotInAccount, NotRegistered, MetadataError, Stale
}

internal enum GogArchiveComparisonStatus { Complete, Partial, SignInRequired, AccessDenied, RateLimited, AccountChanged, ArchiveChanged, Unavailable }
internal enum GogArchivePlanKind { ReplaceDifferentPackage, ArchiveCurrentOffer }

internal sealed record GogArchiveOfferPart(string Name, long Size, string Md5);
internal sealed record GogArchiveOffer(GogInstallPlatform Platform, string Language, string? GroupId,
    string VersionLabel, ImmutableArray<GogArchiveOfferPart> Files);
internal sealed record GogArchiveUpdatePlan(string ArchiveId, string ProductId, string? BaseProductId,
    string? RelativeDirectory, GogArchiveOffer Offer, ImmutableArray<string> GenerationIds, GogArchivePlanKind Kind);

internal sealed record GogArchiveVariantComparison(string ProductId, GogInstallPlatform? Platform, string? Language,
    GogArchiveUpdateStatus Status, string? CurrentVersion = null, GogArchiveUpdatePlan? Plan = null)
{
    internal GogArchiveOffer? ObservedOffer { get; init; }
    internal string? MatchingGeneration { get; init; }
    internal DateTimeOffset? CheckedAt { get; init; }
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
}
