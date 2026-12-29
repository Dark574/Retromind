using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private sealed record CleanupSuppressions(IReadOnlyDictionary<GogArchiveSuppressionKey, GogArchiveSuppression> Entries,
        LinuxFileSystemHelper.FileStamp? Stamp)
    {
        internal bool IsCurrent(Archive archive) => SameSuppressions(archive, Stamp);
    }

    private static CleanupSuppressions? ReadCleanupSuppressions(DownloadSettings selection, GogArchiveOverview overview)
    {
        if (!overview.CanCompare) return null;
        try
        {
            using var archive = Open(selection);
            return IsSameArchive(archive, overview.Manifest) ? ReadCleanupSuppressions(archive) : null;
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException) { return null; }
    }

    private static CleanupSuppressions? ReadCleanupSuppressions(Archive archive)
    {
        try
        {
            var entries = ReadSuppressions(archive, out var stamp);
            return SameSuppressions(archive, stamp) ? new(entries, stamp) : null;
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException) { return null; }
    }

    private static bool IsSuppressed(GogArchivePackageReceipt receipt, CleanupSuppressions? suppressions) =>
        suppressions == null || receipt.Files.Any(part => IsInstallerEntry(part.RelativePath) &&
            suppressions.Entries.ContainsKey(new(receipt.Assignment.ProductId, new(receipt.SourceDirectory, part.RelativePath))));

    // Called after the shared replacement, suppression and file ownership checks.
    private static bool TryGetImportedCleanup(DownloadSettings selection, GogArchiveOverview overview, GogArchivePackageReceipt previous,
        GogArchivePackageReceipt replacement, out Guid granted)
    {
        granted = default;
        if (selection.ConfirmedGogImportedCleanupConsent is not { } consent || replacement.ImportedCleanupConsent != consent ||
            previous.ImportCleanupConsent != consent || previous.Cleanup is { } progress && progress.ImportedConsent != consent ||
            !IsVerifiedImport(previous))
            return false;
        var entry = previous.Files.Single(part => IsInstallerEntry(part.RelativePath));
        if (overview.Manifest.Assignments.FirstOrDefault(a => a.ProductId == previous.Assignment.ProductId) is not { } assignment ||
            !CanRemoveImportedPredecessor(overview, previous, replacement, assignment, new(previous.SourceDirectory, entry.RelativePath)))
            return false;
        granted = consent;
        return true;
    }

    private static Guid? CaptureImportedCleanup(Archive archive, DownloadSettings settings, GogArchivePackageReceipt previous,
        Guid? importedConsent) =>
        importedConsent != null && importedConsent == settings.ConfirmedGogImportedCleanupConsent &&
        previous.ImportCleanupConsent == importedConsent && IsVerifiedImport(previous) &&
        !IsSuppressed(previous, ReadCleanupSuppressions(archive)) ? importedConsent : null;

    private static bool HasOrderedReplacement(GogArchivePackageReceipt current, GogArchivePackageReceipt previous) =>
        GogArchivePublicationVersionComparer.Compare(current.VersionLabel, previous.VersionLabel) > 0 &&
        !ByteEvidence(current).SequenceEqual(ByteEvidence(previous));
}
