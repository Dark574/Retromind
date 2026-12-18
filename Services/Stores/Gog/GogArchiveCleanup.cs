using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Retromind.Helpers;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveCleanupStatus
{
    Pending, Passed, Protected, MissingReplacement, FileChanged, InUse, MetadataProblem, VolumeUnavailable
}

internal enum GogArchiveCleanupReason
{
    None, NoReplacement, InsufficientEvidence, RestoredReceipt, RetentionDisabled, NoCurrentConsent,
    AdoptedConsentRequired, SharedFiles, InvalidRelationship, ArchiveChanged, LeaseMissing, IgnoredFiles, AwaitingInstallation,
    UncertainOutcome, ReplacementInUse, OriginalDecisionProtected, RecordedOfferMatch
}

internal enum GogArchiveCleanupCheckIssue
{
    None, DirectoryMissing, DirectoryChanged, PartMissing, FileIdentityChanged,
    ModeChanged, HistoricalModeMissing, StampChanged, DigestMismatch, Unreadable, MediumUnconfirmed
}

internal sealed record GogArchiveCleanupRow(GogArchivePackageReceipt Previous, GogArchivePackageReceipt? Replacement,
    GogArchiveCleanupStatus Status, GogArchiveCleanupReason Reason, long DocumentedBytes, bool CanCheck = false,
    long CheckedBytes = 0)
{
    internal IReadOnlyDictionary<string, GogCleanupPartPresence>? Presence { get; init; }
    internal GogArchiveCleanupCheckIssue CheckIssue { get; init; }
    internal string? CheckPath { get; init; }
    internal GogArchivePackageReceipt? RemovalReplacement { get; init; }
    internal bool ProposedReplacementLink { get; init; }
    internal Guid? ImportedConsent { get; init; }
    internal GogArchiveManualCleanupProof? ManualProof { get; init; }
    internal bool IsCandidate => Reason == GogArchiveCleanupReason.None &&
        Status is GogArchiveCleanupStatus.Pending or GogArchiveCleanupStatus.Passed &&
        (Previous.Cleanup == null || Previous.Cleanup.Block == GogArchiveCleanupBlock.None &&
            (Previous.Cleanup.Steps.Length < Previous.Files.Length ||
                Previous.Cleanup.Steps.Any(step => step.State == GogArchiveCleanupStepState.Pending)));
}

internal sealed record GogArchiveManualCleanupProof(GogArchiveCleanupPreview Preview, GogArchiveManualCleanupRow Candidate,
    LinuxFileSystemHelper.FileStamp ReplacementDirectory, ImmutableArray<GogArchiveCleanupFile> ReplacementFiles,
    ulong? UniqueMount, string? FileSystem, bool MissingHistoricalModes,
    GogOriginalDecision? OriginalDecision = null, LinuxFileSystemHelper.DirectoryHandle? LegacyMountPin = null,
    LinuxFileSystemHelper.MountChangeWatch? MountWatch = null,
    LinuxFileSystemHelper.FileStamp? DecisionsStamp = null, LinuxFileSystemHelper.FileStamp? AuthorityStamp = null,
    bool LegacyConfirmation = false, bool RecordReplacementLink = false) : IDisposable
{
    internal bool MatchesMount(LinuxFileSystemHelper.DirectoryHandle directory) =>
        (UniqueMount is { } mount ? directory.ReadUniqueMountId() == mount : MountWatch != null
            ? MountWatch.IsCurrent() : LegacyMountPin is { IsClosed: false } pin && directory.Identity == pin.Identity) &&
        directory.ReadExtFileSystemBinding() == FileSystem;

    internal long VerificationBytes => ReplacementFiles.Aggregate(Candidate.Bytes,
        (sum, part) => StoreDiskSpaceHelper.SaturatingAdd(sum, part.Stamp.Size));

    public void Dispose()
    {
        LegacyMountPin?.Dispose();
        MountWatch?.Dispose();
    }
}

