using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalExecutor;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchArchiveStore
{
    internal sealed record RemovalCatalog(ItchArchiveManifest Manifest, FileStamp Stamp, ArchiveFileReferences References,
        FileStamp? JournalStamp);
    internal sealed record RemovalResult(ArchiveRemovalBlock Block, RemovalCatalog? Catalog);

    private static RemovalCatalog MakeRemovalCatalog(ItchArchiveManifest manifest, FileStamp stamp, FileStamp? journalStamp = null)
    {
        var references = new ArchiveFileReferences();
        foreach (var package in manifest.Packages)
            references.Add(package.Generation.ToString("N"), package.PackagePath,
                manifest.FileBindings?.GetValueOrDefault(package.Generation)?.Stamp.Identity, true, false);
        return new(manifest, stamp, references, journalStamp);
    }

    // The existing volume marker also coordinates offline readers, including
    // archives whose old writer lock file has been removed. No lease is created
    // as a side effect of a preview or of opening an offline source.
    private static FileStream ReaderLease(StoreDirectoryDeletionHelper.DirectoryIdentity directory, bool exclusive)
    {
        using var root = new DirectoryHandle(directory.Path, directory.Entry);
        return Lease(root, MarkerName, exclusive);
    }

    private static FileStream Lease(DirectoryHandle root, string name, bool exclusive, Guid? transfer = null)
    {
        var stamp = root.ObserveFile(name) ?? throw new ItchException(ItchFailure.ArchiveChanged);
        var stream = root.OpenRegularFile(name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
        try
        {
            if ((exclusive ? DirectoryHandle.TryTakeExclusiveLease(stream) : DirectoryHandle.TryTakeSharedLease(stream)) &&
                root.ObserveFile(name) == stamp && root.ObserveOpenedFile(stream) == stamp &&
                (!exclusive || ArchiveTransferGuard.Allows(root, transfer))) return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        stream.Dispose();
        throw new ItchException(ItchFailure.ArchiveBusy);
    }

    private RemovalCatalog ReadRemovalCatalog(StoreDirectoryDeletionHelper.DirectoryIdentity directory,
        DirectoryHandle root, Entry selected)
    {
        var stamp = root.ObserveFile(ManifestName) ?? throw new ItchException(ItchFailure.ArchiveChanged);
        if (selected.Catalog is { } catalog)
        {
            Require(catalog.Stamp == stamp && root.ObserveFile(ArchiveManifestJournal.Name) == catalog.JournalStamp);
            return catalog;
        }
        var manifest = ReadManifest(directory, selected.Target.Id, out var observed, out var journalStamp,
            initialize: false, allowRemoval: true);
        Require(observed == stamp && root.ObserveFile(ManifestName) == stamp);
        return MakeRemovalCatalog(manifest, stamp, journalStamp);
    }

    internal Task<ArchiveRemovalPlan> PrepareRemovalAsync(DownloadSettings settings, Entry selected,
        DownloadManagerService queue, CancellationToken ct = default, Guid? itchReplacement = null) => Task.Run(() =>
    {
        var plan = InitialRemovalPlan(selected);
        var use = queue.GetArchiveUse(plan.Key, itchReplacement);
        if (use != ArchiveUse.None) return plan with { Block = InUse, Use = use };
        try
        {
            var directory = Open(selected.Target, settings);
            using var root = new DirectoryHandle(directory.Path, directory.Entry);
            if (root.ObserveFile(LockName) == null) return plan with { Block = MissingLease };
            using var writer = Lease(root, LockName, exclusive: true);
            using var readers = Lease(root, MarkerName, exclusive: true);
            using var session = new ArchiveManifestRemovalSession(root);
            var catalog = ReadRemovalCatalog(directory, root, selected);
            var prepared = InspectRemoval(directory, root, session, catalog, selected, plan, queue, itchReplacement);
            VerifyRoot(directory, selected.Target, settings);
            Require(root.ObserveFile(ManifestName) == catalog.Stamp && root.ObserveFile(ArchiveManifestJournal.Name) == catalog.JournalStamp);
            ct.ThrowIfCancellationRequested();
            return prepared.Plan;
        }
        catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            var pending = selected.Catalog?.Manifest.Removal;
            return pending?.Selection.Key.Package == plan.Key.Package && ex is InvalidDataException
                ? plan with { Block = Uncertain, Operation = pending.Progress.Operation }
                : plan with { Block = RemovalFailure(ex) };
        }
    }, ct);

    internal Task<RemovalResult> RemoveAsync(DownloadSettings settings, Entry selected, ArchiveRemovalPlan confirmed,
        DownloadManagerService queue, Func<bool> current, Action<RemovalEvent, string>? checkpoint = null,
        Action? beforeManifestPublish = null, (Guid Successor, ItchPendingCleanup Pending)? automatic = null,
        bool recoverOnly = false) => Task.Run(async () =>
    {
        if ((!confirmed.CanPlan && !confirmed.CanReturn) || !current()) return new RemovalResult(StaleMetadata, null);
        using var reservation = queue.ReserveRemovalPlan(confirmed, automatic?.Successor);
        if (reservation == null) return new RemovalResult(InUse, null);
        try
        {
            var directory = Open(selected.Target, settings);
            using var root = new DirectoryHandle(directory.Path, directory.Entry);
            using var writer = Lease(root, LockName, exclusive: true);
            using var readers = Lease(root, MarkerName, exclusive: true);
            using var session = new ArchiveManifestRemovalSession(root);
            var catalog = ReadRemovalCatalog(directory, root, selected);
            var (plan, journal) = InspectRemoval(directory, root, session, catalog, selected, InitialRemovalPlan(selected), queue, automatic?.Successor);
            if (!plan.CanPlan && !plan.CanReturn) return new RemovalResult(plan.Block, catalog);
            if (!plan.SamePreview(confirmed) || !current()) return new RemovalResult(StaleMetadata, catalog);
            CleanupSource? replacement = null;
            FileStamp? updateStamp = null;
            if (automatic is { } cleanup)
            {
                if (catalog.Manifest.Cleanup?.GetValueOrDefault(cleanup.Successor) != cleanup.Pending ||
                    selected.Receipt.Generation != cleanup.Pending.Previous || recoverOnly && journal == null)
                    return new RemovalResult(StaleMetadata, catalog);
                if (recoverOnly)
                {
                    // Finish a metadata-only commit or return the exact captured
                    // entry. A revoked permission never authorizes a new unlink.
                    if (journal!.Progress.Phase != RemovalPhase.Metadata && journal.Progress.Parts.Any(part => part.State != RemovalStep.Removed))
                        plan = plan with { CanReturn = true, Block = Uncertain };
                }
                else
                {
                    updateStamp = root.ObserveFile(UpdateFileName);
                    if (cleanup.Pending.Consent != settings.ConfirmedItchCleanupConsent ||
                        !ValidCleanupRelation(selected.Target, catalog.Manifest, cleanup.Successor, cleanup.Pending) ||
                        ContradictoryCleanupObservation(directory, selected.Target, catalog.Manifest, cleanup.Successor, cleanup.Pending, updateStamp))
                        return new RemovalResult(StaleMetadata, catalog);
                    if (journal == null)
                    {
                        var file = plan.Files.Single();
                        if (!file.Exclusive || file.Current == null || !await VerifyCleanupPredecessorAsync(directory,
                                catalog.Manifest, selected.Receipt, file.Current.Value).ConfigureAwait(false))
                            return new RemovalResult(StaleMetadata, catalog);
                    }
                    var successor = catalog.Manifest.Packages.Single(package => package.Generation == cleanup.Successor);
                    replacement = await VerifyCleanupSourceAsync(directory, catalog.Manifest, successor).ConfigureAwait(false);
                }
            }
            using var replacementHandle = replacement == null ? null : new DirectoryHandle(replacement.Directory.Path, replacement.Directory.Entry);
            var receipt = selected.Receipt;
            var packages = catalog.Manifest.Packages.Where(package => package.Generation != receipt.Generation).ToArray();
            var remaining = catalog.Manifest.FileBindings == null ? null : new Dictionary<Guid, ItchArchiveFileBinding>(catalog.Manifest.FileBindings);
            remaining?.Remove(receipt.Generation);
            var associations = catalog.Manifest.Associations == null ? null : new Dictionary<Guid, ItchArchiveAssociation>(catalog.Manifest.Associations);
            associations?.Remove(receipt.Generation);
            var versions = catalog.Manifest.VersionOverrides == null ? null : new Dictionary<Guid, string?>(catalog.Manifest.VersionOverrides);
            versions?.Remove(receipt.Generation);
            var observations = catalog.Manifest.Observations == null ? null : new Dictionary<Guid, ItchArchiveObservation>(catalog.Manifest.Observations);
            observations?.Remove(receipt.Generation);
            var updated = catalog.Manifest with { Version = ManifestVersion, Associations = associations is { Count: > 0 } ? associations : null,
                Packages = packages, FileBindings = remaining is { Count: > 0 } ? remaining : null, Removal = null,
                VersionOverrides = versions is { Count: > 0 } ? versions : null, Observations = observations is { Count: > 0 } ? observations : null,
                Cleanup = WithoutCleanup(catalog.Manifest, receipt.Generation) };
            var receiptDirectory = Path.GetDirectoryName(Path.Combine(directory.Path, receipt.PackagePath))!;
            var parentIdentity = plan.Files.Single().Parent;
            using var parent = parentIdentity is { } location ? new DirectoryHandle(receiptDirectory, location) : null;
            var receiptStamp = plan.Snapshot!.Receipt;
            var receiptMissing = receiptStamp == plan.Snapshot.Manifest;
            var marker = root.ObserveOpenedFile(readers);
            var lockStamp = root.ObserveOpenedFile(writer);
            var progressStore = new ArchiveManifestJournal(root, JournalJson);
            progressStore.Read(root, DownloadStore.Itch, selected.Target.Id, catalog.Stamp, catalog.Manifest.CompletedRemoval);
            Require(progressStore.Stamp == catalog.JournalStamp);
            progressStore.ClearCompleted(catalog.Manifest.CompletedRemoval, Verify);
            // V4 and V5 already support the external removal journal. Keep its
            // manifest binding intact until the atomic retirement commits V6.
            if (catalog.Manifest.Version < PreviousManifestVersion && plan.Files.Any(file => file.Exclusive))
                Save(catalog.Manifest with { Version = ManifestVersion });
            plan = plan with { Snapshot = plan.Snapshot! with { Manifest = catalog.Stamp,
                Receipt = receipt.InPlace ? catalog.Stamp : receiptStamp, Authority = progressStore.Stamp } };
            session.Execute(plan, journal, progress =>
            {
                var first = progressStore.Pending == null;
                progressStore.Save(progress, BeforePublish);
                if (first) checkpoint?.Invoke(RemovalEvent.JournalPublished, progress.Progress.Folder);
            }, returning =>
            {
                if (!returning && !receipt.InPlace && parent?.ObserveFile(ReceiptName) is { } stamp)
                {
                    Verify();
                    Require(stamp == receiptStamp && parent.RemoveVerifiedFile(ReceiptName, stamp) == VerifiedFileRemoval.Removed);
                    parent.Flush();
                }
                var result = returning ? catalog.Manifest with { Removal = null, Cleanup = WithoutCleanup(catalog.Manifest, receipt.Generation) } : updated;
                if (returning && automatic != null && parent?.ObserveFile(Path.GetFileName(receipt.PackagePath)) is { } returned &&
                    plan.Files.Single().Current is { } previous && SameAfterMove(previous, returned))
                {
                    var bindings = result.FileBindings == null ? new Dictionary<Guid, ItchArchiveFileBinding>() : new(result.FileBindings);
                    bindings[receipt.Generation] = new(returned, parent.Identity);
                    result = result with { FileBindings = bindings };
                }
                Save(result with { CompletedRemoval = progressStore.Pending?.Progress.Operation ?? result.CompletedRemoval });
                checkpoint?.Invoke(RemovalEvent.ManifestCommitted, ManifestName);
                progressStore.ClearCompleted(catalog.Manifest.CompletedRemoval, Verify);
                if (!returning && !receipt.InPlace && parent != null && !parent.EnumerateNames().Any())
                {
                    // This is only the empty owned generation directory. A
                    // directory cleanup failure must not undo the committed retirement.
                    try
                    {
                        var game = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(receiptDirectory)!);
                        using var owner = new DirectoryHandle(game.Path, game.Entry);
                        if (owner.ReadEntry(Path.GetFileName(receiptDirectory), out _) == parentIdentity)
                        {
                            owner.RemoveEmptyChildDirectory(Path.GetFileName(receiptDirectory), parent.Identity);
                            owner.Flush();
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }, Verify, checkpoint ?? ((_, _) => { }));
            return new RemovalResult(plan.CanReturn ? Uncertain : None, MakeRemovalCatalog(catalog.Manifest, catalog.Stamp));

            void Verify()
            {
                VerifyRoot(directory, selected.Target, settings);
                progressStore.Verify();
                Require(current() && root.ObserveFile(ManifestName) == catalog.Stamp && root.ObserveFile(MarkerName) == marker &&
                    root.ObserveFile(LockName) == lockStamp && queue.GetRemovalUse(plan, null, automatic?.Successor) == ArchiveUse.None);
                if (replacement != null)
                {
                    replacement.Directory.Verify();
                    Require(replacementHandle!.ObserveFile(replacement.Name) == replacement.Stamp &&
                        replacementHandle.ObserveFile(ReceiptName) == replacement.ReceiptStamp && root.ObserveFile(UpdateFileName) == updateStamp);
                }
                if (parent == null) StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(directory, receiptDirectory);
                Require(Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(receiptDirectory) == parentIdentity);
                if (!receipt.InPlace)
                {
                    var observed = parent?.ObserveFile(ReceiptName);
                    Require(observed == receiptStamp || observed == null &&
                        (receiptMissing || progressStore.Pending?.Progress.Phase == RemovalPhase.Metadata));
                }
            }

            void BeforePublish()
            {
                beforeManifestPublish?.Invoke();
                Verify();
            }

            void Save(ItchArchiveManifest manifest)
            {
                Verify();
                var temporary = ".retromind-itch-removal-" + Guid.NewGuid().ToString("N");
                EntryIdentity? identity = null;
                try
                {
                    using (var stream = root.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var created))
                    {
                        identity = created;
                        System.Text.Json.JsonSerializer.Serialize(stream, manifest);
                        if (stream.Length > MaxManifestBytes) throw new ItchException(ItchFailure.Storage);
                        stream.Flush(flushToDisk: true);
                    }
                    BeforePublish();
                    var published = identity.Value;
                    root.Replace(temporary, published, ManifestName, catalog.Stamp.Identity);
                    identity = null;
                    root.Flush();
                    var stamp = root.ObserveFile(ManifestName);
                    Require(stamp?.Identity == published);
                    catalog = catalog with { Manifest = manifest, Stamp = stamp!.Value };
                }
                finally
                {
                    if (identity is { } pending) root.RemoveTemporary(temporary, pending);
                }
            }
        }
        catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException or InvalidDataException)
        { return new RemovalResult(RemovalFailure(ex), null); }
    });

    private static ArchiveRemovalPlan InitialRemovalPlan(Entry entry) => new(
        new(DownloadStore.Itch, entry.Target.Id.ToString("N"), entry.Receipt.ProductKey,
            entry.Receipt.Generation.ToString("N"), entry.Receipt.Sha256), entry.Target.Path, ".", entry.Receipt.Title,
        entry.DisplayVersion, entry.Receipt.Platform, null, entry.Receipt.Sha256, UnknownPackage,
        ArchiveUse.None, [], null);

    private static (ArchiveRemovalPlan Plan, ArchiveManifestRemoval? Journal) InspectRemoval(
        StoreDirectoryDeletionHelper.DirectoryIdentity directory, DirectoryHandle root, ArchiveManifestRemovalSession session,
        RemovalCatalog catalog, Entry selected, ArchiveRemovalPlan plan, DownloadManagerService queue, Guid? itchReplacement)
    {
        var receipt = catalog.Manifest.Packages.SingleOrDefault(package => package.Generation == selected.Receipt.Generation);
        if (receipt == null || receipt != selected.Receipt) return (plan, null);
        var journal = catalog.Manifest.Removal;
        if (journal != null && journal.Selection.Key != plan.Key) return (plan with { Block = PendingRemoval }, null);
        var dataPath = Path.Combine(directory.Path, receipt.PackagePath);
        var parentPath = Path.GetDirectoryName(dataPath)!;
        StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(directory, parentPath);
        var parentIdentity = Retromind.Helpers.LinuxFileSystemHelper.ReadEntryIdentity(parentPath) == null
            ? (StoreDirectoryDeletionHelper.DirectoryIdentity?)null : StoreDirectoryDeletionHelper.CaptureDirectory(parentPath);
        using var parent = parentIdentity is { } location ? new DirectoryHandle(parentPath, location.Entry) : null;
        Require(parent == null || parent.Identity.MountId == root.Identity.MountId);
        var metadata = catalog.Stamp;
        if (!receipt.InPlace)
        {
            var stamp = parent?.ObserveFile(ReceiptName);
            if (stamp == null)
            {
                if (journal != null)
                {
                    var previous = journal.Selection.Snapshot!;
                    Require(previous.Receipt == previous.Manifest || journal.Progress.Phase == RemovalPhase.Metadata);
                    metadata = previous.Receipt;
                }
            }
            else
            {
                Require(parentIdentity != null && Read<ItchArchiveReceipt>(parentIdentity.Value, ReceiptName, 1024 * 1024) == receipt &&
                    parent!.ObserveFile(ReceiptName) == stamp);
                metadata = stamp!.Value;
                if (journal != null)
                    Require(new ArchiveFileEvidence(journal.Selection.Snapshot!.Receipt, true).Matches(metadata,
                        root.ReadExtFileSystemBinding() != null ? ArchiveBinding.Remounted : ArchiveBinding.Exact));
            }
        }
        plan = plan with { Root = directory.Path, Registration = StoreInstallationReceipt.Hash(System.Text.Json.JsonSerializer.Serialize(receipt)),
            Snapshot = session.Snapshot(catalog.Stamp, metadata) with { Authority = catalog.JournalStamp }, Metadata = ArchiveMetadataWork.RetirePackage };
        if (journal != null)
        {
            var resumed = session.Resume(plan, journal, catalog.References, [receipt.PackagePath]);
            var use = queue.GetRemovalUse(resumed.Plan, null, itchReplacement);
            return (use == ArchiveUse.None ? resumed.Plan : resumed.Plan with { Block = InUse, Use = use, CanReturn = false }, resumed.Journal);
        }
        var recorded = catalog.Manifest.FileBindings?.GetValueOrDefault(receipt.Generation);
        var file = session.Observe(receipt.PackagePath, recorded == null ? null : new(recorded.Stamp, true), recorded?.Parent,
            null,
            catalog.References, plan.Key.Package, true);
        plan = plan with { Files = [file], Block = ArchiveManifestRemovalSession.BlockFor([file]) };
        var usage = queue.GetRemovalUse(plan, null, itchReplacement);
        return (usage == ArchiveUse.None ? plan : plan with { Block = InUse, Use = usage }, null);

    }

    private static ArchiveRemovalBlock RemovalFailure(Exception ex) => ex switch
    {
        ItchException { Failure: ItchFailure.ArchiveBusy } => ArchiveBusy,
        ItchException { Failure: ItchFailure.ArchiveMissing } => VolumeUnavailable,
        ItchException { Failure: ItchFailure.ArchiveChanged } => VolumeMismatch,
        InvalidDataException => StaleMetadata,
        ArchiveRemovalUnsupportedFileSystem => UnsupportedFileSystem,
        DirectoryNotFoundException => DirectoryUnavailable,
        UnauthorizedAccessException => AccessDenied,
        IOException error when IsUnsafeEntry(error) => UnsafePath,
        _ => StorageFailure
    };
}
