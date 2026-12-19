using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private sealed record ImportedCleanupDecisions(
        IReadOnlyDictionary<GogOriginalKey, GogOriginalDecision> Entries,
        LinuxFileSystemHelper.FileStamp? Decisions, LinuxFileSystemHelper.FileStamp? Authority)
    {
        internal bool IsCurrent(Archive archive) => SameDecisionFiles(archive, Decisions, Authority);
    }

    private static ImportedCleanupDecisions? ReadImportedCleanupDecisions(DownloadSettings selection, GogArchiveOverview overview)
    {
        if (selection.ConfirmedGogImportedCleanupConsent is not { } consent ||
            !overview.Receipts.Any(receipt => receipt.ImportedCleanupConsent == consent) || !overview.CanCompare)
            return null;
        try
        {
            using var archive = Open(selection);
            return IsSameArchive(archive, overview.Manifest) ? ReadImportedCleanupDecisions(archive) : null;
        }
        catch (Exception ex) when (IsFileError(ex)) { return null; }
    }

    private static ImportedCleanupDecisions? ReadImportedCleanupDecisions(Archive archive, bool confirm = false)
    {
        try
        {
            var entries = ReadDecisions(archive, out var decisions, out var authority);
            // ReadDecisions retains the keys from the protected authority when the
            // two copies disagree. Any explicit decision keeps its individual path.
            if (confirm)
                ConfirmOriginalDecisionStorage(archive, decisions, authority);
            var snapshot = new ImportedCleanupDecisions(entries, decisions, authority);
            return snapshot.IsCurrent(archive) ? snapshot : null;
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException) { return null; }
    }

    private static bool TryGetImportedCleanup(DownloadSettings selection, GogArchiveOverview overview, GogArchivePackageReceipt previous,
        GogArchivePackageReceipt replacement, ArchiveFileReferences references, ImportedCleanupDecisions? decisions, out Guid granted)
    {
        granted = default;
        if (decisions == null || selection.ConfirmedGogImportedCleanupConsent is not { } consent ||
            replacement.CleanupAuthorityRetired || replacement.ImportedCleanupConsent != consent || replacement.OriginalPublication?.OriginalsOnly == true ||
            previous.Cleanup is { } progress && progress.ImportedConsent != consent ||
            !IsReviewableAdoptedReceipt(previous) || !HasNewerVersion(replacement, previous) ||
            replacement.InstallCleanup is not { Completed: true } &&
                !(replacement.DownloadCompletion?.Predecessors.Contains(previous.GenerationId) == true) ||
            !replacement.Replaces.Contains(GogArchivePredecessor.From(previous)) ||
            ReviewedPairConflict(overview, references, previous, replacement) != null)
            return false;

        var entry = previous.Files.Single(part => IsInstallerEntry(part.RelativePath));
        var reference = new GogArchiveInstallerReference(previous.SourceDirectory, entry.RelativePath);
        var key = new GogOriginalKey(previous.Assignment.ProductId, reference);
        // Existing decisions stay on their individual path. In particular a revoked or
        // protected set cannot become eligible through the archive-wide permission.
        if (decisions.Entries.ContainsKey(key) ||
            overview.Manifest.Assignments.FirstOrDefault(assignment => assignment.ProductId == key.ProductId) is not { } assignment ||
            !CanReviewAdoptedPair(overview, previous, replacement, assignment, reference))
            return false;
        granted = consent;
        return true;
    }

    private static Guid? CaptureImportedCleanup(Archive archive, DownloadSettings settings, GogArchivePackageReceipt replacement,
        GogArchivePackageReceipt[] predecessors, Guid? importedConsent)
    {
        if (importedConsent == null || importedConsent != settings.ConfirmedGogImportedCleanupConsent ||
            predecessors is not [var previous] || !IsReviewableAdoptedReceipt(previous) || !HasNewerVersion(replacement, previous) ||
            ReadImportedCleanupDecisions(archive) is not { } decisions)
            return null;
        var entry = previous.Files.Single(part => IsInstallerEntry(part.RelativePath));
        return decisions.Entries.ContainsKey(new(previous.Assignment.ProductId, new(previous.SourceDirectory, entry.RelativePath)))
            ? null : importedConsent;
    }

    private static bool HasNewerVersion(GogArchivePackageReceipt current, GogArchivePackageReceipt previous) =>
        Version.TryParse(current.VersionLabel, out var currentVersion) &&
        Version.TryParse(previous.VersionLabel, out var previousVersion) &&
        Normalize(currentVersion) > Normalize(previousVersion);

    // A documented update/installation may establish an order for opaque labels.
    // Where both labels do have an unambiguous numeric order, never delete for a downgrade.
    private static bool KnownNonNewerVersion(GogArchivePackageReceipt current, GogArchivePackageReceipt previous) =>
        current.Files.Select(f => (f.Size, f.Sha256.ToUpperInvariant())).Order()
            .SequenceEqual(previous.Files.Select(f => (f.Size, f.Sha256.ToUpperInvariant())).Order()) ||
        Version.TryParse(current.VersionLabel, out var currentVersion) &&
        Version.TryParse(previous.VersionLabel, out var previousVersion) &&
        Normalize(currentVersion) <= Normalize(previousVersion);

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
}
