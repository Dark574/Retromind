using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Retromind.Services.LocalInstall;

namespace Retromind.Services.Stores.Gog;

internal static partial class GogArchiveImportNames
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private const string Language = "en|de|fr|es|it|pl|ru|pt|ja|ko|zh|cs|nl|hu|tr|uk|sv|da|fi|no|sk|ro|bg|th|id|ar|he|english|german|french|spanish|italian|polish|portuguese|russian|japanese|chinese|korean|czech|dutch|hungarian|turkish";
    private const string Platform = "32(?:[ _-]?bit)|64(?:[ _-]?bit)|x86|x64|amd64|arm64|win(?:dows)?(?:32|64|7|10|11)?|linux";
    private static readonly Regex Prefix = new(@"^(?<prefix>setup|gog|patch)[_ .-]+", Options);
    private static readonly Regex Multipart = new(@"-[0-9]+$", Options);
    private static readonly Regex Parenthesized = new($@"(?:[_ -]+)?\((?:[0-9]{{4,}}|(?:{Language})(?:[-_][a-z]{{2}})?|{Platform})\)$", Options);
    private static readonly Regex ParenthesizedBuild = new(@"\([0-9]{4,}\)$", Options);
    private static readonly Regex Qualifier = new($@"[_ -]+(?:{Language}|{Platform}|gog(?:[-_]v?[0-9]+)?)$", Options);
    private static readonly Regex VersionArchitecture = new(@"[_ -]+(?:32|64)$", Options);
    private static readonly Regex DottedVersion = new(
        @"[_ -]+(?<version>v?[0-9]+(?:\.[0-9]+[a-z]?)+(?:-(?:[a-f][0-9][0-9a-f]{2}|[0-9]{4}))?)(?:[-_](?:(?<otherVersion>v[0-9]+|[0-9]+(?:\.[0-9]+)+|\([0-9]+(?:\.[0-9]+)+\))|[0-9]{2,}|gog|hotfix[0-9]*|rc[0-9]+|release|lang_update|win[0-9]+_fix))*$", Options);
    private static readonly Regex TaggedVersion = new(@"[_ -]+(?<version>v[0-9]+[a-z]?|rc[0-9]+)$", Options);
    private static readonly Regex NumericVersion = new(@"[_ -]+[0-9]{2,}$", Options);
    private static readonly Regex LinuxNumbers = new(@"(?:_(?:v?[0-9]+[a-z]?|linux|gog)){2,}$", Options);
    private static readonly Regex WindowsNumbers = new(@"(?:_[0-9]+){2,}$", Options);
    private static readonly Regex FinalRevision = new(@"[_ -]+(?:[01]|(?:19|20)[0-9]{2})$", Options);
    private static readonly Regex FirstRomanNumber = new(@"[ _-](?<number>i)(?:[ _]*(?:[-:]|$))", Options);
    private static readonly string[] RomanTens = ["", "x", "xx", "xxx", "xl", "l", "lx", "lxx", "lxxx", "xc"];
    private static readonly string[] RomanUnits = ["", "i", "ii", "iii", "iv", "v", "vi", "vii", "viii", "ix"];
    private static readonly Dictionary<string, string> RomanNumbers = Enumerable.Range(1, 99).ToDictionary(
        number => RomanTens[number / 10] + RomanUnits[number % 10], number => number.ToString(CultureInfo.InvariantCulture),
        StringComparer.Ordinal);

    internal sealed record InstallerTitles(string[] Stems, bool CanSupportAssignment, bool HasVersion = false,
        string? PossibleNumberedTitle = null, string? DisplayVersion = null, string? SearchTitle = null,
        string? PackageBuild = null);

    internal static InstallerTitles ReadInstallerTitles(string filename, string? productTitle = null)
    {
        var extension = Path.GetExtension(filename);
        var linux = extension.Equals(".sh", StringComparison.OrdinalIgnoreCase) || extension.Equals(".run", StringComparison.OrdinalIgnoreCase);
        var name = Path.GetFileNameWithoutExtension(filename);
        var prefix = Prefix.Match(name);
        if (!prefix.Success && !linux)
            return new([], false);
        var strong = !prefix.Groups["prefix"].Value.Equals("patch", StringComparison.OrdinalIgnoreCase);
        var stem = name[prefix.Length..];
        if (extension.Equals(".bin", StringComparison.OrdinalIgnoreCase))
            stem = Multipart.Replace(stem, string.Empty);

        var hasBuild = ParenthesizedBuild.IsMatch(stem);
        stem = StripSuffixes(stem, Parenthesized);
        var suffix = StripSuffixes(stem, Qualifier);
        var version = DottedVersion.Match(suffix);
        if (!version.Success)
            version = TaggedVersion.Match(suffix);
        if (version.Success)
        {
            var title = suffix[..version.Index];
            var searchTitle = Title(StripSuffixes(title, Qualifier));
            // A second version or a suffix that belongs to the product title rules out a display fallback.
            var displayVersion = strong && !version.Groups["otherVersion"].Success &&
                (productTitle == null || Title(productTitle) != Title(suffix)) ? version.Groups["version"].Value : null;
            return new([Title(title), searchTitle,
                Title(VersionArchitecture.Replace(title, string.Empty)), Title(stem)], strong, HasVersion: true,
                DisplayVersion: displayVersion, SearchTitle: searchTitle);
        }

        if ((linux || hasBuild) && (linux ? LinuxNumbers : WindowsNumbers).Match(suffix) is { Success: true } numbers)
        {
            // Flattened version numbers can also be the start of a numbered title.
            var title = Title(StripSuffixes(suffix[..numbers.Index], Qualifier));
            var firstNumber = numbers.Value.Split('_', StringSplitOptions.RemoveEmptyEntries)[0];
            var numbered = Title(title + " " + firstNumber);
            return new([title, numbered, Title(stem)], strong, HasVersion: true, PossibleNumberedTitle: numbered, SearchTitle: title);
        }

        if (hasBuild && NumericVersion.Match(suffix) is { Success: true } numericVersion)
        {
            // A bare number may be a sequel or year. The picker can use the catalogue to prefer the shorter reading.
            var numbered = Title(suffix);
            var title = Title(suffix[..numericVersion.Index]);
            return new([title, numbered], strong, HasVersion: true, PossibleNumberedTitle: numbered, SearchTitle: numbered);
        }

        // A bare qualifier or revision can also be part of a title. Preserve both readings.
        var revision = FinalRevision.Replace(suffix, string.Empty);
        var clean = Title(suffix);
        return new(new[] { Title(stem), clean, Title(revision) }.Distinct(StringComparer.Ordinal).ToArray(), strong, SearchTitle: clean);
    }

    private static string StripSuffixes(string value, Regex rule)
    {
        while (rule.Match(value) is { Success: true } suffix && suffix.Index > 0)
            value = value[..suffix.Index].TrimEnd('_', '-', ' ');
        return value;
    }

    internal static string PartStem(string name) => InstallerPartNames.PartStem(name);

    internal static string Title(string value)
    {
        var result = new StringBuilder(value.Length);
        var previous = '\0';
        foreach (var character in value)
        {
            if (character is '\'' or '’' or '‘' or 'ʼ' or '™' or '®' or '℠')
                continue;
            if (!char.IsLetterOrDigit(character))
            {
                previous = ' ';
                continue;
            }
            if (result.Length > 0 && (previous == ' ' || char.IsLetter(previous) && char.IsDigit(character) ||
                char.IsDigit(previous) && char.IsLetter(character)))
                result.Append(' ');
            result.Append(char.ToLowerInvariant(character));
            previous = character;
        }

        return string.Join(' ', result.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select((word, index) => index == 0 ? word : RomanNumbers.GetValueOrDefault(word, word)));
    }

    internal static string? WithoutFirstRomanNumber(string value)
    {
        // Only a standalone Roman I in the original spelling is optional. Literal 1 remains significant.
        var number = FirstRomanNumber.Match(value).Groups["number"];
        return number.Success ? Title(value.Remove(number.Index, number.Length)) : null;
    }

    internal static string? WithoutGOTY(string title)
    {
        foreach (var suffix in new[] { " game of the year edition", " game of the year", " goty edition", " goty" })
            if (title.EndsWith(suffix, StringComparison.Ordinal))
                return title[..^suffix.Length];
        return null;
    }

    internal static string? WithoutSubtitle(string value)
    {
        var index = value.IndexOf(':');
        if (index < 0)
            index = value.IndexOf(" - ", StringComparison.Ordinal);
        return index > 0 ? Title(value[..index]) : null;
    }

    internal static string WithApostropheSeparators(string value) =>
        Title(value.Replace('\'', ' ').Replace('’', ' ').Replace('‘', ' ').Replace('ʼ', ' '));
}
