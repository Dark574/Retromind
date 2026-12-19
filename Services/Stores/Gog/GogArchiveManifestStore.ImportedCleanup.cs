using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
            replacement.UsesPublicationCleanup && previous.ImportCleanupConsent != consent ||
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
            predecessors is not [var previous] || replacement.UsesPublicationCleanup && previous.ImportCleanupConsent != importedConsent ||
            !IsReviewableAdoptedReceipt(previous) || !HasNewerVersion(replacement, previous) ||
            ReadImportedCleanupDecisions(archive) is not { } decisions)
            return null;
        var entry = previous.Files.Single(part => IsInstallerEntry(part.RelativePath));
        return decisions.Entries.ContainsKey(new(previous.Assignment.ProductId, new(previous.SourceDirectory, entry.RelativePath)))
            ? null : importedConsent;
    }

    private static bool HasNewerVersion(GogArchivePackageReceipt current, GogArchivePackageReceipt previous) =>
        current.UsesPublicationCleanup
            ? ComparePublicationVersions(current.VersionLabel, previous.VersionLabel) > 0
            : Version.TryParse(current.VersionLabel, out var currentVersion) &&
                Version.TryParse(previous.VersionLabel, out var previousVersion) &&
                Normalize(currentVersion) > Normalize(previousVersion);

    // A documented update/installation may establish an order for opaque labels.
    // Where both labels do have an unambiguous numeric order, never delete for a downgrade.
    private static bool KnownNonNewerVersion(GogArchivePackageReceipt current, GogArchivePackageReceipt previous) =>
        current.Files.Select(f => (f.Size, f.Sha256.ToUpperInvariant())).Order()
            .SequenceEqual(previous.Files.Select(f => (f.Size, f.Sha256.ToUpperInvariant())).Order()) ||
        (current.UsesPublicationCleanup
            ? ComparePublicationVersions(current.VersionLabel, previous.VersionLabel) <= 0
            : Version.TryParse(current.VersionLabel, out var currentVersion) &&
                Version.TryParse(previous.VersionLabel, out var previousVersion) &&
                Normalize(currentVersion) <= Normalize(previousVersion));

    // Recognize ordered numeric versions and common, consistently formatted
    // GOG build labels. Different release channels and opaque labels are ambiguous.
    private static int? ComparePublicationVersions(string? current, string? previous)
    {
        const string pattern = @"\A(?<prefix>v|alpha[ _]|beta[ _])?(?<number>[0-9]+(?:\.[0-9]+){0,3})(?<letter>[a-z])?(?:(?<format>-p| r)(?<build>[0-9]+))?\z";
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
        if (!newer.Groups["build"].Success && !older.Groups["build"].Success) return 0;
        if (newer.Groups["format"].Value != older.Groups["format"].Value) return null;
        return long.TryParse(newer.Groups["build"].Value, out var newerBuild) &&
            long.TryParse(older.Groups["build"].Value, out var olderBuild) ? newerBuild.CompareTo(olderBuild) : null;
    }

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
}
