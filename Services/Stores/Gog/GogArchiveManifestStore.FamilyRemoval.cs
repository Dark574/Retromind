using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogFamilyRemovalChoice(ArchiveRemovalPlan Plan, GogArchivePackageReceipt Replacement, bool UnclearOrder);

internal sealed partial class GogArchiveManifestStore
{
    private GogArchiveCheckStore? FamilyRemovalChecks => checks;

    internal sealed partial class RemovalIndex
    {
        internal Task<GogFamilyRemovalChoice[]> PrepareFamilyAsync(GogArchiveManifestStore store, DownloadSettings settings,
            GogArchiveCleanupPreview preview, ArchiveRemovalPlan main, DownloadManagerService queue, CancellationToken ct) => Task.Run<GogFamilyRemovalChoice[]>(() =>
        {
            if (main.Operation != null || _packages.GetValueOrDefault(main.Key.Package) is not { Assignment.BaseProductId: null } baseReceipt)
                return [];
            var family = _overview.Receipts.Where(receipt => receipt.Assignment.ProductId == baseReceipt.Assignment.ProductId ||
                receipt.Assignment.BaseProductId == baseReceipt.Assignment.ProductId).ToArray();
            var offers = store.FamilyRemovalChecks?.ReadOffers(GogArchiveTarget.Capture(settings), family.Select(r => r.Assignment.ProductId)
                .ToHashSet(StringComparer.Ordinal)).ToLookup(offer => offer.ProductId, StringComparer.Ordinal);
            var variants = family.Where(receipt => !receipt.HasRemoval && receipt.Pending == null &&
                receipt.Platform == baseReceipt.Platform && receipt.Language == baseReceipt.Language)
                .ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);
            bool Complete(GogArchivePackageReceipt receipt) => preview.InstallerPresence[receipt.Assignment.ProductId].Any(set =>
                set.Receipt?.GenerationId == receipt.GenerationId && set.State == GogArchivePresenceState.Complete && set.ReceiptProtection.Count == 0);
            bool Current(GogArchivePackageReceipt receipt) => offers?[receipt.Assignment.ProductId].Any(offer =>
                offer.SucceededAt != null && _overview.CheckBinding?.Continues(offer.Binding) == true &&
                offer.Platform == receipt.Platform && offer.Language == receipt.Language && GogArchiveOfferBasis.MatchesOffer(receipt, offer)) == true;
            GogArchivePackageReceipt[] Replacements(GogArchivePackageReceipt old) => variants[old.Assignment.ProductId].Where(replacement =>
                replacement.IsReplacementFor(old) && Complete(replacement) &&
                (HasOrderedReplacement(replacement, old) || ComparePublicationVersions(replacement.VersionLabel, old.VersionLabel) == null &&
                    Current(replacement) && !Current(old) && !ByteEvidence(replacement).SequenceEqual(ByteEvidence(old))) &&
                !(_overview.CheckBinding is { } binding && offers?[old.Assignment.ProductId]
                    .Any(offer => Contradicts(offer, old, replacement, binding)) == true)).Take(2).ToArray();
            if (Replacements(baseReceipt).Length != 1) return [];
            var result = new List<GogFamilyRemovalChoice>();
            foreach (var old in family.Where(receipt => receipt.Assignment.BaseProductId == baseReceipt.Assignment.ProductId &&
                receipt.Platform == baseReceipt.Platform && receipt.Language == baseReceipt.Language && !receipt.HasRemoval && receipt.Pending == null))
            {
                ct.ThrowIfCancellationRequested();
                if (Replacements(old) is not [var replacement]) continue;
                var plan = Prepare(settings, old.Assignment.ProductId, old.GenerationId, queue.GetManualArchiveUse, ct);
                if (!plan.CanPlan || plan.Operation != null || queue.GetRemovalUse(plan) != ArchiveUse.None) continue;
                result.Add(new(plan, replacement, ComparePublicationVersions(replacement.VersionLabel, old.VersionLabel) == null));
            }
            // Every selected package must retain its replacement even if all rows are selected.
            var candidates = result.Select(choice => choice.Plan.Key.Package).ToHashSet(StringComparer.Ordinal);
            return result.Where(choice => !candidates.Contains(choice.Replacement.GenerationId))
                .OrderBy(choice => choice.Plan.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }, ct);

