using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchArchiveStore
{
    internal enum Availability { Available, Missing, Unassessable }

    internal sealed record Entry(ItchArchiveTarget Target, ItchArchiveReceipt Receipt, bool Available)
    {
        internal Availability Local { get; init; } = Available ? Availability.Available : Availability.Unassessable;
        internal RemovalCatalog? Catalog { get; init; }
        internal bool RemovalPending => Catalog?.Manifest.Removal?.Selection.Key.Package == Receipt.Generation.ToString("N");
        internal ItchArchiveAssociation Association => Catalog?.Manifest.Associations?.GetValueOrDefault(Receipt.Generation) ?? Receipt.OriginalAssociation;
        internal string ProductKey => Receipt.ProductKey;
        internal string DisplayProductKey => Association.GameId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ProductKey;
        internal ItchArchivedSource Source => new(Target, Receipt.Generation, Receipt.Sha256, Receipt.Origin, ProductKey,
            Receipt.Origin == ItchArchiveOrigin.Manual ? Association.GameId : null, Receipt.DisplayVersion);

        internal ItchPackageSelection Selection => new(0, Guid.Empty,
            new(Receipt.UploadId, Receipt.BuildId, Path.GetFileName(Receipt.PackagePath), Receipt.Length,
                Receipt.DisplayVersion, Receipt.Platform == "linux", Receipt.Platform == "windows",
                ItchUploadStatus.Ready, Receipt.Evidence.Offer.DisplayName, Receipt.Evidence.Offer.Channel),
            Receipt.Platform);
    }

    internal Entry[] List(DownloadSettings settings, long? gameId = null, CancellationToken ct = default) =>
        ListProduct(settings, gameId?.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);

    internal Entry[] ListProduct(DownloadSettings settings, string? product = null, CancellationToken ct = default, bool includeAssociated = false)
    {
        var (directory, target) = ReadTarget(settings);
        using var root = new DirectoryHandle(directory.Path, directory.Entry);
        using var lease = ReaderLease(directory, exclusive: false);
        var manifest = ReadManifest(directory, target.Id, out var stamp, out var journalStamp,
            initialize: false, allowRemoval: true);
        if (root.ObserveFile(ManifestName) != stamp) throw new ItchException(ItchFailure.ArchiveChanged);
        var catalog = stamp is { } known ? MakeRemovalCatalog(manifest, known, journalStamp) : null;
        return manifest.Packages
            .Where(receipt => product == null || receipt.ProductKey == product ||
                includeAssociated && receipt.Origin == ItchArchiveOrigin.Manual &&
                ItchArchiveMetadata.ProviderId(product) is { } providerId && AssociationFor(manifest, receipt).GameId == providerId)
            .OrderByDescending(receipt => receipt.ArchivedAt)
            .Select(receipt =>
            {
                ct.ThrowIfCancellationRequested();
                var local = ObserveAvailability(directory, receipt);
                return new Entry(target, receipt, local == Availability.Available) { Local = local, Catalog = catalog };
            }).ToArray();
    }

    internal string ResolvePackageFolder(DownloadSettings settings, Entry entry)
    {
        var root = Open(entry.Target, settings);
        if (!ReadManifest(root, entry.Target.Id, initialize: false).Packages.Contains(entry.Receipt))
            throw new ItchException(ItchFailure.ArchiveChanged);
        return Locate(root, entry.Receipt).Directory.Path;
    }

    internal (ItchPackageFile Input, ItchLocalPackage Package) OpenSource(ItchArchivedSource source,
        long gameId, long? upload, long? build, string platform, DownloadSettings settings) =>
        OpenSource(source, gameId.ToString(System.Globalization.CultureInfo.InvariantCulture), upload, build, platform, settings);

    internal (ItchPackageFile Input, ItchLocalPackage Package) OpenSource(ItchArchivedSource source,
        string product, long? upload, long? build, string platform, DownloadSettings settings)
    {
        var root = Open(source.Target, settings);
        var lease = ReaderLease(root, exclusive: false);
        try
        {
            var receipt = ReadManifest(root, source.Target.Id, initialize: false).Packages
                .FirstOrDefault(entry => entry.Generation == source.Generation);
            if (receipt == null || receipt.ProductKey != (source.Product ?? product) ||
                receipt.ProductKey != product && (receipt.Origin != ItchArchiveOrigin.Manual ||
                    source.AssociatedGame == null || source.AssociatedGame != ItchArchiveMetadata.ProviderId(product)) || receipt.UploadId != upload || receipt.BuildId != build ||
                receipt.Platform != platform || receipt.Sha256 != source.Sha256 || receipt.Origin != source.Origin)
                throw new ItchException(ItchFailure.ArchiveChanged);
            var located = Locate(root, receipt);
            var input = ItchPackageFile.Open(located.Directory, Path.GetFileName(receipt.PackagePath), manual: true, verifyArchive: () =>
            {
                VerifyRoot(root, source.Target, settings);
                if (!ReadManifest(root, source.Target.Id, initialize: false).Packages.Contains(receipt))
                    throw new ItchException(ItchFailure.ArchiveChanged);
            }, archiveLease: lease);
            return (input, receipt.Package);
        }
        catch { lease.Dispose(); throw; }
    }

    private async Task<Published?> AdoptOrFindDuplicateAsync(StoreDirectoryDeletionHelper.DirectoryIdentity root, DownloadJob job,
        ItchPackageFile input, ItchArchiveManifest manifest, ItchArchiveReceipt receipt, DownloadSettings settings, CancellationToken ct)
    {
        var order = job.Itch!.Archive!;
        var inside = StoreMutationSafety.Contains(root.Path, input.FilePath);
        var relative = inside ? Path.GetRelativePath(root.Path, input.FilePath) : null;
        var duplicates = manifest.Packages.Where(entry => entry.Sha256 == receipt.Sha256 ||
            relative != null && FileSystemPathIdentity.Equals(entry.PackagePath, relative)).ToArray();
        if (duplicates.Any(entry => entry.Sha256 != receipt.Sha256 || entry.Platform != receipt.Platform ||
            !SameAssignment(entry)))
            throw new ItchException(ItchFailure.ArchiveAssociationConflict);
        if (duplicates.FirstOrDefault() is { } duplicate)
        {
            var found = Locate(root, duplicate);
            var verified = await VerifyPackageAsync(found.Directory, duplicate, ct).ConfigureAwait(false);
            input.Verify();
            VerifyRoot(root, order.Target, settings);
            Register(root, order, manifest, duplicate, settings, new(verified, found.Directory.Entry));
            return found;
        }

        if (!inside)
            return null;
        if (!ItchArchiveMetadata.IsAdoptablePath(relative))
            throw new ItchException(ItchFailure.ArchiveChanged);

        var adopted = receipt with { PackagePath = relative!, InPlace = true };
        var located = Locate(root, adopted);
        input.Verify();
        ct.ThrowIfCancellationRequested();
        Register(root, order, manifest, adopted, settings, new(input.Stamp, located.Directory.Entry));
        return located;

        bool SameAssignment(ItchArchiveReceipt entry) => entry.ProductKey == receipt.ProductKey &&
            AssociationFor(manifest, entry).GameId == receipt.GameId && AssociationFor(manifest, entry).UploadId == receipt.UploadId &&
            AssociationFor(manifest, entry).BuildId == receipt.BuildId ||
            // A repeated import of the exact same unbound file under the same title
            // can reuse its existing local identity; conflicting assignments still fail.
            receipt.GameId == null && entry.Origin == ItchArchiveOrigin.Manual &&
            AssociationFor(manifest, entry).GameId == null && entry.Title == receipt.Title &&
            !manifest.Packages.Any(package => package.ProductKey == receipt.ProductKey);
    }

    internal ItchArchiveAssociation AssociationFor(ItchArchiveManifest manifest, ItchArchiveReceipt receipt) =>
        manifest.Associations?.GetValueOrDefault(receipt.Generation) ?? receipt.OriginalAssociation;

    internal void SetAssociation(DownloadSettings settings, Entry selected, ItchArchiveAssociation association, bool confirmMerge)
    {
        if (selected.Receipt.Origin != ItchArchiveOrigin.Manual || !association.IsValid)
            throw new ItchException(ItchFailure.ArchiveAssociationConflict);
        var root = Open(selected.Target, settings);
        using var lease = Lock(root);
        using var readers = ReaderLease(root, exclusive: true);
        var manifest = ReadManifest(root, selected.Target.Id, initialize: false);
        if (!manifest.Packages.Contains(selected.Receipt) || AssociationFor(manifest, selected.Receipt) != selected.Association)
            throw new ItchException(ItchFailure.ArchiveChanged);
        if (association == selected.Association) return;
        if (association.GameId != null && !confirmMerge && manifest.Packages.Any(package =>
            package.ProductKey != selected.ProductKey && AssociationFor(manifest, package).GameId == association.GameId))
            throw new ItchException(ItchFailure.ArchiveAssociationConflict);
        var bindings = manifest.Associations == null ? new Dictionary<Guid, ItchArchiveAssociation>() : new(manifest.Associations);
        if (association == selected.Receipt.OriginalAssociation) bindings.Remove(selected.Receipt.Generation);
        else bindings[selected.Receipt.Generation] = association;
        VerifyRoot(root, selected.Target, settings);
        WriteManifest(root, manifest with { Version = ManifestVersion, Associations = bindings.Count == 0 ? null : bindings });
    }

    private static Availability ObserveAvailability(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveReceipt receipt)
    {
        try { _ = Locate(root, receipt); return Availability.Available; }
        catch (ItchException ex) when (ex.Failure == ItchFailure.LocalSourceUnavailable) { return Availability.Missing; }
        catch (ItchException) { return Availability.Unassessable; }
    }

    private static Published Locate(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveReceipt receipt)
    {
        var path = Path.Combine(root.Path, receipt.PackagePath);
        var parent = Path.GetDirectoryName(path)!;
        try
        {
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, parent);
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(parent);
            if (directory.Entry.MountId != root.Entry.MountId ||
                StoreDirectoryDeletionHelper.ReadRegularChild(directory, path, singleLink: true) == null)
                throw new ItchException(ItchFailure.LocalSourceUnavailable);
            using var handle = new LinuxFileSystemHelper.DirectoryHandle(directory.Path, directory.Entry);
            if (handle.ObserveFile(Path.GetFileName(path))?.Size != receipt.Length)
                throw new ItchException(ItchFailure.LocalSourceChanged);
            return new(directory, receipt);
        }
        catch (DirectoryNotFoundException) { throw new ItchException(ItchFailure.LocalSourceUnavailable); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ItchException(ItchFailure.LocalSourceChanged);
        }
    }
}
