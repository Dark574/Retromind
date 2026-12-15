using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

// Filename evidence describes a candidate set. Only package receipts can prove its contents.
internal static class GogArchiveInstallerParts
{
    internal static bool IsPart(string name) => Path.GetExtension(name).Equals(".bin", StringComparison.OrdinalIgnoreCase);

    internal static bool IsWindowsEntry(string name) => Path.GetExtension(name).Equals(".exe", StringComparison.OrdinalIgnoreCase);

    internal static ILookup<string, string> IndexEntryPoints(IEnumerable<string> names) =>
        names.Where(name => GogArchiveInventory.LooksLikeInstaller(name) && !IsPart(name))
            .Distinct(FileSystemPathIdentity.Comparer)
            .ToLookup(name => Path.GetFileNameWithoutExtension(name), FileSystemPathIdentity.Comparer);

    internal static string[] NameOwners(ILookup<string, string> entries, string part)
    {
        var exact = Path.GetFileNameWithoutExtension(part);
        var numbered = GogArchiveImportNames.PartStem(part);
        // A numbered part can also match another entry point exactly. Preserve both possibilities.
        return (FileSystemPathIdentity.Equals(exact, numbered) ? entries[exact] : entries[exact].Concat(entries[numbered]))
            .Take(2).ToArray();
    }

    internal static bool HasNumberingGap(string entryPoint, IEnumerable<string> parts) =>
        FirstMissingNumber(entryPoint, parts) != null;

    internal static string? FirstMissingNumber(string entryPoint, IEnumerable<string> parts)
    {
        var stem = Path.GetFileNameWithoutExtension(entryPoint);
        var numbers = parts.Where(IsPart).Select(name => Path.GetFileNameWithoutExtension(name))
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
}
