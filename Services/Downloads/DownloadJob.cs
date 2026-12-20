using System;
using System.Threading;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;

namespace Retromind.Services.Downloads;

internal enum DownloadStore { Gog, Epic, Itch, Local }
internal enum DownloadKind { Update, OfflineInstaller, Installation }
internal enum GogArchiveRetryStatus { None, Confirmed, StagingProtected }
internal enum DownloadState
{
    Queued, WaitingForWindow, WaitingForSpace, WaitingForGame, Downloading, Paused,
    InstallationPending, Installing, Completed, Failed, Cancelled, RepairRequired
}

internal enum DownloadReason
{
    None, DownloadSpace, InstallationSpace, GameActive, SignIn, GameUnavailable,
    UnsafeDirectory, InstallerUnavailable, ManualGogInstallation, EpicCombinedUpdate,
    Excluded,
    InstallInterrupted, OperationFailed, SavePending, ArchiveUnavailable, GogPayloadChanged,
    GogInstallerLinkRejected, GogNetworkInactivity, GogChecksumUnavailable, GogChecksumInvalid,
    NetworkFailure, ArchiveVolumeMissing, ArchiveVolumeDifferent, ArchiveVolumeUnverified, ArchiveTransferFailed, ArchiveSpace, ProviderCheckFailed,
    UpdatePendingAfterRepair, SharedInstallDirectory, ArchiveTargetChanged, GogOfferChanged, GogRateLimited,
    ArchiveAssignmentRequired, ArchiveBusy, ItchAccountChanged, ItchDownloadDenied, ItchTargetUnavailable, ItchInvalidPackage,
    ItchRunnerUnavailable, ItchLaunchChoice, ItchLocalSourceUnavailable, ItchLocalSourceChanged,
    ItchExternalUnsafeAddress, ItchExternalBrowserRequired, ItchExternalUnsupportedArchive,
    ItchReplacementConflict, ItchTreeUnsupported, ItchTreeChanged, ItchLaunchChanged, ItchCommitPending, ItchSharedDirectory,
    ItchArchiveMissing, ItchArchiveChanged, ItchArchiveSpace, ItchArchiveBusy, ItchArchiveAssociationConflict,
    GogArchiveDurabilityUnconfirmed, GogArchiveStagingProtected, GogArchiveReadOnly, GogArchiveIoError,
    GogPreparedSourceUnavailable, GogPreparedScopeChanged, GogPreparationRequired,
    GogDlcInstallerUnavailable, GogPreparationCapacity, GogInstallationPartial,
    GogInstallationLimited, GogInstallationUncertain, GogDependencyBlocked, GogRecoveryConflict, GogRecoveredSourceReady,
    LocalSourceUnavailable, LocalSourceChanged, LocalInstallationUncertain, LocalChooseStartFile, LocalTargetChanged, LocalAdditionalFailed, LocalAdditionalStartMissing
}