        internal async Task<(ArchiveRemovalBlock Block, int Removed)> RemoveFamilyAsync(GogArchiveManifestStore store,
            DownloadSettings settings, GogArchiveCleanupPreview preview, ArchiveRemovalPlan main,
            IReadOnlyList<GogFamilyRemovalChoice> children, DownloadManagerService queue, Func<bool> current, CancellationToken ct)
        {
            // The first preview also pins the complete family and all replacement receipts.
            var latest = preview;
            var index = this;
            var removed = 0;
            foreach (var requested in children.Select(child => (child.Plan, Child: (GogFamilyRemovalChoice?)child))
                         .Append((main, null)))
            {
                if (ct.IsCancellationRequested || !current()) return (ArchiveRemovalBlock.StaleMetadata, removed);
                var plan = await index.PrepareAsync(settings, requested.Plan.Key.Product, requested.Plan.Key.Package,
                    queue.GetManualArchiveUse, ct).ConfigureAwait(false);
                if (!SameSelection(requested.Plan, plan)) return (plan.CanPlan ? ArchiveRemovalBlock.StaleMetadata : plan.Block, removed);
                var result = await index.RemoveAsync(store, settings, plan, queue, current, requested.Child).ConfigureAwait(false);
                if (result != ArchiveRemovalBlock.None) return (result, removed);
                removed++;
                if (removed == children.Count + 1) break;
                latest = await store.InventoryAsync(settings, CancellationToken.None, previous: latest, changed: plan).ConfigureAwait(false);
                if (!latest.Overview.CanCompare) return (ArchiveRemovalBlock.StaleMetadata, removed);
                index = new RemovalIndex(latest);
            }
            return (ArchiveRemovalBlock.None, removed);

            static bool SameSelection(ArchiveRemovalPlan original, ArchiveRemovalPlan fresh) => fresh.CanPlan &&
                original.Key == fresh.Key && original.Root == fresh.Root && original.Directory == fresh.Directory &&
                original.Registration == fresh.Registration && original.Operation == fresh.Operation && original.Metadata == fresh.Metadata &&
                original.Snapshot!.Root == fresh.Snapshot!.Root && original.Snapshot.Parent.Identity == fresh.Snapshot.Parent.Identity &&
                original.Snapshot.Receipt == fresh.Snapshot.Receipt && original.Files.SequenceEqual(fresh.Files);
        }

        private bool ReplacementStillPresent(GogArchiveManifestStore store, DownloadSettings settings, Archive archive,
            GogArchivePackageReceipt previous, GogFamilyRemovalChoice choice)
        {
            var replacement = choice.Replacement;
            if (store.CurrentRollback(settings, _overview.CheckBinding, previous, replacement) ||
                !replacement.IsReplacementFor(previous) || FindReceipt(archive, replacement.Assignment.RelativePath, replacement.FileName) is not { } current ||
                current.GenerationId != replacement.GenerationId || current.PackageRevision != replacement.PackageRevision ||
                current.PayloadRevision != replacement.PayloadRevision || current.VersionLabel != replacement.VersionLabel ||
                current.Platform != replacement.Platform || current.Language != replacement.Language || current.GroupId != replacement.GroupId ||
                current.Assignment.ProductId != replacement.Assignment.ProductId || current.Assignment.BaseProductId != replacement.Assignment.BaseProductId ||
                current.SourceDirectory != replacement.SourceDirectory || current.SourceIdentity != replacement.SourceIdentity ||
                !current.Files.SequenceEqual(replacement.Files) || current.HasRemoval || current.Pending != null)
                return false;
            if (choice.UnclearOrder && (store.FamilyRemovalChecks == null || !store.FamilyRemovalChecks.ReadOffers(GogArchiveTarget.Capture(settings),
                    new HashSet<string>(StringComparer.Ordinal) { previous.Assignment.ProductId }).Any(offer => offer.SucceededAt != null &&
                    _overview.CheckBinding?.Continues(offer.Binding) == true && offer.Platform == previous.Platform && offer.Language == previous.Language &&
                    GogArchiveOfferBasis.MatchesOffer(current, offer) && !GogArchiveOfferBasis.MatchesOffer(previous, offer))))
                return false;
            using var source = archive.OpenDirectory(current.SourceDirectory);
            return source != null && MatchesFiles(archive, source, current, historicalReceipt: true);
        }
    }
}
