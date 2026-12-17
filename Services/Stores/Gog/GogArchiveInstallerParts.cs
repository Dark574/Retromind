using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Helpers;
using Retromind.Services.LocalInstall;

namespace Retromind.Services.Stores.Gog;

// Filename evidence describes a candidate set. Only package receipts can prove its contents.
internal static class GogArchiveInstallerParts
{
    internal static bool IsPart(string name) => InstallerPartNames.IsBin(name);

    internal static bool IsWindowsEntry(string name) => Path.GetExtension(name).Equals(".exe", StringComparison.OrdinalIgnoreCase);

    internal static ILookup<string, string> IndexEntryPoints(IEnumerable<string> names) =>
        names.Where(name => GogArchiveInventory.LooksLikeInstaller(name) && !IsPart(name))
            .Distinct(FileSystemPathIdentity.Comparer)
            .ToLookup(name => Path.GetFileNameWithoutExtension(name), FileSystemPathIdentity.Comparer);

    internal static string[] NameOwners(ILookup<string, string> entries, string part)
    {
        var exact = Path.GetFileNameWithoutExtension(part);
        var numbered = InstallerPartNames.PartStem(part);
        // A numbered part can also match another entry point exactly. Preserve both possibilities.
        return (FileSystemPathIdentity.Equals(exact, numbered) ? entries[exact] : entries[exact].Concat(entries[numbered]))
            .Take(2).ToArray();
    }

    internal static bool HasNumberingGap(string entryPoint, IEnumerable<string> parts) =>
        FirstMissingNumber(entryPoint, parts) != null;

    internal static string? FirstMissingNumber(string entryPoint, IEnumerable<string> parts) =>
        InstallerPartNames.FirstMissingNumber(entryPoint, parts);
}
