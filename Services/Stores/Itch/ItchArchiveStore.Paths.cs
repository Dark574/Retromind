using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchArchiveStore
{
    private sealed record PathReservation(ItchArchiveReceipt Receipt, EntryIdentity Parent);

    private static string ReservationName(Guid job) => Pending(job) + ".json";
    private static string GenerationName(ItchArchiveReceipt receipt) => Path.GetFileName(Path.GetDirectoryName(receipt.PackagePath))!;

    private static PathReservation? ReadReservation(StoreDirectoryDeletionHelper.DirectoryIdentity root, DownloadJob job, string product)
    {
        var reservation = Read<PathReservation>(root, ReservationName(job.Id), 1024 * 1024);
        if (reservation != null && (!reservation.Parent.IsDirectory || reservation.Receipt?.IsValid != true || !reservation.Receipt.ReadablePath ||
            !MatchesJob(reservation.Receipt, job, product)))
            throw new ItchException(ItchFailure.ArchiveChanged);
        return reservation;
    }

    private static StoreDirectoryDeletionHelper.DirectoryIdentity OpenReservedParent(
        StoreDirectoryDeletionHelper.DirectoryIdentity root, PathReservation reservation)
    {
        var parts = reservation.Receipt.PackagePath.Split('/');
        var parent = root;
        foreach (var part in parts.Take(3))
            parent = OpenGeneration(parent, part) ?? throw new ItchException(ItchFailure.ArchiveChanged);
        if (!ArchiveFileEvidence.SameEntry(reservation.Parent, parent.Entry, ArchiveBinding.Remounted))
            throw new ItchException(ItchFailure.ArchiveChanged);
        return parent;
    }

    private static void ClearReservation(StoreDirectoryDeletionHelper.DirectoryIdentity root, Guid job, ItchArchiveReceipt receipt)
    {
        using var handle = new DirectoryHandle(root.Path, root.Entry);
        var name = ReservationName(job);
        if (handle.ObserveFile(name) is not { } stamp) return;
        if (Read<PathReservation>(root, name, 1024 * 1024)?.Receipt != receipt || handle.ObserveFile(name) != stamp)
            throw new ItchException(ItchFailure.ArchiveChanged);
        handle.RemoveTemporary(name, stamp.Identity);
        handle.Flush();
    }

    private PathReservation ReservePath(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveManifest manifest,
        ItchArchiveReceipt receipt, ItchPackageFile input, DownloadJob job, DownloadSettings settings)
    {
        VerifyRoot(root, job.Itch!.Archive!.Target, settings);
        var games = OpenGeneration(root, "Games") ?? CreateChild(root, "Games");
        var platform = receipt.Platform == "linux" ? "Linux" : "Windows";
        using var rootHandle = new DirectoryHandle(root.Path, root.Entry);
        var reservedPaths = rootHandle.EnumerateNames().Where(name => name.StartsWith(".pending-", StringComparison.Ordinal) &&
            name.EndsWith(".json", StringComparison.Ordinal) && name.Length == 46 && Guid.TryParseExact(name[9..^5], "N", out _))
            .Select(name => Read<PathReservation>(root, name, 1024 * 1024))
            .Where(item => item?.Receipt?.IsValid == true && item.Receipt.ReadablePath)
            .Select(item => item!.Receipt.PackagePath).Concat(manifest.Packages.Select(entry => entry.PackagePath)).ToArray();
        var productNames = reservedPaths.Select(path => path.Split('/')).Where(parts => parts.Length >= 3 &&
            parts[0].Equals("Games", StringComparison.OrdinalIgnoreCase)).Select(parts => parts[1]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        StoreDirectoryDeletionHelper.DirectoryIdentity? product = null;
        foreach (var previous in manifest.Packages.Where(entry => entry.ReadablePath && entry.ProductKey == receipt.ProductKey))
        {
            // Reuse a folder only through a registered, still bound generation.
            try
            {
                var located = Locate(root, previous);
                var binding = manifest.FileBindings?.GetValueOrDefault(previous.Generation);
                if (binding == null || !ArchiveFileEvidence.SameEntry(binding.Parent, located.Directory.Entry, ArchiveBinding.Remounted) ||
                    Read<ItchArchiveReceipt>(located.Directory, ReceiptName, 1024 * 1024) != previous) continue;
                var existing = OpenGeneration(games, previous.PackagePath.Split('/')[1]);
                if (existing == null) continue;
                // A foreign or replaced platform folder cannot be adopted by its name.
                using var owner = new DirectoryHandle(existing.Value.Path, existing.Value.Entry);
                if (owner.EnumerateNames().Any(name => name.Equals(platform, StringComparison.OrdinalIgnoreCase)) &&
                    previous.Platform != receipt.Platform) continue;
                product = existing;
                break;
            }
            catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException) { }
        }
        product ??= CreateChild(games, FreeName(games, SafeName(receipt.Title, "Game"), productNames.Contains));
        var parent = OpenGeneration(product.Value, platform) ?? CreateChild(product.Value, platform);
        var version = receipt.ManualVersion ?? receipt.Evidence.Offer.Version ?? (receipt.BuildId is { } build ? $"Build {build}" : "Package");
        var prefix = Path.GetRelativePath(root.Path, parent.Path).Replace(Path.DirectorySeparatorChar, '/');
        var reserved = reservedPaths.Select(path => Path.GetDirectoryName(path)!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var generation = FreeName(parent, SafeName(version, "Package"), name => reserved.Contains(prefix + "/" + name));
        var filename = PackageName(receipt, job.Itch.LocalSource != null ? Path.GetFileName(input.FilePath) : receipt.Evidence.Offer.Filename);
        var entry = receipt with { ReadablePath = true, PackagePath = $"{prefix}/{generation}/{filename}" };
        if (!entry.IsValid) throw new ItchException(ItchFailure.InvalidPackage);
        var reservation = new PathReservation(entry, parent.Entry);
        var temporary = ".retromind-reservation-" + Guid.NewGuid().ToString("N");
        EntryIdentity? identity = null;
        try
        {
            using (var stream = rootHandle.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var created))
            {
                identity = created;
                System.Text.Json.JsonSerializer.Serialize(stream, reservation);
                stream.Flush(flushToDisk: true);
            }
            VerifyRoot(root, job.Itch.Archive.Target, settings);
            rootHandle.PublishNew(temporary, identity.Value, ReservationName(job.Id));
            identity = null;
            rootHandle.Flush();
            return reservation;
        }
        finally
        {
            if (identity is { } leftover) rootHandle.RemoveTemporary(temporary, leftover);
        }
    }

    private static void ValidateReadablePaths(ItchArchiveManifest manifest)
    {
        var products = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var generations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var receipt in manifest.Packages.Where(package => package.ReadablePath))
        {
            var product = receipt.PackagePath.Split('/')[1];
            if (products.TryGetValue(product, out var owner) && owner != receipt.ProductKey ||
                !generations.Add(Path.GetDirectoryName(receipt.PackagePath)!))
                throw new ItchException(ItchFailure.ArchiveChanged);
            products[product] = receipt.ProductKey;
        }
        foreach (var receipt in manifest.Packages.Where(package => package.InPlace))
        {
            for (var parent = Path.GetDirectoryName(receipt.PackagePath); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (generations.Contains(parent)) throw new ItchException(ItchFailure.ArchiveChanged);
        }
    }

    private static string SafeName(string name, string fallback) => ItchDownloadPlan.SanitizeInstallName(name, fallback, 180);

    private static string PackageName(ItchArchiveReceipt receipt, string? original)
    {
        var fallback = ItchArchiveMetadata.FileName(receipt.Format);
        if (string.IsNullOrWhiteSpace(original) || original.Contains('/') || original.Contains('\\') ||
            ItchArchiveMetadata.PackageSuffix(original, receipt.Format) is not { } suffix) return fallback;
        var stem = SafeName(original[..^suffix.Length], "Package");
        return stem + original[^suffix.Length..];
    }

    private static string FreeName(StoreDirectoryDeletionHelper.DirectoryIdentity parent, string desired, Func<string, bool>? reserved = null)
    {
        using var handle = new DirectoryHandle(parent.Path, parent.Entry);
        var names = handle.EnumerateNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = 1; index <= 10000; index++)
        {
            var name = index == 1 ? desired : $"{desired} ({index})";
            if (!names.Contains(name) && reserved?.Invoke(name) != true) return name;
        }
        throw new ItchException(ItchFailure.TargetOccupied);
    }
}
