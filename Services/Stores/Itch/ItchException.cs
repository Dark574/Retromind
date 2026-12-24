using System;

namespace Retromind.Services.Stores.Itch;

internal enum ItchFailure
{
    Unavailable,
    Storage,
    Process,
    Authorization,
    SignedOut,
    AlreadySignedIn,
    ApiKeyRejected,
    InvalidCredentials,
    Forbidden,
    CollectionsDenied,
    Offline,
    RateLimited,
    NotFound,
    Catalog,
    AccountChanged,
    DownloadDenied,
    TargetUnavailable,
    InsufficientSpace,
    InsufficientDownloadSpace,
    InvalidPackage,
    TargetOccupied,
    ItchTreeUnsupported,
    ItchTreeChanged,
    ItchLaunchChanged,
    ItchCommitPending,
    ItchGameActive,
    LocalSourceUnavailable,
    LocalSourceChanged,
    ExternalUnsafeAddress,
    ExternalBrowserRequired,
    ArchiveMissing,
    ArchiveChanged,
    ArchiveSpace,
    ArchiveBusy,
    ExternalUnsupportedArchive,
    ArchiveAssociationConflict,
    ArchiveCapacity,
    NoStartTarget
}

// RPC errors, URLs and HTTP response bodies can contain credentials. Keep this boundary opaque.
internal sealed class ItchException(ItchFailure failure, DateTimeOffset? retryAt = null) : Exception($"itch.io operation failed ({failure}).")
{
    internal ItchFailure Failure { get; } = failure;
    internal DateTimeOffset? RetryAt { get; } = retryAt;
}
