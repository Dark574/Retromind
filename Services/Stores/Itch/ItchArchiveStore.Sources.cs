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
        internal ItchArchiveManifest? Snapshot { get; init; }
        private ItchArchiveManifest? Manifest => Catalog?.Manifest ?? Snapshot;
        internal bool RemovalPending => Manifest?.Removal?.Selection.Key.Package == Receipt.Generation.ToString("N");
        internal ItchArchiveAssociation Association => Manifest?.Associations?.GetValueOrDefault(Receipt.Generation) ?? Receipt.OriginalAssociation;
        internal string ProductKey => Receipt.ProductKey;
        internal string DisplayProductKey => Association.GameId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ProductKey;
        internal string? ManualVersion => VersionFor(Manifest, Receipt);
        internal string? ProviderVersion => Receipt.Evidence.Offer.Version ?? Association.Offer?.Version;
        internal string? DisplayVersion => ManualVersion ?? ProviderVersion;
        internal ItchArchiveObservation? Observation => Manifest?.Observations?.GetValueOrDefault(Receipt.Generation);
        internal long? DisplayBuild => Receipt.BuildId ?? Association.BuildId;
        internal ItchArchivedSource Source => new(Target, Receipt.Generation, Receipt.Sha256, Receipt.Origin, ProductKey,
            Receipt.Origin == ItchArchiveOrigin.Manual ? Association.GameId : null, ManualVersion, ProviderVersion);

        internal ItchPackageSelection Selection => new(0, Guid.Empty,
            new(Receipt.UploadId, Receipt.BuildId, Path.GetFileName(Receipt.PackagePath), Receipt.Length,
                DisplayVersion, Receipt.Platform == "linux", Receipt.Platform == "windows",
                ItchUploadStatus.Ready, Receipt.Evidence.Offer.DisplayName, Receipt.Evidence.Offer.Channel, Html: Receipt.Platform == ItchPlatform.Browser),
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
                var local = ObserveAvailability(directory, receipt, manifest.FileBindings?.GetValueOrDefault(receipt.Generation));
                return new Entry(target, receipt, local == Availability.Available) { Local = local, Catalog = catalog };
            }).ToArray();
    }

    internal (ItchArchiveTarget Target, FileStamp Stamp, ItchArchiveManifest Manifest)? ReadVersionCatalog(
        DownloadSettings settings, (ItchArchiveTarget Target, FileStamp Stamp)? previous)
    {
        var (directory, target) = ReadTarget(settings);
        using var root = new DirectoryHandle(directory.Path, directory.Entry);
        using var lease = ReaderLease(directory, exclusive: false);
        var stamp = root.ObserveFile(ManifestName) ?? throw new ItchException(ItchFailure.ArchiveChanged);
        if (previous == (target, stamp)) return null;
        var manifest = ReadManifest(directory, target.Id, out var observed, out _, initialize: false, allowRemoval: true);
        if (observed != stamp || root.ObserveFile(ManifestName) != stamp)
            throw new ItchException(ItchFailure.ArchiveChanged);
        return (target, stamp, manifest);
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
            var manifest = ReadManifest(root, source.Target.Id, initialize: false);
            var receipt = manifest.Packages.FirstOrDefault(entry => entry.Generation == source.Generation);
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
            var package = receipt.Package;
            if (package.InstalledUpload != null && manifest.Observations?.GetValueOrDefault(receipt.Generation) is { } observation)
                package = package with { InstalledUpload = ItchInstalledUpload.FromArchive(observation.Evidence, observation.BuildId) };
            return (input, package with { DisplayVersion = VersionFor(manifest, receipt), ArchiveGeneration = receipt.Generation });
        }
        catch { lease.Dispose(); throw; }
    }

    private async Task<Published?> AdoptOrFindDuplicateAsync(StoreDirectoryDeletionHelper.DirectoryIdentity root, DownloadJob job,
        ItchPackageFile input, ItchArchiveManifest manifest, ItchArchiveReceipt receipt, DownloadSettings settings, CancellationToken ct)
    {
        var order = job.Itch!.Archive!;
        var inside = order.Import && StoreMutationSafety.Contains(root.Path, input.FilePath);
        var relative = inside ? Path.GetRelativePath(root.Path, input.FilePath) : null;
        var productExists = manifest.Packages.Any(entry => entry.ProductKey == receipt.ProductKey);
        foreach (var candidate in manifest.Packages)
        {
            var samePath = relative != null && FileSystemPathIdentity.Equals(candidate.PackagePath, relative);
            var sameContent = candidate.Sha256 == receipt.Sha256 && candidate.Length == receipt.Length &&
                candidate.Format == receipt.Format && candidate.Platform == receipt.Platform;
            if (!sameContent || !SameAssignment(candidate, samePath))
            {
                if (samePath) throw new ItchException(ItchFailure.ArchiveAssociationConflict);
                continue;
            }
            Published found;
            FileStamp verified;
            try
            {
                (found, verified) = await VerifyPublishedSourceAsync(root, manifest, candidate, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException)
            {
                if (samePath) throw;
                continue;
            }
            input.Verify();
            VerifyRoot(root, order.Target, settings);
            var observation = receipt.Origin == ItchArchiveOrigin.Manual ? null : new ItchArchiveObservation(receipt.BuildId, receipt.Evidence);
            var updated = Register(root, order, manifest, candidate, settings, new(verified, found.Directory.Entry), observation);
            return found with { ManualVersion = VersionFor(manifest, candidate), CleanupPending = updated.Cleanup != null };
        }

        if (!inside) return null;
        if (!ItchArchiveMetadata.IsAdoptablePath(relative) || manifest.Packages.Any(entry => !entry.InPlace &&
            StoreMutationSafety.Contains(Path.GetDirectoryName(Path.Combine(root.Path, entry.PackagePath))!, input.FilePath)) ||
            ReadSearchReservations(settings, root.Entry, ct).Any(reservation =>
                StoreMutationSafety.Contains(Path.Combine(root.Path, reservation.Folder), input.FilePath)))
            throw new ItchException(ItchFailure.ArchiveChanged);

        var adopted = receipt with { PackagePath = relative!, InPlace = true, ReadablePath = false };
        var located = Locate(root, adopted);
        input.Verify();
        ct.ThrowIfCancellationRequested();
        Register(root, order, manifest, adopted, settings, new(input.Stamp, located.Directory.Entry));
        return located;

        bool SameAssignment(ItchArchiveReceipt entry, bool samePath)
        {
            if (receipt.Origin == ItchArchiveOrigin.Manual)
            {
                var association = AssociationFor(manifest, entry);
                return entry.Origin == ItchArchiveOrigin.Manual && association.GameId == receipt.GameId &&
                    association.UploadId == receipt.UploadId && association.BuildId == receipt.BuildId &&
                    (entry.ProductKey == receipt.ProductKey || samePath && !productExists && receipt.GameId == null && entry.Title == receipt.Title);
            }
            return entry.Origin == receipt.Origin && entry.ProductKey == receipt.ProductKey && entry.GameId == receipt.GameId &&
                entry.UploadId == receipt.UploadId && entry.Evidence.Offer.Channel == receipt.Evidence.Offer.Channel &&
                (manifest.Observations?.GetValueOrDefault(entry.Generation)?.Evidence.Offer ?? entry.Evidence.Offer)
                    .MatchesArchitecture(receipt.Evidence.Offer, receipt.Platform);
        }
    }

    private static async Task<(Published Source, FileStamp Stamp)> VerifyPublishedSourceAsync(
        StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveManifest manifest, ItchArchiveReceipt candidate, CancellationToken ct)
    {
        var found = Locate(root, candidate, out var stamp);
        if (!candidate.InPlace && Read<ItchArchiveReceipt>(found.Directory, ReceiptName, 1024 * 1024) != candidate)
            throw new ItchException(ItchFailure.ArchiveChanged);
        var binding = manifest.FileBindings?.GetValueOrDefault(candidate.Generation);
        var verified = binding == new ItchArchiveFileBinding(stamp, found.Directory.Entry)
            ? stamp : await VerifyPackageAsync(found.Directory, candidate, ct).ConfigureAwait(false);
        return (found, verified);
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
        if ((association with { Revision = null }) == (selected.Association with { Revision = null })) return;
        if (association.GameId != null && !confirmMerge && manifest.Packages.Any(package =>
            package.ProductKey != selected.ProductKey && AssociationFor(manifest, package).GameId == association.GameId))
            throw new ItchException(ItchFailure.ArchiveAssociationConflict);
        var bindings = manifest.Associations == null ? new Dictionary<Guid, ItchArchiveAssociation>() : new(manifest.Associations);
        // A confirmed change, including clearing or returning to an earlier
        // assignment, retires the prior comparison basis.
        bindings[selected.Receipt.Generation] = association with { Revision = Guid.NewGuid() };
        VerifyRoot(root, selected.Target, settings);
        WriteManifest(root, manifest with { Version = ManifestVersion, Associations = bindings.Count == 0 ? null : bindings });
    }

    private static string? VersionFor(ItchArchiveManifest? manifest, ItchArchiveReceipt receipt) =>
        manifest?.VersionOverrides != null && manifest.VersionOverrides.TryGetValue(receipt.Generation, out var version)
            ? version : receipt.ManualVersion;

    internal RemovalCatalog SetVersion(DownloadSettings settings, Entry selected, string? value)
    {
        var version = ItchArchiveMetadata.NormalizeVersion(value);
        var root = Open(selected.Target, settings);
        using var lease = Lock(root);
        var manifest = ReadManifest(root, selected.Target.Id, out var stamp, out var journalStamp, initialize: false);
        if (!manifest.Packages.Contains(selected.Receipt) || VersionFor(manifest, selected.Receipt) != selected.ManualVersion)
            throw new ItchException(ItchFailure.ArchiveChanged);
        if (version == selected.ManualVersion) return MakeRemovalCatalog(manifest, stamp!.Value, journalStamp);
        var versions = manifest.VersionOverrides == null ? new Dictionary<Guid, string?>() : new(manifest.VersionOverrides);
        if (version == selected.Receipt.ManualVersion) versions.Remove(selected.Receipt.Generation);
        else versions[selected.Receipt.Generation] = version;
        VerifyRoot(root, selected.Target, settings);
        manifest = manifest with { Version = ManifestVersion, VersionOverrides = versions.Count == 0 ? null : versions };
        WriteManifest(root, manifest);
        using var handle = new DirectoryHandle(root.Path, root.Entry);
        return MakeRemovalCatalog(manifest, handle.ObserveFile(ManifestName)!.Value, journalStamp);
    }

    private static Availability ObserveAvailability(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveReceipt receipt, ItchArchiveFileBinding? binding)
    {
        try
        {
            var located = Locate(root, receipt, out var stamp);
            if (binding != null && (!ArchiveFileEvidence.SameEntry(binding.Parent, located.Directory.Entry, ArchiveBinding.Remounted) ||
                !new ArchiveFileEvidence(binding.Stamp, true).Matches(stamp, ArchiveBinding.Remounted))) return Availability.Unassessable;
            return Availability.Available;
        }
        catch (ItchException ex) when (ex.Failure == ItchFailure.LocalSourceUnavailable) { return Availability.Missing; }
        catch (ItchException) { return Availability.Unassessable; }
    }

    private static Published Locate(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveReceipt receipt) => Locate(root, receipt, out _);

    private static Published Locate(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveReceipt receipt, out FileStamp stamp)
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
            if (handle.ObserveFile(Path.GetFileName(path)) is not { } observed || observed.Size != receipt.Length)
                throw new ItchException(ItchFailure.LocalSourceChanged);
            stamp = observed;
            return new(directory, receipt);
        }
        catch (DirectoryNotFoundException) { throw new ItchException(ItchFailure.LocalSourceUnavailable); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ItchException(ItchFailure.LocalSourceChanged);
        }
    }
}
