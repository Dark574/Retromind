using System;
using System.Collections.Generic;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveCleanupStatus
{
    Pending, Passed, Protected, MissingReplacement, FileChanged, InUse, MetadataProblem, VolumeUnavailable
}

internal enum GogArchiveCleanupReason
{
    None, NoReplacement, InsufficientEvidence, RestoredReceipt, RetentionDisabled, NoCurrentConsent,
    AdoptedConsentRequired, SharedFiles, InvalidRelationship, ArchiveChanged, LeaseMissing
}

internal sealed record GogArchiveCleanupRow(GogArchivePackageReceipt Previous, GogArchivePackageReceipt? Replacement,
    GogArchiveCleanupStatus Status, GogArchiveCleanupReason Reason, long DocumentedBytes, bool CanCheck = false,
    long CheckedBytes = 0)
{
    internal bool IsCandidate => Reason == GogArchiveCleanupReason.None &&
        Status is GogArchiveCleanupStatus.Pending or GogArchiveCleanupStatus.Passed;
}

internal sealed record GogArchiveCleanupPreview(GogArchiveOverview Overview, IReadOnlyList<GogArchiveCleanupRow> Rows,
    Guid? Consent, long PotentialBytes, TimeSpan Elapsed);

internal readonly record struct GogArchiveCleanupFile(string Directory, string Name, LinuxFileSystemHelper.FileStamp Stamp);
