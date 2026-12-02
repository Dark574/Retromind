using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace Retromind.Services.Scrapers;

internal static partial class GameSearchTitle
{
    private static readonly HashSet<string> RomExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".3ds", ".3dsx", ".7z", ".a26", ".a78", ".adf", ".bin", ".bs", ".cas", ".ccd", ".cci", ".chd",
        ".cia", ".col", ".cue", ".cxi", ".d64", ".dosz", ".dsk", ".fds", ".fig", ".gb", ".gba", ".gbc",
        ".gcm", ".gdi", ".gen", ".gg", ".img", ".iso", ".jag", ".lnx", ".m3u", ".md", ".mx1", ".mx2",
        ".n64", ".ndd", ".nds", ".neo", ".nes", ".ngc", ".nib", ".nsp", ".pbp", ".pce", ".pkg", ".rom",
        ".rvz", ".sfc", ".sg", ".sgx", ".smc", ".sms", ".swc", ".tap", ".v64", ".wad", ".wbfs", ".wsc",
        ".wua", ".xci", ".xex", ".z64", ".zip"
    };

    [GeneratedRegex(@"\s*(?:\((?<tag>[^()]*)\)|\[(?<tag>[^\[\]]*)\])$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingTag();

    [GeneratedRegex(@"^(?:USA|US|Europe|EUR|Japan|JPN|World|Asia|Australia|Brazil|Canada|China|France|Germany|Italy|Korea|Netherlands|Spain|Sweden|Taiwan|UK|Ukraine|Russia|Scandinavia|PAL|NTSC)(?:\s*[,/+&-]\s*(?:USA|US|Europe|EUR|Japan|JPN|World|Asia|Australia|Brazil|Canada|China|France|Germany|Italy|Korea|Netherlands|Spain|Sweden|Taiwan|UK|Ukraine|Russia|Scandinavia|PAL|NTSC))*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Regions();

    [GeneratedRegex(@"^(?:en|fr|de|es|it|ja|ko|zh|nl|pt|sv|no|da|fi|ru|pl|cs|hu|tr|uk)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Languages();

    [GeneratedRegex(@"^(?:rev(?:ision)?(?:\s+[a-z]|\s*\d+(?:[.-]\d+)*[a-z]?)|v(?:er(?:sion)?)?\s*\d+(?:[.-]\d+)*[a-z]?|(?:disc|disk|side)\s+(?:[a-z]|\d+)|(?:disc|disk)\s+\d+\s+of\s+\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TechnicalTag();

    [GeneratedRegex(@"^(?:(?<kind>unl(?:icensed)?|proto(?:type)?)|(?<kind>beta)(?:\s+(?<number>\d+))?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseTag();

    [GeneratedRegex(@"^(?:!{1,2}|[abfo]\d*|t[+-][a-z]+\d*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DumpTag();

    public static string Clean(string? title) => Parse(title, keepReleaseTags: false).Title;

    internal static (string Title, HashSet<string>? ReleaseTags) ParseForMatching(string? title) =>
        Parse(title, keepReleaseTags: true);

    private static (string Title, HashSet<string>? ReleaseTags) Parse(string? title, bool keepReleaseTags)
    {
        var query = title?.Trim() ?? string.Empty;
        HashSet<string>? releaseTags = null;
        while (query.Length > 0)
        {
            var extension = Path.GetExtension(query);
            if (extension.Length != query.Length && RomExtensions.Contains(extension))
            {
                query = query[..^extension.Length].TrimEnd();
                continue;
            }

            var suffix = TrailingTag().Match(query);
            if (!suffix.Success || suffix.Index == 0)
                break;

            var tag = suffix.Groups["tag"].Value.Trim();
            var release = ReleaseTag().Match(tag);
            if (!release.Success && !IsTechnicalGroup(tag) &&
                !(query.EndsWith(']') && DumpTag().IsMatch(tag)))
                break;

            if (keepReleaseTags && release.Success)
            {
                var kind = release.Groups["kind"].Value.ToLowerInvariant() switch
                {
                    "unl" => "unlicensed",
                    "proto" => "prototype",
                    var value => value
                };
                var number = release.Groups["number"].Value;
                releaseTags ??= new HashSet<string>(StringComparer.Ordinal);
                releaseTags.Add(number.Length == 0 ? kind : $"{kind} {number}");
            }

            query = query[..suffix.Index].TrimEnd();
        }

        return (query, releaseTags);
    }

    private static bool IsTechnicalGroup(string tag)
    {
        if (IsTechnicalToken(tag))
            return true;

        // A combined suffix is metadata only if every component is recognized.
        if (!tag.Contains(','))
            return false;
        foreach (var token in tag.Split(',', StringSplitOptions.TrimEntries))
        {
            if (!IsTechnicalToken(token))
                return false;
        }

        return true;
    }

    private static bool IsTechnicalToken(string tag) =>
        Regions().IsMatch(tag) || Languages().IsMatch(tag) || TechnicalTag().IsMatch(tag);

    internal static (string First, string? Fallback) ScreenScraperQueries(string title)
    {
        var index = FindSubtitleSeparator(title);
        if (index < 0)
            return (title, null);

        var prefix = title[..index].TrimEnd();
        var suffix = title[(index + 1)..].TrimStart();
        if (prefix.Length == 0 || suffix.Length == 0)
            return (title, null);

        var spacedColon = $"{prefix} : {suffix}";
        if (title[index] == '-')
            return (title, spacedColon);
        return string.Equals(spacedColon, title, StringComparison.Ordinal)
            ? (title, null)
            : (spacedColon, title);
    }

    private static int FindSubtitleSeparator(string title)
    {
        var bracketDepth = 0;
        var hyphen = -1;
        for (var index = 0; index < title.Length; index++)
        {
            var character = title[index];
            if (character is '(' or '[')
                bracketDepth++;
            else if ((character is ')' or ']') && bracketDepth > 0)
                bracketDepth--;

            if (bracketDepth != 0 || index == 0 || index == title.Length - 1)
                continue;

            var before = title[index - 1];
            var after = title[index + 1];
            if (character == ':' && before != ':' && after is not (':' or '/') &&
                !(char.IsDigit(before) && char.IsDigit(after)))
                return index;

            if (character == '-' && hyphen < 0 && char.IsWhiteSpace(before) && char.IsWhiteSpace(after))
                hyphen = index;
        }

        return hyphen;
    }

    public static IEnumerable<string> Alternatives(string title)
    {
        var separator = title.IndexOf(':');
        var separatorLength = 1;
        if (separator < 0)
        {
            separator = title.IndexOf(" - ", StringComparison.Ordinal);
            if (separator < 0)
                separator = title.IndexOf(" – ", StringComparison.Ordinal);
            separatorLength = 3;
        }

        if (separator <= 0)
            yield break;

        var prefix = title[..separator].Trim();
        var suffix = title[(separator + separatorLength)..].Trim();
        if (prefix.Length < 4 || suffix.Length < 4)
            yield break;

        // A numbered series title or a single name is typically more specific than the subtitle alone.
        var preferPrefix = char.IsDigit(prefix[^1]) || !prefix.Contains(' ');
        yield return preferPrefix ? prefix : suffix;
        if (!string.Equals(prefix, suffix, StringComparison.OrdinalIgnoreCase))
            yield return preferPrefix ? suffix : prefix;
    }
}