internal sealed record DownloadJob(
    Guid Id, string ItemId, DownloadStore Store, DownloadKind Kind, string Revision,
    bool Automatic, bool OverrideWindow, bool InstallRequested, DownloadState State,
    DownloadReason Reason = DownloadReason.None, bool PayloadReady = false, string? Platform = null,
    bool RepairRequested = false, string? StoreGameId = null, string? PayloadRevision = null,
    StoreInstallationReceipt? PendingInstallation = null, GogArchiveTarget? ArchiveTarget = null,
    GogArchiveDownload? ArchiveDownload = null, DateTimeOffset? RetryAt = null,
    string? PublishedArchiveGeneration = null, Guid? ArchiveInstallConsent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ArchiveInstallApplied = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogOriginalScope? OriginalScope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AwaitingFirstStart = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogPreparedOriginalInstall? PreparedOriginals = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CombinedInstallation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogPreparedDlcApprovals? PreparedDlcs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InstalledArchiveGeneration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchDownloadPlan? Itch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ItchCommitStarted = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ArchiveFirstStartConsent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool GogArchivePendingAfterInstall = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool GogStagingCleanupProtected = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int GogRecoveryAttempt = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] GogArchiveRetryStatus GogArchiveRetry = GogArchiveRetryStatus.None,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] GogStagingProtection GogStagingProtection = GogStagingProtection.None,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ArchiveImportedCleanupConsent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogPreparedInstallPlan? GogPlan = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LocalArchiveInstallPlan? LocalArchive = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ArchiveInstallAbandoned = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PublicationBased = false)
{
    internal bool HasUnconfirmedGogInstallation => GogPlan?.HasPendingSave == true || PendingInstallation != null && Store == DownloadStore.Gog;

    internal bool KeepsPreparedGogSources => GogPlan != null && (HasUnconfirmedGogInstallation || State != DownloadState.Cancelled &&
        (State != DownloadState.Completed || Reason == DownloadReason.SavePending));

    internal bool CanRetryGogArchive => this is
    {
        Store: DownloadStore.Gog, State: DownloadState.Completed, Reason: DownloadReason.None,
        GogArchivePendingAfterInstall: true, PendingInstallation: null,
        ArchiveTarget.IsConfirmed: true, StoreGameId: not null, Platform: "windows" or "linux",
        Revision.Length: 64, PayloadRevision.Length: 64, ArchiveDownload: null
    };

    // Legacy approvals describe a discontinued installation lifecycle. Retain the
    // actual prepared sources and installation/staging checkpoints, but never
    // turn those approvals into authorization for a new publication.
    internal DownloadJob WithoutHistoricalAuthorization()
    {
        if (Store != DownloadStore.Gog || PublicationBased)
            return this;
        return this with
        {
            PublicationBased = true,
            ArchiveDownload = ArchiveDownload?.WithoutHistoricalAuthorization(),
            ArchiveInstallConsent = null,
            ArchiveImportedCleanupConsent = null,
            ArchiveInstallApplied = false,
            OriginalScope = null,
            AwaitingFirstStart = false,
            PreparedOriginals = null,
            CombinedInstallation = null,
            PreparedDlcs = null,
            ArchiveFirstStartConsent = null,
            ArchiveInstallAbandoned = false,
            PublishedArchiveGeneration = ArchiveDownload != null ? PublishedArchiveGeneration : null
        };
    }

    internal GogArchiveInstallAuthorization? ArchiveInstallAuthorization =>
        PublicationBased && ArchiveInstallConsent is { } consent && ArchiveTarget is { IsConfirmed: true } target
            ? new(Id, target, consent, ImportedCleanupConsent: ArchiveImportedCleanupConsent, PublicationBased: true) : null;

    internal bool HasPreparedOriginalCompletion => PreparedOriginals?.Applied is { IsValid: true } proof && proof.Revision == Revision &&
        State == DownloadState.Completed && Reason == DownloadReason.None && PendingInstallation == null;

    internal bool HasUnconfirmedItchInstallation =>
        this is { Store: DownloadStore.Itch, State: DownloadState.Completed, Reason: DownloadReason.SavePending };

    internal bool HasItchStagingCleanup => Store == DownloadStore.Itch && Itch != null &&
        (State == DownloadState.Cancelled || this is { State: DownloadState.Completed, Reason: DownloadReason.None,
            PendingInstallation: null } && ItchPackageTransfer.IsValidHash(Revision));

    internal bool HasArchiveAbandonment => this is
    {
        PublicationBased: false, ArchiveInstallAbandoned: true, Store: DownloadStore.Gog, State: DownloadState.Cancelled,
        ArchiveInstallConsent: not null, ArchiveTarget.IsConfirmed: true, Revision.Length: 64,
        PayloadRevision.Length: 64, StoreGameId: not null, Platform: "windows" or "linux",
        ArchiveInstallApplied: false, GogPlan: null, PendingInstallation: null
    };

    internal bool HasCleanupCompletion => CanRetryGogArchive || HasArchiveAbandonment ||
        !PublicationBased && State == DownloadState.Completed && Reason == DownloadReason.None && PublishedArchiveGeneration != null &&
        (ArchiveDownload?.CleanupConsent != null || ArchiveInstallConsent != null && OriginalScope != null) ||
        HasArchiveInstallCompletion || HasPreparedOriginalCompletion;

    internal bool HasArchiveInstallCompletion => (!PublicationBased || GogArchivePendingAfterInstall) && this is
    {
        Store: DownloadStore.Gog, State: DownloadState.Completed, Reason: DownloadReason.None,
        ArchiveInstallApplied: true, ArchiveDownload: null, ArchiveInstallConsent: not null,
        PendingInstallation: null, StoreGameId: not null, Platform: "windows" or "linux", Revision.Length: 64
    };
}

internal readonly record struct DownloadProgress(long Bytes, long? Total, double? BytesPerSecond = null, double? Fraction = null,
    string? GogComponent = null);
internal readonly record struct DownloadOutcome(DownloadState State, DownloadReason Reason = DownloadReason.None,
    bool PayloadReady = false, string? PayloadRevision = null, bool RedownloadRequired = false,
    string? ResolvedRevision = null, bool PayloadUnavailable = false, InstalledGameVersion? Installation = null,
    DateTimeOffset? RetryAt = null, string? PublishedArchiveGeneration = null, bool? GogArchivePendingAfterInstall = null,
    bool? GogStagingCleanupProtected = null, int? GogRecoveryAttempt = null, GogQueuedStagingRelease? GogStagingRelease = null,
    GogPreparedInstallPlan? GogPlan = null, string? GogProduct = null, string? GogPlatform = null);

// A confirmed base-game installation, including manual update/reinstall/repair flows.
// PreviousPlatform identifies the platform of queue entries that inherit it from the item.
internal sealed record InstalledGameVersion(string ItemId, DownloadStore Store, string StoreGameId,
    string Revision, string Platform, string? PreviousPlatform = null, bool CompletesUnversionedUpdates = true,
    bool ConfirmsRepair = false, bool CanMatchUpdateRevision = true, StoreInstallationReceipt? Receipt = null,
    Guid? PreparedOriginalOperation = null, string? ArchiveGeneration = null);
internal enum DownloadAction { Start, Pause, Resume, Cancel, Retry, Earlier, Later, Install, Repair, Remove, DiscardRepair }

internal sealed record DownloadExecution(
    DownloadJob Job, DownloadSettings Settings, bool MayInstall,
    Action<DownloadProgress> Progress, Func<bool> BeginInstallation, bool QueueManagesGogStaging = false,
    Func<GogPreparedInstallPlan, bool>? BeginPreparedGogInstallation = null, Func<bool>? MarkPreparedGogStarted = null,
    Func<GogPreparedInstallPlan, bool>? CheckpointGogPlan = null,
    GogComponentCheckpoint? CheckpointGogComponent = null,
    Func<bool, bool, bool>? ConfirmGogInstallMode = null,
    Func<GogQueuedStagingRelease, bool>? CheckpointGogStaging = null);

internal delegate bool GogComponentCheckpoint(string product, GogInstallComponentState state,
    StoreInstallationReceipt? receipt = null, GogQueuedStagingRelease? release = null,
    GogInstallProblem problem = GogInstallProblem.None, GogComponentAttempt? attempt = null);

internal sealed record GogComponentAttempt(string Operation, string? Destination = null, string? Previous = null);

internal delegate Task<DownloadOutcome> ExecuteDownloadAsync(DownloadExecution execution, CancellationToken token);
