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
            {
                if (implicitDestination && !parent.HasDirectoryScope)
                    return new(GogArchiveDirectoryPlanKind.AssignmentRequired);
                return new(GogArchiveDirectoryPlanKind.BaseProduct, parent.RelativePath);
            }
            if (baseProduct == null || baseProduct.Id != product.BaseProductId || baseProduct.BaseProductId != null)
                return new(GogArchiveDirectoryPlanKind.BaseProductNeeded);
            product = baseProduct;
        }

        if (string.IsNullOrWhiteSpace(product.Title))
            return new(GogArchiveDirectoryPlanKind.Unavailable);

        var name = ReadableComponent(product.Title, "Game");
        if (!IsRelativeDirectory(name))
            return new(GogArchiveDirectoryPlanKind.Unavailable);
        var marker = archive.Directory.ReadEntry(GogArchiveVolume.MarkerName, out _);
        var comparison = marker != null &&
            archive.Directory.ReadEntry(GogArchiveVolume.MarkerName.ToUpperInvariant(), out _) == marker
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (IsAvailable(name))
            return new(GogArchiveDirectoryPlanKind.New, name);
        // An implicit install may create an unused name, but cannot select a
        // different name or adopt an occupied legacy folder on the user's behalf.
        if (implicitDestination)
            return new(GogArchiveDirectoryPlanKind.Collision);
        for (var index = 2; index <= 10000; index++)
        {
            var suffixed = $"{name} ({index})";
            if (IsAvailable(suffixed))
                return new(GogArchiveDirectoryPlanKind.New, suffixed);
        }
        return new(GogArchiveDirectoryPlanKind.Collision);

        bool IsAvailable(string candidate) =>
            // The mount itself answers whether the name is occupied, including case-folding.
            archive.Directory.ReadEntry(candidate, out _) == null &&
            !snapshot.Assignments.Any(entry => string.Equals(entry.RelativePath.Split('/')[0], candidate, comparison));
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
