using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Retromind.Helpers;

namespace Retromind.Services.LocalInstall;

internal static class InstallerPartNames
{
    internal static bool IsBin(string name) => Path.GetExtension(name).Equals(".bin", StringComparison.OrdinalIgnoreCase);

    internal static string PartStem(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var separator = stem.LastIndexOf('-');
        if (separator >= 0 && separator < stem.Length - 1 &&
            stem.AsSpan(separator + 1).IndexOfAnyExceptInRange('0', '9') < 0)
            return stem[..separator];
        return stem;
    }

    internal static (string Name, bool Suggested)[] MatchCompanions(string entryPoint, IEnumerable<string> names)
    {
        var stem = Path.GetFileNameWithoutExtension(entryPoint);
        var entries = names.Where(path => path != entryPoint && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.Ordinal);
        var candidates = names.Where(IsBin).Select(part =>
        {
            var exact = Path.GetFileNameWithoutExtension(part);
            var numbered = PartStem(part);
            return (Name: part, Matches: exact == stem || numbered == stem,
                Suggested: !(stem != exact && entries.Contains(exact) || stem != numbered && entries.Contains(numbered)));
        }).Where(part => part.Matches).ToArray();
        return candidates.GroupBy(part => PartNumber(entryPoint, part.Name)).SelectMany(group =>
            group.Select(part => (part.Name, part.Suggested && (group.Key == null || group.Count() == 1))))
            .OrderBy(part => part.Name, StringComparer.Ordinal).ToArray();
    }

    internal static string? FirstMissingNumber(string entryPoint, IEnumerable<string> parts, bool ignoreCase = false)
    {
        var stem = Path.GetFileNameWithoutExtension(entryPoint);
        var numbers = parts.Where(IsBin).Select(name => Path.GetFileNameWithoutExtension(name))
            .Where(name => name.StartsWith(stem + "-", ignoreCase ? StringComparison.OrdinalIgnoreCase : FileSystemPathIdentity.Comparison))
            .Select(name => int.TryParse(name.AsSpan(stem.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number : 0)
            .Order();
        var expected = 1;
        foreach (var number in numbers)
        {
            if (number != expected)
                return $"{stem}-{expected.ToString(CultureInfo.InvariantCulture)}.bin";
            expected++;
        }
        return null;
    }

    internal static int? PartNumber(string entryPoint, string part, bool ignoreCase = false)
    {
        var prefix = Path.GetFileNameWithoutExtension(entryPoint) + "-";
        var stem = Path.GetFileNameWithoutExtension(part);
        return IsBin(part) && stem.StartsWith(prefix, ignoreCase ? StringComparison.OrdinalIgnoreCase : FileSystemPathIdentity.Comparison) &&
            int.TryParse(stem.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            number > 0 ? number : null;
    }
}
