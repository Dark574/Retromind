using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchArchiveStore
{
    internal DownloadSettings AllowFutureCleanup(DownloadSettings settings)
    {
        var target = Current(settings);
        if (settings.ArchiveRemovalLimited || !target.IsValid)
            throw new ItchException(ItchFailure.ArchiveChanged);
        return settings with { ItchCleanupApproval = new(Guid.NewGuid(), target.Path, target.Id, target.Inode,
            target.FileSystem!, settings.GameArchivePosition) };
    }

    // Only the explicit order-creation path can obtain an authorization.
    // Bulk updates already have their generation basis, so no additional read
    // of the archive or individual installer is required for those orders.
    internal ItchDownloadPlan AuthorizeSelectedCleanup(DownloadSettings settings, string product, string platform, ItchDownloadPlan plan)
    {
        if (settings.ConfirmedItchCleanupConsent == null || plan is not { Archive: { Import: false, Update: null } order,
                BuildId: > 0, LocalSource: null, ExternalDownload: false }) return plan;
        try
        {
            var manifest = Browse(settings);
            if (Current(settings) != order.Target || manifest.Removal != null) return plan;
            var variant = new ItchArchiveVariant(product, ItchArchiveMetadata.ProviderId(product), plan.UploadId,
                platform, order.Offer.Channel, ItchArchiveOrigin.Wharf);
            var authorization = AuthorizeCleanup(settings, Entries(order.Target, manifest, variant),
                new(plan.BuildId, order.Offer, null), null);
            return plan with { Archive = order with { Cleanup = authorization } };
        }
        catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException)
        {
            return plan;
        }
    }

    private static ItchCleanupAuthorization? AuthorizeCleanup(DownloadSettings settings, Entry[] entries,
        ItchArchiveOnlineOffer offered, ItchArchiveCheck? check)
    {
        if (settings.ConfirmedItchCleanupConsent is not { } consent || FindPredecessor(entries, offered) is not { } previous)
            return null;
        var basis = ItchArchiveUpdate.Basis([previous])[0];
        if (check != null && !check.Basis.Contains(basis, StringComparer.Ordinal)) return null;
        return new(consent, previous.Receipt.Generation, check == null ? basis : null);
    }

    // Use the same technical comparison as F2.5. If several generations are
    // present, only a uniquely ordered latest predecessor is eligible.
    private static Entry? FindPredecessor(Entry[] entries, ItchArchiveOnlineOffer offered)
    {
        if (offered.Build == null) return null;
        var matching = entries.Where(entry => entry.Receipt.Origin == ItchArchiveOrigin.Wharf &&
            !entry.RemovalPending && Offer(entry).Architecture(entry.Receipt.Platform) == offered.Metadata.Architecture(entry.Receipt.Platform)).ToArray();
        if (matching.Length == 0 || matching.Any(entry => !IsSuccessor(entry, offered))) return null;
        var latest = matching[0];
        foreach (var candidate in matching.Skip(1))
            if (IsSuccessor(latest, CandidateOffer(candidate, offered.PriorBuildNumbers))) latest = candidate;
        var latestOffer = CandidateOffer(latest, offered.PriorBuildNumbers);
        return matching.All(other => other.Receipt.Generation == latest.Receipt.Generation || IsSuccessor(other, latestOffer)) ? latest : null;
    }

    private static bool IsSuccessor(Entry previous, ItchArchiveOnlineOffer offered) =>
        Offer(previous).Architecture(previous.Receipt.Platform) == offered.Metadata.Architecture(previous.Receipt.Platform) &&
        !(Build(previous) is { } build && Offer(previous).BuildNumber is { } known &&
            offered.PriorBuildNumbers?.GetValueOrDefault(build) is > 0 and var observed && known != observed) &&
        ItchArchiveUpdate.Compare(previous, offered) is { Status: ItchArchiveUpdateStatus.UpdateAvailable, Reason: ItchArchiveUpdateReason.NewBuild };

    private static ItchArchiveOffer Offer(Entry entry) => entry.Observation?.Evidence.Offer ?? entry.Receipt.Evidence.Offer;
    private static long? Build(Entry entry) => entry.Observation?.BuildId ?? entry.Receipt.BuildId;

    private static ItchArchiveOnlineOffer CandidateOffer(Entry entry, Dictionary<long, long>? numbers)
    {
        var metadata = Offer(entry);
        if (metadata.BuildNumber == null && Build(entry) is { } build && numbers?.GetValueOrDefault(build) is > 0 and var number)
            metadata = metadata with { BuildNumber = number };
        return new(Build(entry), metadata, null, numbers);
    }

    private static Entry[] Entries(ItchArchiveTarget target, ItchArchiveManifest manifest, ItchArchiveVariant variant) =>
        manifest.Packages.Where(receipt => receipt.ProductKey == variant.Product && receipt.Origin == variant.Origin &&
            receipt.Platform == variant.Platform && receipt.UploadId == variant.Upload)
            .Select(receipt => new Entry(target, receipt, true) { Snapshot = manifest })
            .Where(entry => ItchArchiveVariant.From(entry) == variant).ToArray();

    private static ItchArchiveManifest WithCleanupPublication(ItchArchiveManifest prior, ItchArchiveManifest updated,
        ItchArchiveOrder order, ItchArchiveReceipt receipt, DownloadSettings settings, ItchArchiveObservation? observation)
    {
        if (prior.Cleanup == null && order.Cleanup == null || receipt.Origin != ItchArchiveOrigin.Wharf) return updated;
        var entry = new Entry(order.Target, receipt, true) { Snapshot = updated };
        var variant = ItchArchiveVariant.From(entry);
        var existing = prior.Packages.FirstOrDefault(package => package.Generation == receipt.Generation);
        var cleanup = prior.Cleanup == null ? new Dictionary<Guid, ItchPendingCleanup>() : new(prior.Cleanup);
        // A later publication of this variant, including reusing original bytes,
        // invalidates earlier outstanding predecessor relationships. Recovery of
        // the very same registered publication keeps its outstanding operation.
        if (existing == null || observation != null)
        {
            var sameVariant = Entries(order.Target, prior, variant).Where(candidate =>
                    Offer(candidate).Architecture(receipt.Platform) == Offer(entry).Architecture(receipt.Platform))
                .Select(candidate => candidate.Receipt.Generation).ToHashSet();
            foreach (var successor in cleanup.Keys.Where(id => (sameVariant.Contains(id) || id == receipt.Generation) &&
                (id != receipt.Generation || existing == null || !SamePublication(receipt, observation))).ToArray())
                cleanup.Remove(successor);
        }
        if (existing == null && order.Cleanup is { } authority && authority.Consent == settings.ConfirmedItchCleanupConsent &&
            ItchProvider.SameRevision(order.Offer, receipt.Evidence.Offer, receipt.BuildId, receipt.Platform) &&
            order.Offer.Architecture(receipt.Platform) == receipt.Evidence.Offer.Architecture(receipt.Platform))
        {
            var offered = new ItchArchiveOnlineOffer(receipt.BuildId, receipt.Evidence.Offer, null, order.Update?.Offer?.PriorBuildNumbers);
            var previous = FindPredecessor(Entries(order.Target, prior, variant), offered);
            if (previous != null && previous.Receipt.Generation == authority.Previous && previous.Receipt.Sha256 != receipt.Sha256)
            {
                var basis = ItchArchiveUpdate.Basis([previous])[0];
                if (authority.Basis == basis || authority.Basis == null && order.Update?.Basis.Contains(basis, StringComparer.Ordinal) == true)
                {
                    var build = Build(previous);
                    var number = build == null ? null : offered.PriorBuildNumbers?.GetValueOrDefault(build.Value);
                    cleanup[receipt.Generation] = new(authority.Consent, authority.Previous, basis, number > 0 ? number : null);
                }
            }
        }
        return updated with { Cleanup = cleanup.Count == 0 ? null : cleanup };
    }

    private static bool ValidCleanupRelation(ItchArchiveTarget target, ItchArchiveManifest manifest, Guid successor,
        ItchPendingCleanup pending)
    {
        if (manifest.Cleanup?.GetValueOrDefault(successor) != pending || successor == pending.Previous) return false;
        var replacement = manifest.Packages.FirstOrDefault(package => package.Generation == successor);
        var previous = manifest.Packages.FirstOrDefault(package => package.Generation == pending.Previous);
        if (previous == null || replacement == null || previous.Origin != ItchArchiveOrigin.Wharf || replacement.Origin != ItchArchiveOrigin.Wharf ||
            previous.Sha256 == replacement.Sha256 || !SamePublication(replacement, manifest.Observations?.GetValueOrDefault(successor))) return false;
        var old = new Entry(target, previous, true) { Snapshot = manifest };
        var next = new Entry(target, replacement, true) { Snapshot = manifest };
        if (ItchArchiveVariant.From(old) != ItchArchiveVariant.From(next) || ItchArchiveUpdate.Basis([old])[0] != pending.Basis) return false;
        var numbers = pending.PreviousBuildNumber is { } number && Build(old) is { } build ? new Dictionary<long, long> { [build] = number } : null;
        return IsSuccessor(old, new(replacement.BuildId, replacement.Evidence.Offer, null, numbers));
    }

    private static bool SamePublication(ItchArchiveReceipt receipt, ItchArchiveObservation? observation) => observation == null ||
        receipt.BuildId == observation.BuildId && ItchProvider.SameRevision(receipt.Evidence.Offer, observation.Evidence.Offer, receipt.BuildId, receipt.Platform) &&
        receipt.Evidence.Offer.Architecture(receipt.Platform) == observation.Evidence.Offer.Architecture(receipt.Platform);

    // A successful observation after publication can disprove the old retirement basis.
    // The usual pre-publication check is older than the new receipt, so there
    // is no additional read of the optional check cache in the common case.
    private static bool ContradictoryCleanupObservation(StoreDirectoryDeletionHelper.DirectoryIdentity directory,
        ItchArchiveTarget target, ItchArchiveManifest manifest, Guid successor, ItchPendingCleanup pending, FileStamp? stamp)
    {
        var replacement = manifest.Packages.Single(package => package.Generation == successor);
        var publishedAt = (replacement.ArchivedAt.ToUnixTimeSeconds(), (uint)(replacement.ArchivedAt.UtcTicks % TimeSpan.TicksPerSecond * 100));
        if (stamp == null || (stamp.Value.WriteSeconds, stamp.Value.WriteNanoseconds).CompareTo(publishedAt) < 0) return false;
        var previous = new Entry(target, manifest.Packages.Single(package => package.Generation == pending.Previous), true) { Snapshot = manifest };
        try
        {
            var checks = Read<UpdateFile>(directory, UpdateFileName, MaxManifestBytes);
            if (checks?.Version != UpdateFileVersion || checks.Archive != target.Id || checks.Checks == null ||
                checks.Checks.Any(check => check?.IsValid != true))
                return true;
            var checkedAt = checks.Checks.FirstOrDefault(check =>
                check?.Variant == ItchArchiveVariant.From(previous) && check.IsValid &&
                check.SucceededAt >= replacement.ArchivedAt);
            return checkedAt != null && (checkedAt.Offer == null || !IsSuccessor(previous, checkedAt.Offer));
        }
        catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException) { return true; }
    }

    private static Dictionary<Guid, ItchPendingCleanup>? WithoutCleanup(ItchArchiveManifest manifest, Guid generation)
    {
        if (manifest.Cleanup == null) return null;
        var remaining = manifest.Cleanup.Where(pair => pair.Key != generation && pair.Value.Previous != generation)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        return remaining.Count == 0 ? null : remaining;
    }

    private sealed record CleanupSource(StoreDirectoryDeletionHelper.DirectoryIdentity Directory, string Name,
        FileStamp Stamp, FileStamp ReceiptStamp);

    private static async Task<CleanupSource> VerifyCleanupSourceAsync(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        ItchArchiveManifest manifest, ItchArchiveReceipt receipt)
    {
        var located = Locate(root, receipt, out var stamp);
        using var parent = new DirectoryHandle(located.Directory.Path, located.Directory.Entry);
        var receiptStamp = parent.ObserveFile(ReceiptName);
        ArchiveRemovalExecutor.Require(!receipt.InPlace && receiptStamp != null &&
            Read<ItchArchiveReceipt>(located.Directory, ReceiptName, 1024 * 1024) == receipt &&
            parent.ObserveFile(ReceiptName) == receiptStamp);
        var binding = manifest.FileBindings?.GetValueOrDefault(receipt.Generation);
        var name = Path.GetFileName(receipt.PackagePath);
        if (binding != null)
        {
            ArchiveRemovalExecutor.Require(ArchiveFileEvidence.SameEntry(binding.Parent, parent.Identity, ArchiveBinding.Remounted) &&
                ArchiveFileEvidence.SameEntry(binding.Stamp.Identity, stamp.Identity, ArchiveBinding.Remounted));
        }
        // Historical receipts can lack a binding. Only this concrete package
        // then needs a full hash; a known current binding avoids rereading it.
        if (binding == null || !new ArchiveFileEvidence(binding.Stamp, true).Matches(stamp, ArchiveBinding.Remounted))
            stamp = await VerifyPackageAsync(located.Directory, receipt, CancellationToken.None).ConfigureAwait(false);
        ArchiveRemovalExecutor.Require(parent.ObserveFile(name) == stamp && parent.ObserveFile(ReceiptName) == receiptStamp);
        return new(located.Directory, name, stamp, receiptStamp!.Value);
    }

    private static async Task<bool> VerifyCleanupPredecessorAsync(StoreDirectoryDeletionHelper.DirectoryIdentity root,
        ItchArchiveManifest manifest, ItchArchiveReceipt receipt, FileStamp preview)
    {
        var evidence = await VerifyCleanupSourceAsync(root, manifest, receipt).ConfigureAwait(false);
        return evidence.Stamp == preview;
    }

    private RemovalCatalog? LoadCleanupCatalog(DownloadSettings settings, ItchArchiveTarget target, RemovalCatalog? previous = null)
    {
        var directory = Open(target, settings);
        ItchArchiveManifest manifest;
        FileStamp? stamp, journal;
        using (var reader = ReaderLease(directory, exclusive: false))
        {
            using var root = new DirectoryHandle(directory.Path, directory.Entry);
            if (previous != null && root.ObserveFile(ManifestName) == previous.Stamp &&
                root.ObserveFile(ArchiveManifestJournal.Name) == previous.JournalStamp)
                return previous;
            manifest = ReadManifest(directory, target.Id, out stamp, out journal, initialize: false, allowRemoval: true);
        }
        if (journal != null && manifest.Removal == null && manifest.CompletedRemoval != null)
        {
            // A crash after the metadata commit can leave a completed journal.
            // The original journal implementation checks its exact completion ID.
            using var writer = Lock(directory);
            manifest = ReadManifest(directory, target.Id, out stamp, out journal, initialize: true, allowRemoval: true);
        }
        return stamp is { } known && manifest.Cleanup != null ? MakeRemovalCatalog(manifest, known, journal) : null;
    }

    private bool DiscardCleanup(DownloadSettings settings, ItchArchiveTarget target, Guid successor,
        ItchPendingCleanup pending, DownloadManagerService queue)
    {
        var directory = Open(target, settings);
        using var writer = Lock(directory);
        var manifest = ReadManifest(directory, target.Id, initialize: false, allowRemoval: true);
        if (manifest.Cleanup?.GetValueOrDefault(successor) != pending) return true;
        if (manifest.Removal != null || !queue.IsItchCleanupCurrent(settings, requireConsent: false)) return false;
        var remaining = new Dictionary<Guid, ItchPendingCleanup>(manifest.Cleanup);
        remaining.Remove(successor);
        WriteManifest(directory, manifest with { Cleanup = remaining.Count == 0 ? null : remaining });
        return true;
    }

    // Called by the existing queue worker after publication, source release or
    // startup. Only durable, outstanding relationships are considered.
    internal async Task<bool> RunCleanupAsync(DownloadSettings settings, DownloadManagerService queue,
        Action<string> changed, Action<ArchiveRemovalBlock> failure)
    {
        ItchArchiveTarget target;
        RemovalCatalog? catalog;
        try
        {
            target = Current(settings);
            catalog = LoadCleanupCatalog(settings, target);
        }
        catch (ItchException ex) when (ex.Failure is ItchFailure.ArchiveMissing or ItchFailure.ArchiveChanged or ItchFailure.ArchiveBusy)
        { return true; }
        if (catalog == null) return false;
        var deferred = false;
        var outstanding = catalog.Manifest.Cleanup!.ToArray();
        for (var index = 0; index < outstanding.Length; index++)
        {
            var (successor, pending) = outstanding[index];
            if (!queue.IsItchCleanupCurrent(settings, requireConsent: false)) return true;
            if (index != 0) catalog = LoadCleanupCatalog(settings, target, catalog);
            if (catalog == null) break;
            if (catalog.Manifest.Cleanup?.GetValueOrDefault(successor) != pending) continue;
            var journal = catalog.Manifest.Removal;
            if (journal != null && journal.Selection.Key.Package != pending.Previous.ToString("N"))
            {
                deferred = true;
                continue;
            }
            var authorized = pending.Consent == settings.ConfirmedItchCleanupConsent && queue.IsItchCleanupCurrent(settings, requireConsent: true) &&
                ValidCleanupRelation(target, catalog.Manifest, successor, pending);
            if (authorized)
            {
                var directory = Open(target, settings);
                using var root = new DirectoryHandle(directory.Path, directory.Entry);
                authorized = !ContradictoryCleanupObservation(directory, target, catalog.Manifest, successor, pending, root.ObserveFile(UpdateFileName));
                if (authorized && journal != null)
                {
                    var replacement = catalog.Manifest.Packages.Single(package => package.Generation == successor);
                    authorized = ObserveAvailability(directory, replacement,
                        catalog.Manifest.FileBindings?.GetValueOrDefault(successor)) == Availability.Available;
                }
            }
            if (!authorized && journal == null)
            {
                deferred |= !DiscardCleanup(settings, target, successor, pending, queue);
                continue;
            }
            var receipt = catalog.Manifest.Packages.Single(package => package.Generation == pending.Previous);
            var selected = new Entry(target, receipt, true) { Catalog = catalog };
            var preview = await PrepareRemovalAsync(settings, selected, queue, itchReplacement: successor).ConfigureAwait(false);
            if (!preview.CanPlan && !preview.CanReturn)
            {
                if (TemporaryBlock(preview.Block) || journal != null) deferred = true;
                else deferred |= !DiscardCleanup(settings, target, successor, pending, queue);
                if (!TemporaryBlock(preview.Block) && preview.Block is not (ArchiveRemovalBlock.StaleMetadata or ArchiveRemovalBlock.ConflictingAssignment))
                    failure(preview.Block);
                continue;
            }
            var result = await RemoveAsync(settings, selected, preview, queue,
                () => queue.IsItchCleanupCurrent(settings, requireConsent: authorized), automatic: (successor, pending),
                recoverOnly: !authorized).ConfigureAwait(false);
            if (result.Block == ArchiveRemovalBlock.None || result.Catalog is { Manifest.Removal: null } finished &&
                finished.Manifest.Cleanup?.ContainsKey(successor) != true)
            {
                changed(receipt.ProductKey);
                continue;
            }
            // A new journal may have been published before a failure. Never
            // edit the manifest under it; its exact transaction is recoverable.
            var current = LoadCleanupCatalog(settings, target, result.Catalog ?? catalog);
            if (current?.Manifest.Removal != null || TemporaryBlock(result.Block)) deferred = true;
            else deferred |= !DiscardCleanup(settings, target, successor, pending, queue);
            if (!TemporaryBlock(result.Block) && result.Block != ArchiveRemovalBlock.StaleMetadata) failure(result.Block);
            else if (current?.Manifest.Removal != null && result.Block == ArchiveRemovalBlock.StaleMetadata &&
                queue.IsItchCleanupCurrent(settings, requireConsent: true)) failure(ArchiveRemovalBlock.Uncertain);
            changed(receipt.ProductKey);
        }
        return deferred;
    }

    private static bool TemporaryBlock(ArchiveRemovalBlock block) => block is ArchiveRemovalBlock.InUse or
        ArchiveRemovalBlock.ArchiveBusy or ArchiveRemovalBlock.PendingRemoval or ArchiveRemovalBlock.VolumeUnavailable or
        ArchiveRemovalBlock.VolumeMismatch;
}
