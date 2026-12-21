using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Retromind.ViewModels;

internal static partial class LocalArchiveImportSuggestions
{
    internal static (string Name, string? Version) FromPath(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var name = InstallerSuffix().Replace(InstallerPrefix().Replace(stem, ""), "");
        string? version = null;
        var match = TrailingVersion().Match(name);
        if (match.Success && match.Index > 0)
        {
            version = match.Groups["version"].Value;
            if (match.Groups["suffix"].Success)
                version += " " + match.Groups["suffix"].Value;
            name = name[..match.Index];
        }

        name = name.Replace('_', ' ').Trim(' ', '-', '.');
        name = CamelCaseBoundary().Replace(name, " ");
        name = RepeatedSpaces().Replace(name, " ");
        if (string.IsNullOrWhiteSpace(name) || InstallerWord().IsMatch(name))
            name = Path.GetFileName(Path.GetDirectoryName(path)) ?? stem;
        if (string.IsNullOrWhiteSpace(name)) name = stem;
        if (name == name.ToLowerInvariant())
            name = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name);
        if (name.Length > 256) name = name[..256];
        return (name, version);
    }

    [GeneratedRegex(@"^(?:setup|installer|install)[_\-. ]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InstallerPrefix();
    [GeneratedRegex(@"[_\-. ]+(?:setup|installer|install)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InstallerSuffix();
    [GeneratedRegex(@"[_\- ]+v?(?<version>\d+(?:\.\d+){1,4})(?:[_\- ]+(?<suffix>[A-Za-z][A-Za-z0-9]{0,31}))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingVersion();
    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", RegexOptions.CultureInvariant)]
    private static partial Regex CamelCaseBoundary();
    [GeneratedRegex(@"\s+")]
    private static partial Regex RepeatedSpaces();
    [GeneratedRegex(@"^(?:setup|installer|install)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InstallerWord();
}
