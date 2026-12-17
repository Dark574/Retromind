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

    internal static string? FirstMissingNumber(string entryPoint, IEnumerable<string> parts)
    {
        var stem = Path.GetFileNameWithoutExtension(entryPoint);
        var numbers = parts.Where(IsBin).Select(name => Path.GetFileNameWithoutExtension(name))
            .Where(name => name.StartsWith(stem + "-", FileSystemPathIdentity.Comparison))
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

    internal static int? PartNumber(string entryPoint, string part)
    {
        var prefix = Path.GetFileNameWithoutExtension(entryPoint) + "-";
        var stem = Path.GetFileNameWithoutExtension(part);
        return IsBin(part) && stem.StartsWith(prefix, FileSystemPathIdentity.Comparison) &&
            int.TryParse(stem.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            number > 0 ? number : null;
    }
}
