using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal Task<GogArchiveDirectoryPlan> PlanDirectoryAsync(DownloadSettings selection,
        GogArchiveProduct product, GogArchiveProduct? baseProduct = null, CancellationToken ct = default,
        bool implicitDestination = false) =>
        Task.Run(() =>
        {
            try
            {
                using var archive = Open(selection);
                var snapshot = Read(archive);
                if (snapshot.Status is not (GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing))
                    return new GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind.Unavailable);
                if (snapshot.Status == GogArchiveManifestStatus.Missing && HasOrphanedArchiveReceipts(archive, ct))
                    return new GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind.Unavailable);
                var plan = Plan(archive, snapshot, product, baseProduct, implicitDestination);
                archive.Verify();
                return plan;
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                return new GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind.Unavailable);
            }
        }, ct);

    private static GogArchiveDirectoryPlan Plan(Archive archive, GogArchiveManifestSnapshot snapshot,
        GogArchiveProduct product, GogArchiveProduct? baseProduct, bool implicitDestination)
    {
        if (!GogInstallService.IsArchiveProductId(product.Id) ||
            product.BaseProductId != null && (!GogInstallService.IsArchiveProductId(product.BaseProductId) ||
                                               product.BaseProductId == product.Id))
            return new(GogArchiveDirectoryPlanKind.Unavailable);

        var registered = snapshot.Assignments.FirstOrDefault(entry => entry.ProductId == product.Id);
        if (registered != null)
            return new(GogArchiveDirectoryPlanKind.Registered, registered.RelativePath);

        var wantsBase = product.BaseProductId != null;
        if (wantsBase)
        {
            var parent = snapshot.Assignments.FirstOrDefault(entry => entry.ProductId == product.BaseProductId);
            if (parent != null)
                return new(GogArchiveDirectoryPlanKind.BaseProduct, parent.RelativePath);
            if (baseProduct == null || baseProduct.Id != product.BaseProductId || baseProduct.BaseProductId != null)
                return new(GogArchiveDirectoryPlanKind.BaseProductNeeded);
            product = baseProduct;
        }

        if (string.IsNullOrWhiteSpace(product.Title))
            return new(GogArchiveDirectoryPlanKind.Unavailable);

        var name = PrefixPathHelper.SanitizePrefixFolderName(product.Title);
        if (IsReserved(name))
            name = "_" + name;
        var suffixed = $"{name} ({product.Id})";
        if (!IsRelativeDirectory(name) || !IsRelativeDirectory(suffixed))
            return new(GogArchiveDirectoryPlanKind.Unavailable);
        var marker = archive.Directory.ReadEntry(GogArchiveVolume.MarkerName, out _);
        var comparison = marker != null &&
            archive.Directory.ReadEntry(GogArchiveVolume.MarkerName.ToUpperInvariant(), out _) == marker
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (implicitDestination && HasUnassignedEntries(archive, snapshot, StringComparer.FromComparison(comparison)))
            return new(GogArchiveDirectoryPlanKind.AssignmentRequired);
        if (IsAvailable(name))
            return new(GogArchiveDirectoryPlanKind.New, name);
        return IsAvailable(suffixed)
            ? new(GogArchiveDirectoryPlanKind.New, suffixed)
            : new(GogArchiveDirectoryPlanKind.Collision);

        bool IsAvailable(string candidate) =>
            // The mount itself answers whether the name is occupied, including case-folding.
            archive.Directory.ReadEntry(candidate, out _) == null &&
            !snapshot.Assignments.Any(entry => string.Equals(entry.RelativePath.Split('/')[0], candidate, comparison));
    }

    private static bool HasUnassignedEntries(Archive archive, GogArchiveManifestSnapshot snapshot, StringComparer comparer)
    {
        // A legacy game may be stored under a different title. Inspect only the archive root and
        // leave target selection to the user whenever it still contains unassigned folders.
        var directories = snapshot.Assignments.Where(entry => entry.HasDirectoryScope)
            .Select(entry => entry.RelativePath).ToHashSet(comparer);
        var installers = snapshot.Assignments.SelectMany(entry => entry.BoundInstallers)
            .Where(reference => reference.Directory == ".").Select(reference => reference.FileName).ToHashSet(comparer);
        foreach (var name in archive.Directory.EnumerateNames())
        {
            if (IsReserved(name))
                continue;
            var entry = archive.Directory.ReadEntry(name, out _);
            if (entry is { IsDirectory: true } && !directories.Contains(name) ||
                entry is { IsRegularFile: true } && GogArchiveInventory.LooksLikeInstaller(name) && !installers.Contains(name))
                return true;
        }
        return false;
    }

    private static GogArchiveManifestStatus Validate(Archive? archive, GogArchiveManifest manifest)
    {
        var ids = new Dictionary<string, GogArchiveAssignment>(StringComparer.Ordinal);
        var paths = new Dictionary<string, string>(FileSystemPathIdentity.Comparer);
        var directories = new Dictionary<LinuxFileSystemHelper.EntryIdentity, string>();
        var installers = new HashSet<GogArchiveInstallerReference>();
        if (manifest.Assignments.Any(entry => !IsAssignment(entry) || !ids.TryAdd(entry.ProductId, entry) ||
            entry.BoundInstallers.Any(reference => !installers.Add(reference))))
            return GogArchiveManifestStatus.Conflict;
        if (!manifest.IgnoredImports.IsDefaultOrEmpty &&
            !ValidIgnoredImports(manifest.IgnoredImports))
            return GogArchiveManifestStatus.Conflict;

        foreach (var entry in manifest.Assignments)
        {
            var family = entry.BaseProductId ?? entry.ProductId;
            if (entry.BaseProductId != null && ids.TryGetValue(entry.BaseProductId, out var parent) &&
                parent.BaseProductId != null)
                return GogArchiveManifestStatus.Conflict;

            // Only folder-wide assignments claim the entire directory. Set assignments have their own scope.
            if (entry.HasDirectoryScope && !paths.TryAdd(entry.RelativePath, family) && paths[entry.RelativePath] != family)
                return GogArchiveManifestStatus.Conflict;
            if (archive == null)
                continue;

            try
            {
                // A temporarily missing assigned directory retains its mapping. The next explicit
                // assignment has to point at a directory which exists and passes the same checks.
                if (archive.FindDirectory(entry.RelativePath) is { } directory && entry.HasDirectoryScope &&
                    !directories.TryAdd(directory, family) && directories[directory] != family)
                    return GogArchiveManifestStatus.Conflict;
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                return GogArchiveManifestStatus.Conflict;
            }
        }
        return GogArchiveManifestStatus.Ready;
    }

    private static bool IsAssignment(GogArchiveAssignment? entry) =>
        entry != null && GogInstallService.IsArchiveProductId(entry.ProductId) &&
        (entry.ProductTitle == null || entry.ProductTitle.Length <= 512 && !string.IsNullOrWhiteSpace(entry.ProductTitle)) &&
        (entry.BaseProductId == null || GogInstallService.IsArchiveProductId(entry.BaseProductId) &&
                                        entry.BaseProductId != entry.ProductId) &&
        IsRelativeDirectory(entry.RelativePath) && entry.BoundInstallers.All(reference =>
            reference != null && IsRelativeDirectory(reference.Directory) &&
            ContainsDirectory(entry.RelativePath, reference.Directory) && IsReceiptPart(reference.FileName));

    internal static bool IsRelativeDirectory(string? path)
    {
        if (path == ".")
            return true;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Contains('\\') || path.Any(char.IsControl))
            return false;
        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            return false;
        return path.Split('/').All(component => component.Length > 0 && component is not ("." or "..") &&
            !IsReserved(component));
    }

    private static bool IsReserved(string component) =>
        component.StartsWith(".retromind-", StringComparison.OrdinalIgnoreCase) ||
        component.StartsWith(".incoming-", StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(component.AsSpan(".incoming-".Length), "N", out _);
}
