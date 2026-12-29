using System;
using System.Collections.Generic;
using System.IO;
using Retromind.Helpers;
using Retromind.Models;
using static Retromind.Services.Stores.Gog.GogArchiveCleanupRules;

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

    private static Guid? CaptureImportedCleanup(Archive archive, DownloadSettings settings, GogArchivePackageReceipt previous,
        Guid? importedConsent) =>
        importedConsent != null && importedConsent == settings.ConfirmedGogImportedCleanupConsent &&
        previous.ImportCleanupConsent == importedConsent && IsVerifiedImport(previous) &&
        !IsSuppressed(previous, ReadCleanupSuppressions(archive)?.Entries) ? importedConsent : null;
}
