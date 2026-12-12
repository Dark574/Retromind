using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Retromind.Services.Stores.Gog;

internal static partial class GogArchiveImportNames
{
    private const string Stage = @"alpha|beta|early[ _-]+access";
    private const string ReleaseCandidate = @"rc[ _-]*[0-9]+";
    private const string Hotfix = @"hot(?:fix|ifx)(?:[ _#-]*[0-9]+)?";
    private const string DottedLabel = @"v?[0-9]+(?:\.[0-9]+(?:[a-z][0-9]*)?)+(?:-(?:[a-f][0-9][0-9a-f]{2}|[0-9]{4}))?";
    private const string Revision = @"rev\.?[ _-]*[0-9]+";
    private const string Build = @"build[ _#-]+[0-9]+";
    private const string QualifiedSuffix = Stage + "|" + ReleaseCandidate + "|dlc[0-9]+[ _-]+" + ReleaseCandidate +
        "|" + Hotfix + "|gog[ _-]+unity[ _-]+hotfix|" + Revision + @"(?:[ _-]+cve-[0-9]{4}-[0-9]+)?|" + Build + "|release|t[0-9]+|" +
        @"gog(?:[ _-]+v?[0-9]+(?:\.[0-9]+)*)?|win[0-9]+[ _-]+gog[ _-]+[0-9]+\.[0-9]+";

    private static readonly Regex ImportQualifiedLabel = new(
        $@"[_ -]+(?<label>(?:(?<stage>{Stage})[_ -]+{DottedLabel}|{DottedLabel}[_ -]+{DottedLabel}[_ -]+locfix|{DottedLabel}(?:[_ -]+(?:{QualifiedSuffix})|\((?:{Hotfix})\))+|{ReleaseCandidate}|{Hotfix}|{DottedLabel}\.gogp[0-9]{{6,8}}|{DottedLabel}))$",
        Options);
    private static readonly Regex ImportLinuxVersion = new(
        $@"^(?<number>v?[0-9]+[a-z]?(?:_[0-9]+[a-z]?){{1,3}})(?:_(?<rev>{Revision}))?_(?<package>[0-9]{{4,}})$", Options);
    private static readonly Regex ImportLinuxPlatformBuild = new(
        @"^(?<number>[0-9]{4,}_linux)_(?<package>[0-9]{4,})$", Options);
    private static readonly Regex ImportDateLabel = new(
        @"[_ -]+(?<label>(?<date>[0-9]{4}_[0-9]{2}_[0-9]{2})|(?<date>[0-9]{8})-(?<clock>[0-9]{6})-[a-z]+-[a-z]+)$", Options);
    private static readonly Regex ImportLinuxDateLabel = new(
        @"_(?<date>[0-9]{4}_[0-9]{2}_[0-9]{2})_(?<hash>[0-9a-f]{40})_(?<package>[0-9]{4,})$", Options);
    private static readonly Regex ImportRepeatTitleLabel = new(
        @"_(?<label>[0-9]{5,}_(?<title>.+)_\(win_release\))$", Options);

    private static readonly Regex OriginalOpaqueVersion = new(
        @"^v?[0-9]+(?:\.[0-9]+[a-z0-9]*)+(?:[-_][0-9]+(?:\.[0-9]+[a-z0-9]*)+)*$", Options);

    internal static bool MatchesBoundOriginalTitle(string filename, string? productTitle)
    {
        if (string.IsNullOrWhiteSpace(productTitle)) return false;
        var title = Title(productTitle);
        var parsed = ReadImportName(filename, productTitle);
        if (!parsed.CanSupportAssignment) return false;
        if (parsed.Stems.Contains(title, StringComparer.Ordinal)) return true;

        // A confirmed GOG-named file can have an opaque composite version. Use the title
        // boundary and the GOG build marker as evidence without inventing a version label.
        var stem = Path.GetFileNameWithoutExtension(filename);
        var prefix = Prefix.Match(stem);
        if (!prefix.Success || !ParenthesizedBuild.IsMatch(stem)) return false;
        stem = StripSuffixes(stem[prefix.Length..], Parenthesized);
        for (var split = 1; split < stem.Length - 1; split++)
            if (stem[split] is '_' or ' ' or '-' && OriginalOpaqueVersion.IsMatch(stem[(split + 1)..]) &&
                Title(stem[..split]) == title)
                return true;
        return false;
    }

