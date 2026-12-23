using System;
using System.Collections.Generic;
using System.Globalization;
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

    [GeneratedRegex(@"\A(?<prefix>[vV] ?|alpha[ _]|beta[ _])?(?<number>[0-9]+(?:\.[0-9]+){0,3})(?<letter>[a-z])?(?:(?<format>-p| r| (?i:gog) v)(?<build>[0-9]+)|(?<format> \((?i:gog)-)(?<build>[0-9]+)\)|(?<format> v)(?<build>[0-9]+) (?i:gog)|(?<metadata>\+[0-9a-zA-Z._-]+))?(?: (?i:rc)(?<candidate>[0-9]+))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex PublicationVersionPattern();

    [GeneratedRegex(@"\A(?<prefix>[A-Za-z]+(?:[ _-][A-Za-z]+)*[ _-])?(?<number>[0-9]+(?:\.[0-9]+){1,3})(?<suffix>[ _-][A-Za-z]+(?:[ _-][A-Za-z]+)*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex AffixedPublicationVersionPattern();

    [GeneratedRegex(@"(?:\A|[^a-z])(?:alpha|beta|rc[0-9]*|release|stable|preview|experimental|early[ _-]?access)(?:[^a-z]|\z)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PublicationMetadataChannelPattern();

    // Only compare compatible version schemas. A version label is never an
    // authorization to remove a package without the remaining receipt proofs.
    private static int? ComparePublicationVersions(string? current, string? previous)
    {
        if (current is not { Length: > 0 and <= 512 } || previous is not { Length: > 0 and <= 512 })
            return null;
        var newer = PublicationVersionPattern().Match(current);
        var older = PublicationVersionPattern().Match(previous);
        if (!newer.Success || !older.Success)
        {
            // Text may surround one dotted core, but must be identical and
            // cannot contain independent numbers or release identifiers.
            newer = AffixedPublicationVersionPattern().Match(current);
            older = AffixedPublicationVersionPattern().Match(previous);
            return newer.Success && older.Success && Same(newer, older, "prefix") && Same(newer, older, "suffix")
                ? CompareVersionCores(newer, older) : null;
        }
        if (!Same(newer, older, "prefix") || newer.Groups["letter"].Success != older.Groups["letter"].Success ||
            !newer.Groups["format"].ValueSpan.Equals(older.Groups["format"].ValueSpan, StringComparison.OrdinalIgnoreCase) ||
            newer.Groups["metadata"].Success != older.Groups["metadata"].Success ||
            newer.Groups["candidate"].Success != older.Groups["candidate"].Success ||
            !TryCompareOptionalNumber(newer, older, "build", out var revisionOrder) ||
            !TryCompareOptionalNumber(newer, older, "candidate", out var candidateOrder) ||
            CompareVersionCores(newer, older) is not { } coreOrder)
            return null;

        var letterOrder = newer.Groups["letter"].ValueSpan.CompareTo(older.Groups["letter"].ValueSpan, StringComparison.Ordinal);
        if (!Same(newer, older, "metadata"))
        {
            // Existing lettered GOG versions may carry opaque build metadata.
            // A different metadata label alone or a changed explicit channel
            // cannot establish direction, even when the numeric core changes.
            if (coreOrder == 0 || !newer.Groups["letter"].Success || letterOrder != 0 ||
                PublicationMetadataChannelPattern().IsMatch(newer.Groups["metadata"].ValueSpan) ||
                PublicationMetadataChannelPattern().IsMatch(older.Groups["metadata"].ValueSpan))
                return null;
        }
        if (coreOrder != 0) return coreOrder;
        if (letterOrder != 0)
            return candidateOrder != 0 && Math.Sign(letterOrder) != Math.Sign(candidateOrder) ? null : letterOrder;
        if (candidateOrder != 0 && revisionOrder != 0 && Math.Sign(candidateOrder) != Math.Sign(revisionOrder))
            return null;
        return candidateOrder != 0 ? candidateOrder : revisionOrder;

        static bool Same(Match left, Match right, string group) =>
            left.Groups[group].ValueSpan.SequenceEqual(right.Groups[group].ValueSpan);
    }

    private static bool TryCompareOptionalNumber(Match current, Match previous, string name, out int order)
    {
        order = 0;
        var newer = current.Groups[name];
        var older = previous.Groups[name];
        if (!newer.Success || !older.Success) return newer.Success == older.Success;
        if (!long.TryParse(newer.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var a) ||
            !long.TryParse(older.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var b)) return false;
        order = a.CompareTo(b);
        return true;
    }

    private static int? CompareVersionCores(Match current, Match previous)
    {
        if (Parse(current.Groups["number"].ValueSpan) is not { } newer || Parse(previous.Groups["number"].ValueSpan) is not { } older)
            return null;
        var order = Normalize(newer).CompareTo(Normalize(older));
        if (order != 0 && (LooksLikeDayFirstDate(newer) || LooksLikeDayFirstDate(older) ||
            LooksLikeYearFirstDate(newer) != LooksLikeYearFirstDate(older) || AmbiguousComponentSchema(newer, older)))
            return null;
        return order;

        static Version? Parse(ReadOnlySpan<char> number) => number.Contains('.')
            ? Version.TryParse(number, out var version) ? version : null
            : int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ? new Version(major, 0) : null;
    }

    private static bool LooksLikeDayFirstDate(Version version) => version.Revision < 0 &&
        version.Major is >= 1 and <= 31 && version.Minor is >= 1 and <= 12 && version.Build is >= 1900 and <= 9999;

    private static bool LooksLikeYearFirstDate(Version version) => version.Major is >= 1900 and <= 9999 &&
        version.Minor is >= 1 and <= 12 && version.Build is >= 1 and <= 31;

    private static bool AmbiguousComponentSchema(Version current, Version previous)
    {
        // A changed segment count and conflicting integer/digit order in a
        // multi-digit component can indicate a collapsed version component.
        // Never reinterpret such a label as a decimal number.
        if (current.Major != previous.Major || MeaningfulLength(current) == MeaningfulLength(previous)) return false;
        if (current.Minor != previous.Minor) return ConflictingDigits(current.Minor, previous.Minor);
        return ConflictingDigits(current.Build, previous.Build);

        static int MeaningfulLength(Version version) => version.Revision > 0 ? 4 : version.Build > 0 ? 3 : 2;
        static bool ConflictingDigits(int left, int right)
        {
            if (left < 10 || right < 10) return false;
            var a = left.ToString(CultureInfo.InvariantCulture);
            var b = right.ToString(CultureInfo.InvariantCulture);
            return a.Length != b.Length && Math.Sign(left.CompareTo(right)) != Math.Sign(string.CompareOrdinal(a, b));
        }
    }

    private static Version Normalize(Version version) => version.Revision >= 0 ? version :
        new(version.Major, version.Minor, Math.Max(0, version.Build), 0);
}
