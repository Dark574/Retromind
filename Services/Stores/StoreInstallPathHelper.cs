using System.IO;
using Retromind.Helpers;

namespace Retromind.Services.Stores;

/// <summary>
/// Stores install roots portably when possible and resolves them against DataRoot.
/// The contract is shared by store integrations even though their installers differ.
/// </summary>
internal static class StoreInstallPathHelper
{
    internal static string ToStoredPath(string installPath, bool preferPortablePath, string? dataRoot = null)
    {
        if (string.IsNullOrWhiteSpace(installPath))
            return string.Empty;

        var trimmed = installPath.Trim();
        if (!preferPortablePath)
            return trimmed;

        if (dataRoot != null)
            return StoreMutationSafety.Contains(dataRoot, trimmed) ? Path.GetRelativePath(dataRoot, trimmed) : trimmed;

        return PortablePathHelper.ConvertPathToPortableIfInsideDataRootPreserveEmpty(trimmed)
               ?? trimmed;
    }

    internal static bool TryResolveStoredPath(string? storedPath, out string fullPath, string? dataRoot = null)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(storedPath))
            return false;

        var trimmed = storedPath.Trim();
        try
        {
            if (Path.IsPathRooted(trimmed))
            {
                fullPath = Path.GetFullPath(trimmed);
                return true;
            }

            if (dataRoot == null)
                return AppPaths.TryResolveDataPathInsideRoot(trimmed, out fullPath);

            var candidate = Path.GetFullPath(trimmed, dataRoot);
            if (!StoreMutationSafety.Contains(dataRoot, candidate))
                return false;
            fullPath = candidate;
            return true;
        }
        catch
        {
            fullPath = string.Empty;
            return false;
        }
    }
}