    // Filename labels feed the import and archive overview. Existing verification
    // hints and cleanup keep their version and name rules in ReadInstallerTitles.
    internal static InstallerTitles ReadImportName(string filename, string? productTitle = null)
    {
        var legacy = ReadInstallerTitles(filename, productTitle);
        if (!legacy.CanSupportAssignment)
            return legacy;

        var extension = Path.GetExtension(filename);
        var linux = extension.Equals(".sh", StringComparison.OrdinalIgnoreCase) || extension.Equals(".run", StringComparison.OrdinalIgnoreCase);
        var filenameStem = Path.GetFileNameWithoutExtension(filename);
        var stem = filenameStem[Prefix.Match(filenameStem).Length..];
        if (extension.Equals(".bin", StringComparison.OrdinalIgnoreCase))
            stem = PartStem(stem + ".bin");
        var known = productTitle == null ? null : Title(productTitle);
        var fullTitle = Title(stem);
        if (known is { Length: > 0 } && fullTitle == known)
            return new([known], true, SearchTitle: known);

        var package = ParenthesizedBuild.Match(stem);
        var packageBuild = package.Success ? package.Value[1..^1] : null;
        stem = StripSuffixes(stem, Parenthesized);
        var suffix = StripSuffixes(stem, Qualifier);
        if (known is { Length: > 0 } && (Title(stem) == known || Title(suffix) == known))
            return new([known], true, SearchTitle: known, PackageBuild: packageBuild);

        if (ImportDateLabel.Match(suffix) is { Success: true } date && IsCalendarDate(date.Groups["date"].Value) &&
            (!date.Groups["clock"].Success || TimeOnly.TryParseExact(date.Groups["clock"].Value, "HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            return WithLabel(suffix[..date.Index], date.Groups["label"].Value.Replace('_', '-'), packageBuild);

        if (ImportRepeatTitleLabel.Match(suffix) is { Success: true } repeated &&
            Title(suffix[..repeated.Index]) == Title(repeated.Groups["title"].Value))
            return WithLabel(suffix[..repeated.Index], repeated.Groups["label"].Value, packageBuild);

        if (linux)
        {
            if (ImportLinuxDateLabel.Match(suffix) is { Success: true } dated && IsCalendarDate(dated.Groups["date"].Value))
                return WithLabel(suffix[..dated.Index], dated.Groups["date"].Value.Replace('_', '-') + "-" + dated.Groups["hash"].Value,
                    dated.Groups["package"].Value);
            for (var split = suffix.IndexOf('_'); split >= 0; split = suffix.IndexOf('_', split + 1))
            {
                var tail = suffix[(split + 1)..];
                if (tail.Length == 0 || !char.IsAsciiDigit(tail[0]) && tail[0] is not ('v' or 'V'))
                    continue;
                var matchingTitle = known is { Length: > 0 } && Title(StripSuffixes(suffix[..split], Qualifier)) == known;
                if (ImportLinuxVersion.Match(tail) is { Success: true } flattened &&
                    (matchingTitle || known == null && flattened.Groups["rev"].Success))
                {
                    var number = flattened.Groups["number"].Value;
                    var revision = flattened.Groups["rev"];
                    var first = number[..number.IndexOf('_')];
                    var title = suffix[..split];
                    var numbered = known == null && first.All(char.IsAsciiDigit) ? Title(title + " " + first) : null;
                    number = number.Replace('_', '.');
                    return WithLabel(title, revision.Success ? number + " " + revision.Value : number,
                        flattened.Groups["package"].Value, numbered);
                }
                if (matchingTitle && ImportLinuxPlatformBuild.Match(tail) is { Success: true } platformBuild)
                    return WithLabel(suffix[..split], platformBuild.Groups["number"].Value, platformBuild.Groups["package"].Value);
            }
        }

        // Use the entire qualified tail. The legacy fallback still handles
        // ambiguous concatenations of versions, where a single label is unsafe.
        var labeledStem = stem;
        var match = ImportQualifiedLabel.Match(labeledStem);
        if (!match.Success && labeledStem != suffix)
        {
            labeledStem = suffix;
            match = ImportQualifiedLabel.Match(labeledStem);
        }
        if (match.Success)
        {
            var rawTitle = labeledStem[..match.Index];
            var label = match.Groups["label"].Value;
            var stage = match.Groups["stage"];
            if (stage.Success)
            {
                var stageTitle = rawTitle + " " + stage.Value;
                var stageAlternative = Title(stageTitle);
                if (known == stageAlternative)
                {
                    var index = stage.Index + stage.Length - match.Groups["label"].Index;
                    return WithLabel(stageTitle, label[index..].TrimStart(' ', '_', '-'), packageBuild);
                }
                return WithLabel(rawTitle, label, packageBuild, stageAlternative);
            }
            // A standalone version or qualifier after an earlier unparsed
            // numeric block does not identify a complete version.
            var cleanTitle = StripSuffixes(rawTitle, Qualifier);
            if (Title(cleanTitle) == known || !DottedVersion.IsMatch(cleanTitle) &&
                (!legacy.HasVersion || legacy.SearchTitle == Title(cleanTitle) || label.Contains('_') || label.Contains('(')))
                return WithLabel(rawTitle, label, packageBuild,
                    !HasVersionPrefix(label) && label == DottedVersion.Match(labeledStem).Groups["version"].Value
                        ? Title(labeledStem) : null);
        }

        // A v attached to a digit is a version prefix and cannot become Roman five.
        if (HasVersionPrefix(legacy.DisplayVersion) || linux && legacy.PossibleNumberedTitle != null &&
            LinuxNumbers.Match(suffix) is { Success: true } numbers &&
            HasVersionPrefix(numbers.Value.TrimStart('_')))
        {
            var full = Title(stem);
            var stems = legacy.Stems.Where(stemCandidate => stemCandidate != legacy.PossibleNumberedTitle &&
                stemCandidate != full).Distinct(StringComparer.Ordinal).ToArray();
            legacy = legacy with { Stems = stems, PossibleNumberedTitle = null };
        }
        if (!legacy.HasVersion && packageBuild is { Length: 4 } &&
            (packageBuild.StartsWith("19", StringComparison.Ordinal) || packageBuild.StartsWith("20", StringComparison.Ordinal)))
            return legacy with { Stems = [.. legacy.Stems, fullTitle], PossibleNumberedTitle = fullTitle };
        return legacy with { PackageBuild = packageBuild };

        InstallerTitles WithLabel(string title, string label, string? build, string? alternative = null)
        {
            var raw = Title(title);
            var search = Title(StripSuffixes(title, Qualifier));
            var alternatives = new[] { raw, search, Title(VersionArchitecture.Replace(title, string.Empty)), alternative }
                .OfType<string>().Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            return new(alternatives, true, HasVersion: true, DisplayVersion: label.Replace('_', ' '),
                SearchTitle: search, PackageBuild: build);
        }
    }

    private static bool IsCalendarDate(string date) => DateOnly.TryParseExact(date,
        date.Length == 8 ? "yyyyMMdd" : "yyyy_MM_dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static bool HasVersionPrefix(string? label) => label is { Length: > 1 } &&
        label[0] is 'v' or 'V' && char.IsAsciiDigit(label[1]);
}
