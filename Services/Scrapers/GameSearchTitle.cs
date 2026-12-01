using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace Retromind.Services.Scrapers;

internal static partial class GameSearchTitle
{
    private static readonly HashSet<string> RomExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".7z", ".a26", ".adf", ".bin", ".ccd", ".chd", ".cia", ".cue", ".d64", ".fds", ".gb", ".gba",
        ".gbc", ".gcm", ".gdi", ".gen", ".iso", ".m3u", ".md", ".n64", ".nds", ".nes", ".nsp", ".pce",
        ".rom", ".sfc", ".sg", ".smc", ".sms", ".tap", ".v64", ".wad", ".wbfs", ".wsc", ".xci",
        ".z64", ".zip", ".3ds"
    };

    [GeneratedRegex(@"\s*(?:\((?<tag>[^()]*)\)|\[(?<tag>[^\[\]]*)\])$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingTag();

    [GeneratedRegex(@"^(?:USA|US|Europe|EUR|Japan|JPN|World|Asia|Australia|Brazil|Canada|China|France|Germany|Italy|Korea|Netherlands|Spain|Sweden|Taiwan|UK|Ukraine|Russia|Scandinavia|PAL|NTSC)(?:\s*[,/+&-]\s*(?:USA|US|Europe|EUR|Japan|JPN|World|Asia|Australia|Brazil|Canada|China|France|Germany|Italy|Korea|Netherlands|Spain|Sweden|Taiwan|UK|Ukraine|Russia|Scandinavia|PAL|NTSC))*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Regions();

    [GeneratedRegex(@"^(?:en|fr|de|es|it|ja|ko|zh|nl|pt|sv|no|da|fi|ru|pl|cs|hu|tr|uk)(?:\s*,\s*(?:en|fr|de|es|it|ja|ko|zh|nl|pt|sv|no|da|fi|ru|pl|cs|hu|tr|uk))+$",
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
            if (!release.Success && !Regions().IsMatch(tag) && !Languages().IsMatch(tag) && !TechnicalTag().IsMatch(tag) &&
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
