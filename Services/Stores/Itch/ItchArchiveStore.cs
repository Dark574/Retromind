using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchArchiveStore(string dataRoot, Func<string, long?>? availableSpace = null)
{
    internal const string MarkerName = ".retromind-itch-archive-volume.json";
    internal const string ManifestName = ".retromind-itch-archive.json";
    private const string ReceiptName = "receipt.json";
    private const string LockName = ".retromind-itch-archive.lock";
    private const string CopyName = ".package-copy";
    private const string CopyProofName = ".copy-proof.json";
    private const int Version = 1;
    internal const int ManifestVersion = 6;
    private const int AssociationManifestVersion = 5;
    private const int PreviousManifestVersion = 4;
    private static readonly System.Text.Json.JsonSerializerOptions JournalJson = new();
    internal const long MaxManifestBytes = 64 * 1024 * 1024;
    internal const int MaxPackages = 16384;
    private sealed record Marker(int Version, Guid Id);
    private sealed record CopyProof(ulong Inode);
    internal sealed record Published(StoreDirectoryDeletionHelper.DirectoryIdentity Directory, ItchArchiveReceipt Receipt)
    {
        internal string? ManualVersion { get; init; } = Receipt.ManualVersion;
        internal bool CleanupPending { get; init; }
        internal ItchPackageFile OpenPackage() => ItchPackageFile.Open(Directory, Path.GetFileName(Receipt.PackagePath), manual: true);
    }

    internal ItchArchiveTarget Configure(string selectedPath, bool portable, DownloadSettings settings, bool importExisting = false)
    {
        if (!Path.IsPathFullyQualified(selectedPath) || !ItchArchiveMetadata.SafePath(selectedPath))
            throw new ItchException(ItchFailure.ArchiveChanged);
        GameArchiveConfiguration.Validate(settings, dataRoot, DownloadSettings.ItchArchiveFolder);
        if (settings.GameArchiveRoot != null && !FileSystemPathIdentity.Equals(selectedPath,
                GameArchiveConfiguration.Resolve(settings.EffectiveItchArchiveDirectory!, dataRoot)))
            throw new ItchException(ItchFailure.ArchiveChanged);
        var directory = Capture(selectedPath, settings);
        using var root = new DirectoryHandle(directory.Path, directory.Entry);
        if (!importExisting && root.ReadRegularFile(MarkerName) == null && root.EnumerateNames().Any(name => name != LockName))
            throw new ItchException(ItchFailure.TargetOccupied);
        using var lease = Lock(directory);
        var marker = Read<Marker>(directory, MarkerName);
        if (marker == null)
        {
            if (!importExisting && root.EnumerateNames().Any(name => name != LockName))
                throw new ItchException(ItchFailure.TargetOccupied);
            marker = new(Version, Guid.NewGuid());
            if (root.ReadEntry(ManifestName, out _) != null)
            {
                // Finish a confirmed initialization interrupted between writing the empty manifest and the marker.
                var initial = Read<ItchArchiveManifest>(directory, ManifestName, MaxManifestBytes);
                if (!importExisting || initial is not { Version: ManifestVersion or AssociationManifestVersion or PreviousManifestVersion or 1 or 2, Packages.Length: 0 } || initial.Archive == Guid.Empty)
                    throw new ItchException(ItchFailure.TargetOccupied);
                marker = new(Version, initial.Archive);
            }
            else if (importExisting)
                Write(directory, ManifestName, new ItchArchiveManifest(ManifestVersion, marker.Id, []));
            Write(directory, MarkerName, marker);
        }
        if (marker.Version != Version || marker.Id == Guid.Empty)
            throw new ItchException(ItchFailure.ArchiveChanged);
        // A missing manifest is safe only while the archive is still empty.
        _ = ReadManifest(directory, marker.Id);
        return new(StoreInstallPathHelper.ToStoredPath(directory.Path, portable, dataRoot), marker.Id,
            root.Identity.Inode, PositionBinding(root));
    }

    internal ItchArchiveTarget Current(DownloadSettings settings) => ReadTarget(settings).Target;

    private (StoreDirectoryDeletionHelper.DirectoryIdentity Directory, ItchArchiveTarget Target) ReadTarget(DownloadSettings settings)
    {
        if (settings.ItchArchiveIdentity is not { } id ||
            !StoreInstallPathHelper.TryResolveStoredPath(settings.EffectiveItchArchiveDirectory, out var path, dataRoot))
            throw new ItchException(ItchFailure.ArchiveMissing);
        try { GameArchiveConfiguration.Validate(settings, dataRoot, DownloadSettings.ItchArchiveFolder); }
        catch (GameArchiveConfigurationException ex)
        { throw new ItchException(ex.Connection == GameArchiveConnection.Missing ? ItchFailure.ArchiveMissing : ItchFailure.ArchiveChanged); }
        var directory = Capture(path, settings);
        using var root = new DirectoryHandle(directory.Path, directory.Entry);
        if (Read<Marker>(directory, MarkerName) != new Marker(Version, id))
            throw new ItchException(ItchFailure.ArchiveChanged);
        var target = new ItchArchiveTarget(settings.EffectiveItchArchiveDirectory!, id, root.Identity.Inode, PositionBinding(root));
        if (target.Inode != settings.ItchArchiveInode || target.FileSystem != settings.ItchArchiveFileSystem)
            throw new ItchException(ItchFailure.ArchiveChanged);
        directory.Verify();
        return (directory, target);
    }

    internal ItchArchiveManifest Browse(DownloadSettings settings)
    {
        var (directory, target) = ReadTarget(settings);
        using var lease = ReaderLease(directory, exclusive: false);
        return ReadManifest(directory, target.Id, initialize: false, allowRemoval: true);
    }

    internal StoreDirectoryDeletionHelper.DirectoryIdentity Open(ItchArchiveTarget target, DownloadSettings settings)
    {
        var current = ReadTarget(settings);
        if (!target.IsValid || current.Target != target)
            throw new ItchException(ItchFailure.ArchiveChanged);
        return current.Directory;
    }

    internal async Task<Published?> RecoverAsync(DownloadJob job, DownloadSettings settings, CancellationToken ct,
        Action? afterPublish = null, ItchLocalPackage? publishedProof = null)
    {
        var order = job.Itch!.Archive!;
        var root = Open(order.Target, settings);
        using var lease = Lock(root);
        var manifest = ReadManifest(root, order.Target.Id);
        var product = job.StoreGameId!;
        if (manifest.Packages.FirstOrDefault(entry => entry.Generation == job.Id) is { } registered)
        {
            if (!MatchesJob(registered, job, product))
                throw new ItchException(ItchFailure.ArchiveChanged);
            var (located, verified) = await VerifyPublishedSourceAsync(root, manifest, registered, ct).ConfigureAwait(false);
            var registeredManifest = Register(root, order, manifest, registered, settings, new(verified, located.Directory.Entry));
            if (registered.ReadablePath) ClearReservation(root, job.Id, registered);
            return located with { ManualVersion = VersionFor(manifest, registered), CleanupPending = registeredManifest.Cleanup != null };
        }
        // A combined job may have reused a prior generation. Its existing staging proof
        // records that successful handoff so resume does not need another provider session.
        if (publishedProof?.ArchiveGeneration is { } generation && manifest.Packages.FirstOrDefault(entry =>
            entry.Generation == generation && entry.ProductKey == product && entry.Platform == job.Platform &&
            entry.Origin == Origin(job.Itch) && entry.UploadId == job.Itch.UploadId &&
            (entry.Origin == ItchArchiveOrigin.Wharf || entry.BuildId == job.Itch.BuildId) &&
            (entry.Origin == ItchArchiveOrigin.Manual || entry.GameId == ItchArchiveMetadata.ProviderId(product) &&
                entry.Evidence.Offer.Channel == (publishedProof.ArchiveEvidence?.Offer.Channel ?? order.Offer.Channel)) &&
            entry.Sha256 == publishedProof.Sha256 && entry.Length == publishedProof.Length) is { } duplicate)
        {
            var (source, verified) = await VerifyPublishedSourceAsync(root, manifest, duplicate, ct).ConfigureAwait(false);
            var registeredManifest = Register(root, order, manifest, duplicate, settings, new(verified, source.Directory.Entry));
            return source with { ManualVersion = VersionFor(manifest, duplicate), CleanupPending = registeredManifest.Cleanup != null };
        }
        if (ReadReservation(root, job, product) is { } reservation)
        {
            var parent = OpenReservedParent(root, reservation);
            var reservedReceipt = reservation.Receipt;
            if (OpenGeneration(parent, GenerationName(reservedReceipt)) is { } finalDirectory)
            {
                if (ReadReceipt(finalDirectory, job, product) != reservedReceipt)
                    throw new ItchException(ItchFailure.ArchiveChanged);
                var verified = await VerifyPackageAsync(finalDirectory, reservedReceipt, ct).ConfigureAwait(false);
                var registeredManifest = Register(root, order, manifest, reservedReceipt, settings, new(verified, finalDirectory.Entry));
                ClearReservation(root, job.Id, reservedReceipt);
                return new(finalDirectory, reservedReceipt) { CleanupPending = registeredManifest.Cleanup != null };
            }
            if (OpenGeneration(root, Pending(job.Id)) is not { } staged ||
                Read<ItchArchiveReceipt>(staged, ReceiptName) == null)
                return null;
            if (ReadReceipt(staged, job, product) != reservedReceipt)
                throw new ItchException(ItchFailure.ArchiveChanged);
            using var stagedHandle = new DirectoryHandle(staged.Path, staged.Entry);
            if (stagedHandle.ReadRegularFile(Path.GetFileName(reservedReceipt.PackagePath)) == null) return null;
            var stamp = await VerifyPackageAsync(staged, reservedReceipt, ct).ConfigureAwait(false);
            return PublishDirectory(root, parent, staged, job, manifest, reservedReceipt, settings, ct, afterPublish, stamp);
        }
        var gamePath = GameDirectory(root, order.Title, product, create: false);
        if (gamePath is not { } game)
            return null;
        if (OpenGeneration(game, job.Id.ToString("N")) is { } final)
        {
            var entry = ReadReceipt(final, job, product);
            var verified = await VerifyPackageAsync(final, entry, ct).ConfigureAwait(false);
            var registeredManifest = Register(root, order, manifest, entry, settings, new(verified, final.Entry));
            return new(final, entry) { CleanupPending = registeredManifest.Cleanup != null };
        }
        if (manifest.Packages.Any(entry => entry.Generation == job.Id))
            throw new ItchException(ItchFailure.ArchiveChanged);
        if (OpenGeneration(game, Pending(job.Id)) is not { } pending ||
            Read<ItchArchiveReceipt>(pending, ReceiptName) == null)
            return null;
        var receipt = ReadReceipt(pending, job, product);
        using var handle = new DirectoryHandle(pending.Path, pending.Entry);
        if (handle.ReadRegularFile(Path.GetFileName(receipt.PackagePath)) == null)
            return null; // A copy may have stopped before its no-replace rename.
        var checkedStamp = await VerifyPackageAsync(pending, receipt, ct).ConfigureAwait(false);
        return PublishDirectory(root, game, pending, job, manifest, receipt, settings, ct, afterPublish, checkedStamp);
    }

    internal async Task<Published> PublishAsync(DownloadJob job, ItchPackageFile input, ItchLocalPackage package,
        DownloadSettings settings, CancellationToken ct, Action? afterPublish = null, Action? afterCopyStarted = null, Action? beforePublish = null)
    {
        var plan = job.Itch!;
        var order = plan.Archive!;
        var root = Open(order.Target, settings);
        using var lease = Lock(root);
        var manifest = ReadManifest(root, order.Target.Id);
        if (manifest.Packages.Any(entry => entry.Generation == job.Id))
            throw new ItchException(ItchFailure.ArchiveChanged);
        var product = job.StoreGameId!;
        if (order.SourceValidator is { } validator && validator != package.ArchiveEvidence?.Validator)
            throw new ItchException(ItchFailure.ArchiveChanged);
        if (order.Update is { } check)
        {
            if (package.ArchiveEvidence is not { } actual || check.Offer is not { } offered ||
                !ItchProvider.SameRevision(offered.Metadata, actual.Offer, offered.Build, job.Platform!) ||
                offered.Validator != null && offered.Validator != actual.Validator)
                throw new ItchException(ItchFailure.ArchiveChanged);
            var variants = manifest.Packages.Where(candidate => candidate.ProductKey == product &&
                candidate.UploadId == plan.UploadId && candidate.Platform == job.Platform && candidate.Origin == check.Variant.Origin)
                .Select(candidate => new Entry(order.Target, candidate,
                    ObserveAvailability(root, candidate, manifest.FileBindings?.GetValueOrDefault(candidate.Generation)) == Availability.Available)
                    { Snapshot = manifest }).Where(entry => ItchArchiveVariant.From(entry) == check.Variant).ToArray();
            var decision = ItchArchiveUpdate.Evaluate(check.Variant, variants, check);
            if (decision.Status == ItchArchiveUpdateStatus.Current)
            {
                var covered = variants.FirstOrDefault(entry => entry.Available && entry.Receipt.Sha256 == package.Sha256 &&
                    entry.Receipt.Length == package.Length && ItchArchiveUpdate.Compare(entry, offered).Status == ItchArchiveUpdateStatus.Current);
                if (covered == null) throw new ItchException(ItchFailure.ArchiveChanged);
                var (publication, _) = await VerifyPublishedSourceAsync(root, manifest, covered.Receipt, ct).ConfigureAwait(false);
                return publication with { ManualVersion = VersionFor(manifest, covered.Receipt), CleanupPending = manifest.Cleanup != null };
            }
            if (!decision.CanDownload) throw new ItchException(ItchFailure.ArchiveChanged);
        }
        var format = ItchPackageExtractor.Validate(input.Stream, ct);
        input.Stream.Position = 0;
        input.Verify();
        var origin = Origin(plan);
        var evidence = package.ArchiveEvidence ?? new(order.Association?.Offer ?? order.Offer, null);
        var providerGame = order.Association == null ? ItchArchiveMetadata.ProviderId(product) : order.Association.GameId;
        var receipt = new ItchArchiveReceipt(job.Id, providerGame, order.Title, plan.UploadId, plan.BuildId,
            job.Platform!, ItchArchiveMetadata.PackagePath(order.Title, product, job.Id, format), format, package.Length,
            package.Sha256, origin, evidence, DateTimeOffset.UtcNow,
            Product: ItchArchiveMetadata.ProviderId(product) != providerGame || ItchArchiveMetadata.IsLocalProduct(product) ? product : null, ManualVersion: order.ManualVersion, ProviderTitle: order.Association?.Title);
        if (!receipt.IsValid)
            throw new ItchException(ItchFailure.InvalidPackage);
        var reservation = ReadReservation(root, job, product);
        if (reservation == null)
        {
            var imported = await AdoptOrFindDuplicateAsync(root, job, input, manifest, receipt, settings, ct).ConfigureAwait(false);
            if (imported != null)
                return imported;
        }
        EnsureManifestCapacity(manifest, receipt);
        var legacyGame = reservation == null ? GameDirectory(root, order.Title, product, create: false) : null;
        var legacyPending = legacyGame is { } existing ? OpenGeneration(existing, Pending(job.Id)) : null;
        StoreDirectoryDeletionHelper.DirectoryIdentity game, pending;
        if (legacyPending != null)
        {
            game = legacyGame!.Value;
            pending = legacyPending.Value;
        }
        else
        {
            // Old pending jobs retain their historical path; all new jobs reserve a readable one.
            reservation ??= ReservePath(root, manifest, receipt, input, job, settings);
            game = OpenReservedParent(root, reservation);
            receipt = reservation.Receipt;
            if (receipt.Sha256 != package.Sha256 || receipt.Length != package.Length)
                throw new ItchException(ItchFailure.ArchiveChanged);
            pending = OpenGeneration(root, Pending(job.Id)) ?? CreateChild(root, Pending(job.Id));
        }
        if (OpenGeneration(game, GenerationName(receipt)) != null)
            throw new ItchException(ItchFailure.TargetOccupied);
        using var pendingHandle = new DirectoryHandle(pending.Path, pending.Entry);
        if (Read<ItchArchiveReceipt>(pending, ReceiptName) is { } prepared)
        {
            if (!MatchesJob(prepared, job, product) || prepared.Sha256 != receipt.Sha256)
                throw new ItchException(ItchFailure.ArchiveChanged);
            receipt = prepared;
        }
        else
        {
            if (pendingHandle.EnumerateNames().Any())
                throw new ItchException(ItchFailure.TargetOccupied);
            Write(pending, ReceiptName, receipt);
        }
        var name = Path.GetFileName(receipt.PackagePath);
        ct.ThrowIfCancellationRequested();
        VerifyRoot(root, order.Target, settings);
        FileStamp verified;
        if (pendingHandle.ReadRegularFile(name) != null)
            verified = await VerifyPackageAsync(pending, receipt, ct).ConfigureAwait(false);
        else if (input.MoveStagedTo(pendingHandle, name))
            verified = await VerifyPackageAsync(pending, receipt, ct).ConfigureAwait(false);
        else
            verified = await CopyAsync(input, pending, pendingHandle, receipt, ct, afterCopyStarted).ConfigureAwait(false);
        beforePublish?.Invoke();
        return PublishDirectory(root, game, pending, job, manifest, receipt, settings, ct, afterPublish, verified);
    }

    private Published PublishDirectory(StoreDirectoryDeletionHelper.DirectoryIdentity root, StoreDirectoryDeletionHelper.DirectoryIdentity game,
        StoreDirectoryDeletionHelper.DirectoryIdentity pending, DownloadJob job, ItchArchiveManifest manifest, ItchArchiveReceipt receipt,
        DownloadSettings settings, CancellationToken ct, Action? afterPublish, FileStamp verified)
    {
        var order = job.Itch!.Archive!;
        ct.ThrowIfCancellationRequested();
        EnsureManifestCapacity(manifest, receipt);
        VerifyRoot(root, order.Target, settings);
        using var parent = new DirectoryHandle(game.Path, game.Entry);
        pending.Verify();
        var name = GenerationName(receipt);
        var binding = new ItchArchiveFileBinding(verified, pending.Entry);
        var updated = WithCleanupPublication(manifest, RegisteredManifest(manifest, receipt, binding), order, receipt, settings, null);
        var serialized = SerializeManifest(updated);
        if (receipt.ReadablePath)
        {
            using var staging = new DirectoryHandle(root.Path, root.Entry);
            game.Verify();
            staging.PublishNewDirectory(Pending(job.Id), pending.Entry, name, parent);
            staging.Flush();
        }
        else parent.PublishNewDirectory(Pending(job.Id), pending.Entry, name);
        parent.Flush();
        afterPublish?.Invoke();
        Register(root, order, manifest, receipt, settings, binding, prepared: updated, serialized: serialized);
        if (receipt.ReadablePath) ClearReservation(root, job.Id, receipt);
        return new(new(Path.Combine(game.Path, name), pending.Entry), receipt) { CleanupPending = updated.Cleanup != null };
    }

    private ItchArchiveManifest Register(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveOrder order,
        ItchArchiveManifest manifest, ItchArchiveReceipt receipt, DownloadSettings settings, ItchArchiveFileBinding binding,
        ItchArchiveObservation? observation = null, ItchArchiveManifest? prepared = null, byte[]? serialized = null)
    {
        VerifyRoot(root, order.Target, settings);
        var located = Locate(root, receipt);
        using var source = new DirectoryHandle(located.Directory.Path, located.Directory.Entry);
        if (source.Identity != binding.Parent || source.ObserveFile(Path.GetFileName(receipt.PackagePath)) != binding.Stamp)
            throw new ItchException(ItchFailure.ArchiveChanged);
        var prior = manifest.Packages.FirstOrDefault(entry => entry.Generation == receipt.Generation);
        if (prior != null)
        {
            if (prior != receipt)
                throw new ItchException(ItchFailure.ArchiveChanged);
            if (manifest.FileBindings?.GetValueOrDefault(receipt.Generation) == binding &&
                (observation == null || manifest.Observations?.GetValueOrDefault(receipt.Generation) == observation) &&
                (observation == null || manifest.Cleanup == null)) return manifest;
        }
        EnsureManifestCapacity(manifest, receipt);
        var updated = prepared ?? RegisteredManifest(manifest, receipt, binding);
        if (observation != null)
        {
            var observations = manifest.Observations == null ? new Dictionary<Guid, ItchArchiveObservation>() : new(manifest.Observations);
            observations[receipt.Generation] = observation;
            updated = updated with { Observations = observations };
        }
        if (prepared == null) updated = WithCleanupPublication(manifest, updated, order, receipt, settings, observation);
        WriteManifest(root, updated, serialized);
        return updated;
    }

    private static ItchArchiveManifest RegisteredManifest(ItchArchiveManifest manifest, ItchArchiveReceipt receipt, ItchArchiveFileBinding binding)
    {
        var bindings = manifest.FileBindings == null ? new Dictionary<Guid, ItchArchiveFileBinding>() : new(manifest.FileBindings);
        bindings[receipt.Generation] = binding;
        return manifest with
        {
            Version = ManifestVersion,
            Packages = manifest.Packages.Any(entry => entry.Generation == receipt.Generation) ? manifest.Packages : [.. manifest.Packages, receipt],
            FileBindings = bindings
        };
    }

    private static byte[] SerializeManifest(ItchArchiveManifest manifest)
    {
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest);
        if (bytes.LongLength > MaxManifestBytes) throw new ItchException(ItchFailure.ArchiveCapacity);
        return bytes;
    }

    private static void WriteManifest(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveManifest manifest, byte[]? serialized = null)
    {
        StoreDirectoryDeletionHelper.WriteRegularChildAtomically(root, Path.Combine(root.Path, ManifestName), stream =>
        {
            if (serialized == null) System.Text.Json.JsonSerializer.Serialize(stream, manifest);
            else stream.Write(serialized);
            if (stream.Length > MaxManifestBytes)
                throw new ItchException(ItchFailure.ArchiveCapacity);
            ((FileStream)stream).Flush(flushToDisk: true);
        }, singleLink: true);
        FlushDirectory(root.Path);
    }

    private static void EnsureManifestCapacity(ItchArchiveManifest manifest, ItchArchiveReceipt receipt)
    {
        if (manifest.Packages.Length >= MaxPackages && !manifest.Packages.Any(entry => entry.Generation == receipt.Generation))
            throw new ItchException(ItchFailure.ArchiveCapacity);
    }

    private async Task<FileStamp> CopyAsync(ItchPackageFile input, StoreDirectoryDeletionHelper.DirectoryIdentity pending,
        DirectoryHandle output, ItchArchiveReceipt receipt, CancellationToken ct, Action? afterCopyStarted)
    {
        if (output.ReadRegularFile(CopyName) is { } old)
        {
            var priorCopy = Read<CopyProof>(pending, CopyProofName);
            // Before the inode record is synced the new file is still empty.
            if (priorCopy?.Inode != old.Inode && (priorCopy != null || output.ObserveFile(CopyName)?.Size != 0))
                throw new ItchException(ItchFailure.ArchiveChanged);
            output.RemoveTemporary(CopyName, old);
            output.Flush();
        }
        if (output.ReadRegularFile(CopyProofName) is { } staleProof)
        {
            output.RemoveTemporary(CopyProofName, staleProof);
            output.Flush();
        }
        using var file = output.OpenRegularFile(CopyName, FileMode.CreateNew, FileAccess.ReadWrite, null, out var created);
        Write(pending, CopyProofName, new CopyProof(created.Inode));
        afterCopyStarted?.Invoke();
        if (input.Stamp.Identity.MountId == output.Identity.MountId && DirectoryHandle.TryCloneFile(input.Stream, file))
        {
            using var clone = ItchPackageFile.Open(pending, CopyName);
            await clone.HashAsync(receipt.Package, null, ct).ConfigureAwait(false);
        }
        else
        {
            var free = availableSpace == null
                ? StoreDiskSpaceHelper.TryGetAvailableBytes(pending.Path, out var bytes) ? bytes : (long?)null
                : availableSpace(pending.Path);
            if (free == null || free.Value - StoreDiskSpaceHelper.FreeSpaceReserveBytes < receipt.Length)
                throw new ItchException(ItchFailure.ArchiveSpace);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            input.Stream.Position = 0;
            var buffer = new byte[128 * 1024];
            for (var remaining = receipt.Length; remaining > 0;)
            {
                var length = (int)Math.Min(remaining, buffer.Length);
                await input.Stream.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                await file.WriteAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                hash.AppendData(buffer, 0, length);
                remaining -= length;
            }
            if (Convert.ToHexString(hash.GetHashAndReset()) != receipt.Sha256)
                throw new ItchException(ItchFailure.InvalidPackage);
        }
        input.Verify();
        file.Flush(flushToDisk: true);
        var before = output.ObserveOpenedFile(file);
        output.PublishNew(CopyName, created, Path.GetFileName(receipt.PackagePath));
        output.Flush();
        if (output.ReadRegularFile(CopyProofName) is { } proof)
            output.RemoveTemporary(CopyProofName, proof);
        output.Flush();
        var moved = output.ObserveOpenedFile(file);
        if (!Retromind.Services.ArchiveRemoval.ArchiveRemovalExecutor.SameAfterMove(before, moved) ||
            output.ObserveFile(Path.GetFileName(receipt.PackagePath)) != moved)
            throw new ItchException(ItchFailure.ArchiveChanged);
        return moved;
    }

    private static async Task<FileStamp> VerifyPackageAsync(StoreDirectoryDeletionHelper.DirectoryIdentity directory, ItchArchiveReceipt receipt,
        CancellationToken ct)
    {
        using var input = ItchPackageFile.Open(directory, Path.GetFileName(receipt.PackagePath));
        await input.HashAsync(receipt.Package, null, ct).ConfigureAwait(false);
        return input.Stamp;
    }

    private static ItchArchiveReceipt ReadReceipt(StoreDirectoryDeletionHelper.DirectoryIdentity directory, DownloadJob job, string product) =>
        Read<ItchArchiveReceipt>(directory, ReceiptName, 1024 * 1024) is { } receipt && MatchesJob(receipt, job, product)
            ? receipt : throw new ItchException(ItchFailure.ArchiveChanged);

    private static bool MatchesJob(ItchArchiveReceipt receipt, DownloadJob job, string product) =>
        receipt.IsValid && receipt.Generation == job.Id && receipt.ProductKey == product &&
        receipt.GameId == (job.Itch!.Archive!.Association == null ? ItchArchiveMetadata.ProviderId(product) : job.Itch.Archive.Association.GameId) &&
        receipt.ManualVersion == job.Itch.Archive.ManualVersion &&
        receipt.ProviderTitle == job.Itch.Archive.Association?.Title && receipt.Title == job.Itch!.Archive!.Title &&
        receipt.UploadId == job.Itch.UploadId && receipt.BuildId == job.Itch.BuildId && receipt.Platform == job.Platform && receipt.Origin == Origin(job.Itch);

    private static ItchArchiveOrigin Origin(ItchDownloadPlan plan) => plan.LocalSource != null ? ItchArchiveOrigin.Manual :
        plan.ExternalDownload ? ItchArchiveOrigin.External : plan.BuildId.HasValue ? ItchArchiveOrigin.Wharf : ItchArchiveOrigin.Classic;

    private StoreDirectoryDeletionHelper.DirectoryIdentity Capture(string path, DownloadSettings settings)
    {
        var data = Path.GetFullPath(dataRoot);
        if (StoreInstallPathSafety.IsDangerousInstallPath(path) || StoreMutationSafety.Contains(path, data) ||
            Overlaps(path, Path.Combine(data, "State")) || Overlaps(path, Path.Combine(data, "Backups")) ||
            Overlaps(path, Path.Combine(data, ItchDownloadPlan.RelativeRoot)) ||
            Overlaps(path, Path.Combine(data, "Library", "Prefixes")) ||
            Overlaps(path, Path.Combine(data, "GogOfflineInstallers")) ||
            StoreInstallPathHelper.TryResolveStoredPath(settings.EffectiveGogArchiveDirectory, out var gog, data) && Overlaps(path, gog))
            throw new ItchException(ItchFailure.ArchiveChanged);
        try { return StoreDirectoryDeletionHelper.CaptureDirectory(path); }
        catch (DirectoryNotFoundException) { throw new ItchException(ItchFailure.ArchiveMissing); }
        catch (IOException) { throw new ItchException(ItchFailure.ArchiveChanged); }
    }

    internal static bool Overlaps(string first, string second) =>
        StoreMutationSafety.Contains(first, second) || StoreMutationSafety.Contains(second, first);

    private void VerifyRoot(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchArchiveTarget target, DownloadSettings settings)
    {
        root.Verify();
        if (Open(target, settings) != root)
            throw new ItchException(ItchFailure.ArchiveChanged);
    }

    private static string PositionBinding(DirectoryHandle root) =>
        root.ReadExtFileSystemBinding() is { } ext ? "E" + ext :
            FormattableString.Invariant($"D{root.Identity.DeviceMajor:X8}{root.Identity.DeviceMinor:X8}:{root.Identity.Inode:X16}");

    private static FileStream Lock(StoreDirectoryDeletionHelper.DirectoryIdentity root, Guid? transfer = null)
    {
        try
        {
            var path = Path.Combine(root.Path, LockName);
            var prior = StoreDirectoryDeletionHelper.ReadRegularChild(root, path, singleLink: true);
            var lease = OpenRegularFile(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, prior, out _, exclusiveLease: true);
            try
            {
                using var handle = new DirectoryHandle(root.Path, root.Entry);
                if (ArchiveTransferGuard.Allows(handle, transfer)) return lease;
            }
            catch { lease.Dispose(); throw; }
            lease.Dispose();
            throw new ItchException(ItchFailure.ArchiveBusy);
        }
        catch (IOException) { throw new ItchException(ItchFailure.ArchiveBusy); }
    }

    private static ItchArchiveManifest ReadManifest(StoreDirectoryDeletionHelper.DirectoryIdentity root, Guid id, bool initialize = true,
        bool allowRemoval = false) => ReadManifest(root, id, out _, out _, initialize, allowRemoval);

    private static ItchArchiveManifest ReadManifest(StoreDirectoryDeletionHelper.DirectoryIdentity root, Guid id,
        out FileStamp? stamp, out FileStamp? journalStamp, bool initialize = true, bool allowRemoval = false)
    {
        using var handle = new DirectoryHandle(root.Path, root.Entry);
        stamp = handle.ObserveFile(ManifestName);
        var manifest = Read<ItchArchiveManifest>(root, ManifestName, MaxManifestBytes);
        if (manifest == null)
        {
            if (handle.ReadEntry("Games", out _) != null || handle.ReadEntry(ArchiveManifestJournal.Name, out _) != null)
                throw new ItchException(ItchFailure.ArchiveChanged);
            manifest = new(ManifestVersion, id, []);
            if (initialize)
            {
                Write(root, ManifestName, manifest);
                stamp = handle.ObserveFile(ManifestName);
            }
        }
        ValidateManifest(manifest, id);
        var journal = new ArchiveManifestJournal(handle, JournalJson);
        try
        {
            if (stamp is { } known) journal.Read(handle, DownloadStore.Itch, id, known, manifest.CompletedRemoval);
            if (journal.Stamp != null && manifest.Version < PreviousManifestVersion || handle.ObserveFile(ManifestName) != stamp)
                throw new ItchException(ItchFailure.ArchiveChanged);
            if (journal.Pending != null && !allowRemoval) throw new ItchException(ItchFailure.ArchiveBusy);
            if (initialize)
            {
                var expected = stamp;
                journal.ClearCompleted(manifest.CompletedRemoval, () =>
                {
                    root.Verify();
                    ArchiveRemovalExecutor.Require(handle.ObserveFile(ManifestName) == expected);
                });
            }
        }
        catch (InvalidDataException) { throw new ItchException(ItchFailure.ArchiveChanged); }
        journalStamp = journal.Stamp;
        return manifest with { Removal = journal.Pending };
    }

    private static void ValidateManifest(ItchArchiveManifest manifest, Guid id)
    {
        if (manifest.Version is not (1 or 2 or PreviousManifestVersion or AssociationManifestVersion or ManifestVersion) || manifest.Archive != id ||
            manifest.Packages is not { Length: <= MaxPackages } || manifest.Packages.Any(package => package?.IsValid != true) ||
            manifest.Version == Version && manifest.Packages.Any(package => package.InPlace) ||
            manifest.Packages.Select(package => package.Generation).Distinct().Count() != manifest.Packages.Length ||
            manifest.Packages.Select(package => package.PackagePath).Distinct(FileSystemPathIdentity.Comparer).Count() != manifest.Packages.Length ||
            manifest.Removal != null || manifest.CompletedRemoval == Guid.Empty ||
            manifest.Version < PreviousManifestVersion && manifest.CompletedRemoval != null)
            throw new ItchException(ItchFailure.ArchiveChanged);
        if (manifest.Packages.Any(package => package.ReadablePath)) ValidateReadablePaths(manifest);
        var indexed = manifest.Packages.ToDictionary(package => package.Generation);
        if (manifest.FileBindings is { } bindings)
        {
            if (bindings.Any(pair => pair.Value == null || !pair.Value.Parent.IsDirectory || !pair.Value.Stamp.Identity.IsRegularFile ||
                !indexed.TryGetValue(pair.Key, out var package) || package.Length != pair.Value.Stamp.Size))
                throw new ItchException(ItchFailure.ArchiveChanged);
        }
        if (manifest.Version < AssociationManifestVersion && (manifest.Associations != null ||
            manifest.Packages.Any(package => package.Product != null || package.ManualVersion != null || package.ProviderTitle != null || package.UploadId == null)))
            throw new ItchException(ItchFailure.ArchiveChanged);
        if (manifest.Associations is { } associations)
        {
            var manual = manifest.Packages.Where(package => package.Origin == ItchArchiveOrigin.Manual).Select(package => package.Generation).ToHashSet();
            if (associations.Any(pair => pair.Value?.IsValid != true || !manual.Contains(pair.Key)))
                throw new ItchException(ItchFailure.ArchiveChanged);
        }
        if (manifest.Version < ManifestVersion && (manifest.VersionOverrides != null || manifest.Observations != null ||
            manifest.Packages.Any(package => package.ReadablePath)))
            throw new ItchException(ItchFailure.ArchiveChanged);
        if (manifest.VersionOverrides?.Any(pair => !indexed.ContainsKey(pair.Key) || !ItchArchiveMetadata.ValidVersion(pair.Value)) == true ||
            manifest.Observations?.Any(pair => !indexed.TryGetValue(pair.Key, out var receipt) ||
                receipt.Origin == ItchArchiveOrigin.Manual || pair.Value == null || pair.Value.BuildId is <= 0 ||
                (receipt.Origin == ItchArchiveOrigin.Wharf) != (pair.Value.BuildId != null) ||
                pair.Value.Evidence?.IsValid(receipt.Length) != true) == true)
            throw new ItchException(ItchFailure.ArchiveChanged);
        if (manifest.Cleanup?.Any(pair => pair.Value?.IsValid != true || pair.Key == pair.Value.Previous ||
                !indexed.TryGetValue(pair.Key, out var next) || next.Origin != ItchArchiveOrigin.Wharf ||
                !indexed.TryGetValue(pair.Value.Previous, out var old) || old.Origin != ItchArchiveOrigin.Wharf) == true ||
            manifest.Version < ManifestVersion && manifest.Cleanup != null)
            throw new ItchException(ItchFailure.ArchiveChanged);
    }

    private static string Pending(Guid job) => $".pending-{job:N}";

    private static StoreDirectoryDeletionHelper.DirectoryIdentity? GameDirectory(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        string title, string product, bool create)
    {
        var games = OpenGeneration(root, "Games") ?? (create ? CreateChild(root, "Games") : null);
        if (games is not { } parent)
            return null;
        var name = ItchArchiveMetadata.FolderName(title, product);
        return OpenGeneration(parent, name) ?? (create ? CreateChild(parent, name) : null);
    }

    private static StoreDirectoryDeletionHelper.DirectoryIdentity? OpenGeneration(StoreDirectoryDeletionHelper.DirectoryIdentity parent, string name)
    {
        parent.Verify();
        using var handle = new DirectoryHandle(parent.Path, parent.Entry);
        if (handle.ReadEntry(name, out _) is not { } child)
            return null;
        using var opened = handle.OpenChildDirectory(name, child);
        return new(Path.Combine(parent.Path, name), opened.Identity);
    }

    private static StoreDirectoryDeletionHelper.DirectoryIdentity CreateChild(StoreDirectoryDeletionHelper.DirectoryIdentity parent, string name)
    {
        parent.Verify();
        using var handle = new DirectoryHandle(parent.Path, parent.Entry);
        using var child = handle.CreateChildDirectory(name);
        handle.Flush();
        return new(Path.Combine(parent.Path, name), child.Identity);
    }

    private static T? Read<T>(StoreDirectoryDeletionHelper.DirectoryIdentity root, string name, long maxBytes = 16384) where T : class =>
        ItchPackageTransfer.ReadRecord<T>(root, Path.Combine(root.Path, name), maxBytes);

    private static void Write<T>(StoreDirectoryDeletionHelper.DirectoryIdentity root, string name, T value) =>
        ItchPackageTransfer.WriteRecord(root, Path.Combine(root.Path, name), value);
}