internal sealed record GogArchiveCleanupPreview(GogArchiveOverview Overview, IReadOnlyList<GogArchiveCleanupRow> Rows,
    Guid? Consent, long PotentialBytes, TimeSpan Elapsed, ArchiveFileReferences References)
{
    internal IReadOnlyList<GogOriginalSet> OriginalSets { get; init; } = [];
    internal IReadOnlyList<GogArchivePackageReceipt> VerifiedReplacementOptions { get; init; } = [];
    internal IReadOnlyList<GogOriginalCleanupStatus> Originals { get; init; } = [];
    internal IReadOnlyList<GogArchiveManualCleanupRow> ManualRows { get; init; } = [];
    internal IReadOnlySet<GogOriginalKey> RemovedOriginals { get; init; } = new HashSet<GogOriginalKey>();
    internal IReadOnlySet<string> RemovedGenerations { get; init; } = new HashSet<string>();
    internal GogArchivePresence InstallerPresence { get; init; } = GogArchivePresence.Unavailable;
}

internal sealed record GogOriginalCleanupStatus(string Title, string File, string State, string? Reason = null,
    GogOriginalKey? Key = null, string? Generation = null, Guid? RetryRevision = null,
    IReadOnlyList<string>? Files = null, GogArchiveCleanupProgress? Progress = null,
    IReadOnlyList<string>? RecordedRemovedFiles = null)
{
    internal IReadOnlyDictionary<string, GogCleanupPartPresence>? Presence { get; init; }
    internal IReadOnlyList<string>? RecordedUncertainFiles { get; init; }
}

internal sealed record GogArchiveManualCleanupRow(GogArchiveAssignment Assignment, GogArchiveInstallerReference Installer,
    string Version, GogArchivePackageReceipt? Previous, GogArchivePackageReceipt Replacement,
    LinuxFileSystemHelper.FileStamp Source, IReadOnlyList<GogArchiveCleanupFile> Files, Guid? OriginalRevision = null,
    string? ReviewedFingerprint = null)
{
    internal long Bytes => Files.Aggregate(0L, (sum, file) => StoreDiskSpaceHelper.SaturatingAdd(sum, file.Stamp.Size));
}

internal sealed record GogArchiveManualCleanupResult(GogArchiveCleanupRun Status, IReadOnlyList<string> Removed,
    long CheckedBytes = 0, bool Cancelled = false);

internal readonly record struct GogArchiveCleanupFile(string Directory, string Name, LinuxFileSystemHelper.FileStamp Stamp);

internal enum GogArchiveCleanupStepState { Pending, Removed, Missing, Changed, Shared, Failed, Uncertain }
internal enum GogCleanupPartPresence { Present, Missing, Changed, Unavailable, Captured }
internal enum GogArchiveCleanupBlock { None, Replacement, Source, Binding, Parts, Identical, Checksum, Unreadable }
internal enum GogArchiveCleanupFailure { None, AccessDenied, Busy, Read, Unlink, Replacement }
internal sealed record GogArchiveCleanupStep(int Index, GogArchiveCleanupStepState State,
    GogArchiveCleanupFailure Failure = GogArchiveCleanupFailure.None,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? OriginalFile = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    LinuxFileSystemHelper.FileStamp? ReviewedStamp = null);
// Stored only while a checked set is being moved or removed. The existing GOG
// journal still owns the authorization and the confirmed results per receipt part.
internal sealed record GogCleanupWorkspace(LinuxFileSystemHelper.EntryIdentity Source, string? FileSystem,
    RemovalProgress Progress);

internal sealed record GogArchiveCleanupProgress(Guid JobId, string Replacement, Guid Consent, bool OriginalApproved,
    ImmutableArray<GogArchiveCleanupStep> Steps, GogArchiveCleanupBlock Block = GogArchiveCleanupBlock.None,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? OriginalRevision = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool ReviewedOriginal = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? ImportedConsent = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    GogCleanupWorkspace? Workspace = null)
{
    internal bool HasRemoval => Workspace != null || Steps.Any(step => step.State is GogArchiveCleanupStepState.Pending or
        GogArchiveCleanupStepState.Removed or GogArchiveCleanupStepState.Uncertain);
}

internal enum GogArchiveCleanupRun { Finished, Busy, VolumeUnavailable, PersistenceFailed, Protected, UnsupportedFileSystem }
internal sealed record GogArchiveCleanupApproval(string Previous, string Replacement, Guid JobId);
