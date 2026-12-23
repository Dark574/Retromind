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
    AdoptedConsentRequired, SharedFiles, InvalidRelationship, ArchiveChanged, LeaseMissing, IgnoredFiles,
    UncertainOutcome, ReplacementInUse, OriginalDecisionProtected,
    UnlinkedReplacement, UnclearVersionOrder, ImportCleanupDisabled, ProviderRollback
}

internal sealed record GogArchiveCleanupRow(GogArchivePackageReceipt Previous, GogArchivePackageReceipt? Replacement,
    GogArchiveCleanupStatus Status, GogArchiveCleanupReason Reason, long DocumentedBytes, bool CanCheck = false)
{
    internal IReadOnlyDictionary<string, GogCleanupPartPresence>? Presence { get; init; }
    internal Guid? ImportedConsent { get; init; }
    internal bool IsCandidate => Reason == GogArchiveCleanupReason.None &&
        Status is GogArchiveCleanupStatus.Pending or GogArchiveCleanupStatus.Passed &&
        (Previous.Cleanup == null || Previous.Cleanup.Block == GogArchiveCleanupBlock.None &&
            (Previous.Cleanup.Steps.Length < Previous.Files.Length ||
                Previous.Cleanup.Steps.Any(step => step.State == GogArchiveCleanupStepState.Pending)));
}

internal sealed record GogArchiveCleanupPreview(GogArchiveOverview Overview, IReadOnlyList<GogArchiveCleanupRow> Rows,
    Guid? Consent, long PotentialBytes, TimeSpan Elapsed, ArchiveFileReferences References)
{
    internal IReadOnlySet<string> RemovedGenerations { get; init; } = new HashSet<string>();
    internal IReadOnlySet<GogArchiveSuppressionKey>? Suppressions { get; init; }
    internal GogArchivePresence InstallerPresence { get; init; } = GogArchivePresence.Unavailable;
}

internal enum GogArchiveCleanupStepState { Pending, Removed, Missing, Changed, Shared, Failed, Uncertain }
internal enum GogCleanupPartPresence { Present, Missing, Changed, Unavailable, Captured }
internal enum GogArchiveCleanupBlock { None, Replacement, Source, Binding, Parts, Identical, Checksum, Unreadable }
internal enum GogArchiveCleanupFailure { None, AccessDenied, Busy, Read, Unlink, Replacement }
internal sealed record GogArchiveCleanupStep(int Index, GogArchiveCleanupStepState State,
    GogArchiveCleanupFailure Failure = GogArchiveCleanupFailure.None,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    LinuxFileSystemHelper.FileStamp? ReviewedStamp = null);
// Stored only while a checked set is being moved or removed. The existing GOG
// journal still owns the authorization and the confirmed results per receipt part.
internal sealed record GogCleanupWorkspace(LinuxFileSystemHelper.EntryIdentity Source, string? FileSystem,
    RemovalProgress Progress);

internal sealed record GogArchiveCleanupProgress(Guid JobId, string Replacement, Guid Consent,
    ImmutableArray<GogArchiveCleanupStep> Steps, GogArchiveCleanupBlock Block = GogArchiveCleanupBlock.None,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? ImportedConsent = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    GogCleanupWorkspace? Workspace = null)
{
    internal bool HasRemoval => Workspace != null || Steps.Any(step => step.State is GogArchiveCleanupStepState.Pending or
        GogArchiveCleanupStepState.Removed or GogArchiveCleanupStepState.Uncertain);
}

internal enum GogArchiveCleanupRun { Finished, Busy, VolumeUnavailable, PersistenceFailed, Protected, UnsupportedFileSystem }
