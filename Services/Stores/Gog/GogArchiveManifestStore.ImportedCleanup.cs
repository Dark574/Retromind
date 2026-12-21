using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
        ComparePublicationVersions(current.VersionLabel, previous.VersionLabel) > 0 &&
        !ByteEvidence(current).SequenceEqual(ByteEvidence(previous));

    // Recognize ordered numeric versions and common, consistently formatted
    // GOG build labels. Different release channels and opaque labels are ambiguous.
    private static int? ComparePublicationVersions(string? current, string? previous)
    {
        const string pattern = @"\A(?<prefix>v|alpha[ _]|beta[ _])?(?<number>[0-9]+(?:\.[0-9]+){0,3})(?<letter>[a-z])?(?:(?<format>-p| r| GOG v)(?<build>[0-9]+)|(?<metadata>\+[0-9a-zA-Z._-]+))?\z";
        var newer = Regex.Match(current ?? "", pattern, RegexOptions.CultureInvariant);
        var older = Regex.Match(previous ?? "", pattern, RegexOptions.CultureInvariant);
        if (!newer.Success || !older.Success || newer.Groups["prefix"].Value != older.Groups["prefix"].Value)
            return null;
        static Version? Parse(Match label)
        {
            var number = label.Groups["number"].Value;
            return Version.TryParse(number.Contains('.') ? number : number + ".0", out var version) ? Normalize(version) : null;
        }
        if (Parse(newer) is not { } newVersion || Parse(older) is not { } oldVersion)
            return null;
        var order = newVersion.CompareTo(oldVersion);
        if (order != 0) return order;
        if (newer.Groups["letter"].Success != older.Groups["letter"].Success) return null;
        order = string.CompareOrdinal(newer.Groups["letter"].Value, older.Groups["letter"].Value);
        if (order != 0) return order;
        // A provider can publish another build of the same version or roll it
        // back. Opaque build metadata cannot establish the direction.
        if (newer.Groups["metadata"].Success || older.Groups["metadata"].Success)
            return newer.Groups["metadata"].Value == older.Groups["metadata"].Value ? 0 : null;
        if (!newer.Groups["build"].Success && !older.Groups["build"].Success) return 0;
        if (newer.Groups["format"].Value != older.Groups["format"].Value) return null;
        return long.TryParse(newer.Groups["build"].Value, out var newerBuild) &&
            long.TryParse(older.Groups["build"].Value, out var olderBuild) ? newerBuild.CompareTo(olderBuild) : null;
    }

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
}
