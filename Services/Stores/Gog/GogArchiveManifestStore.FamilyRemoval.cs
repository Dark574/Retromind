using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using static Retromind.Services.Stores.Gog.GogArchiveCleanupRules;

namespace Retromind.Services.Stores.Gog;

internal enum GogFamilyRemovalProtection { None, NoReplacement, Incompatible, Current, SameContent, Ambiguous, Incomplete, Required, Blocked }

internal sealed record GogFamilyRemovalChoice(GogArchiveAssignment Assignment, GogArchiveInstallerPresence Installer,
    GogArchivePackageReceipt? Replacement, GogFamilyRemovalProtection Protection, ArchiveRemovalPlan? Plan = null,
    bool UnclearOrder = false, string? Account = null)
{
    internal bool CanSelect => Protection == GogFamilyRemovalProtection.None && Plan is { CanPlan: true } && Replacement != null;
    internal bool CanSelectAll => CanSelect && !UnclearOrder && Installer.Receipt is { } receipt &&
        Replacement!.Replaces.Contains(GogArchivePredecessor.From(receipt));
}

internal sealed record GogFamilyRemovalSelection(GogFamilyRemovalChoice Choice, bool Bulk = false);

internal sealed partial class GogArchiveManifestStore
{
    private GogArchiveCheckStore? FamilyRemovalChecks => checks;

    internal sealed partial class RemovalIndex
    {
        internal Task<GogFamilyRemovalChoice[]> PrepareFamilyAsync(GogArchiveManifestStore store, DownloadSettings settings,
            GogArchiveCleanupPreview preview, ArchiveRemovalPlan main, DownloadManagerService queue, CancellationToken ct,
            string? account = null) =>
            Task.Run<GogFamilyRemovalChoice[]>(() =>
        {
            if (main.Operation != null || _packages.GetValueOrDefault(main.Key.Package) is not { Assignment.BaseProductId: null } baseReceipt)
                return [];
            var children = _assignments.Values.Where(assignment => assignment.BaseProductId == baseReceipt.Assignment.ProductId).ToArray();
            if (children.Length == 0) return [];

            var products = children.Select(child => child.ProductId).Append(baseReceipt.Assignment.ProductId).ToHashSet(StringComparer.Ordinal);
            var offers = account == null ? null : store.FamilyRemovalChecks?.ReadOffers(GogArchiveTarget.Capture(settings), products, account)
                .ToLookup(offer => offer.ProductId, StringComparer.Ordinal);
            var complete = products.SelectMany(product => preview.InstallerPresence[product])
                .Where(set => set is { State: GogArchivePresenceState.Complete, Receipt: not null } && set.ReceiptProtection.Count == 0)
                .Select(set => set.Receipt!).ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);
            bool Current(GogArchivePackageReceipt receipt) => offers?[receipt.Assignment.ProductId].Any(offer =>
                offer.SucceededAt != null && _overview.CheckBinding?.Continues(offer.Binding) == true &&
                offer.Platform == receipt.Platform && offer.Language == receipt.Language && GogArchiveOfferBasis.MatchesOffer(receipt, offer)) == true;
            bool Contradicted(GogArchivePackageReceipt predecessor, GogArchivePackageReceipt successor) =>
                store.CurrentRollback(settings, _overview.CheckBinding, predecessor, successor);
            bool Compatible(GogArchivePackageReceipt receipt) =>
                receipt.Platform == baseReceipt.Platform && receipt.Language == baseReceipt.Language;
            GogArchivePackageReceipt[] Replacements(GogArchivePackageReceipt old) => complete[old.Assignment.ProductId]
                .Where(replacement => replacement is { HasRemoval: false, Pending: null } &&
                    replacement.IsReplacementFor(old) && !ByteEvidence(replacement).SequenceEqual(ByteEvidence(old)) &&
                    (GogArchivePublicationVersionComparer.Compare(replacement.VersionLabel, old.VersionLabel) is > 0 ||
                     GogArchivePublicationVersionComparer.Compare(replacement.VersionLabel, old.VersionLabel) == null && Current(replacement) && !Current(old)) &&
                    !Contradicted(old, replacement)).Take(2).ToArray();

            if (Replacements(baseReceipt).Length != 1) return [];
            var result = new List<GogFamilyRemovalChoice>();
            foreach (var child in children)
            {
                foreach (var installer in preview.InstallerPresence[child.ProductId])
                {
                    ct.ThrowIfCancellationRequested();
                    if (installer.Receipt?.IsFullyRemoved == true) continue;
                    result.Add(Describe(child, installer));
                }
            }

            // Preserve any generation offered as a replacement in the same preview.
            var needed = result.Where(choice => choice.CanSelect).Select(choice => choice.Replacement!.GenerationId)
                .ToHashSet(StringComparer.Ordinal);
            return result.Select(choice => choice.CanSelect && needed.Contains(choice.Plan!.Key.Package)
                    ? choice with { Protection = GogFamilyRemovalProtection.Required } : choice)
                .OrderBy(choice => choice.Assignment.ProductTitle, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(choice => choice.Installer.Version, StringComparer.Ordinal).ToArray();

            GogFamilyRemovalChoice Describe(GogArchiveAssignment child, GogArchiveInstallerPresence installer)
            {
                GogFamilyRemovalChoice Block(GogFamilyRemovalProtection protection, GogArchivePackageReceipt? replacement = null,
                    ArchiveRemovalPlan? plan = null) => new(child, installer, replacement, protection, plan);
                if (installer.Receipt is not { } old || installer.State != GogArchivePresenceState.Complete ||
                    installer.ReceiptProtection.Count != 0 || old.HasRemoval || old.Pending != null)
                    return Block(GogFamilyRemovalProtection.Incomplete);
                if (!Compatible(old)) return Block(GogFamilyRemovalProtection.Incompatible);
                if (Current(old)) return Block(GogFamilyRemovalProtection.Current);

                var replacements = Replacements(old);
                if (replacements.Length > 1) return Block(GogFamilyRemovalProtection.Ambiguous);
                if (replacements is not [var replacement])
                {
                    var others = complete[child.ProductId].Where(other => other.GenerationId != old.GenerationId && Compatible(other));
                    return Block(others.Any(other => ByteEvidence(other).SequenceEqual(ByteEvidence(old)))
                        ? GogFamilyRemovalProtection.SameContent : GogFamilyRemovalProtection.NoReplacement);
                }
                var plan = Prepare(settings, old.Assignment.ProductId, old.GenerationId, queue.GetManualArchiveUse, ct);
                if (!plan.CanPlan || plan.Operation != null || queue.GetRemovalUse(plan) != ArchiveUse.None)
                    return Block(GogFamilyRemovalProtection.Blocked, replacement, plan);
                return new(child, installer, replacement, GogFamilyRemovalProtection.None, plan,
                    GogArchivePublicationVersionComparer.Compare(replacement.VersionLabel, old.VersionLabel) == null, account);
            }
        }, ct);

        internal async Task<(ArchiveRemovalBlock Block, int Removed)> RemoveFamilyAsync(GogArchiveManifestStore store,
            DownloadSettings settings, GogArchiveCleanupPreview preview, ArchiveRemovalPlan main,
            IReadOnlyList<GogFamilyRemovalSelection> children, DownloadManagerService queue, Func<bool> current, CancellationToken ct)
        {
            if (main.Operation != null || _packages.GetValueOrDefault(main.Key.Package) is not { Assignment.BaseProductId: null } anchor ||
                children.Any(selection => !selection.Choice.CanSelect || selection.Bulk && !selection.Choice.CanSelectAll ||
                    selection.Choice.Plan!.BaseProduct != anchor.Assignment.ProductId ||
                    selection.Choice.Installer.Receipt?.GenerationId != selection.Choice.Plan.Key.Package) ||
                children.Select(selection => selection.Choice.Plan!.Key.Package).Distinct(StringComparer.Ordinal).Count() != children.Count)
                return (ArchiveRemovalBlock.StaleMetadata, 0);
            var selected = children.Select(selection => selection.Choice.Plan!.Key.Package).ToHashSet(StringComparer.Ordinal);
            if (children.Any(selection => selected.Contains(selection.Choice.Replacement!.GenerationId)))
                return (ArchiveRemovalBlock.StaleMetadata, 0);

            // The first preview also pins the complete family and all replacement receipts.
            var latest = preview;
            var index = this;
            var removed = 0;
            foreach (var requested in children.Select(child => (Plan: child.Choice.Plan!, Child: (GogFamilyRemovalSelection?)child))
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
            GogArchivePackageReceipt previous, GogFamilyRemovalSelection selection, GogArchivePackageReceipt? revisedReplacement = null)
        {
            var replacement = selection.Choice.Replacement!;
            if (store.CurrentRollback(settings, _overview.CheckBinding, previous, replacement) ||
                !replacement.IsReplacementFor(previous) || FindReceipt(archive, replacement.Assignment.RelativePath, replacement.FileName) is not { } current ||
                current.GenerationId != replacement.GenerationId || current.PackageRevision != replacement.PackageRevision ||
                current.PayloadRevision != replacement.PayloadRevision || current.VersionLabel != replacement.VersionLabel ||
                current.Platform != replacement.Platform || current.Language != replacement.Language || current.GroupId != replacement.GroupId ||
                current.Assignment.ProductId != replacement.Assignment.ProductId || current.Assignment.BaseProductId != replacement.Assignment.BaseProductId ||
                current.Replacement != (revisedReplacement ?? replacement).Replacement ||
                current.SourceDirectory != replacement.SourceDirectory || current.SourceIdentity != replacement.SourceIdentity ||
                !current.Files.SequenceEqual(replacement.Files) || current.HasRemoval || current.Pending != null)
                return false;
            var order = GogArchivePublicationVersionComparer.Compare(current.VersionLabel, previous.VersionLabel);
            if (ByteEvidence(current).SequenceEqual(ByteEvidence(previous)) ||
                selection.Bulk && (order is not > 0 || !replacement.Replaces.Contains(GogArchivePredecessor.From(previous))) ||
                order is <= 0 ||
                order == null && (selection.Choice.Account == null || store.FamilyRemovalChecks == null ||
                    !store.FamilyRemovalChecks.ReadOffers(GogArchiveTarget.Capture(settings),
                    new HashSet<string>(StringComparer.Ordinal) { previous.Assignment.ProductId }, selection.Choice.Account).Any(offer => offer.SucceededAt != null &&
                    _overview.CheckBinding?.Continues(offer.Binding) == true && offer.Platform == previous.Platform && offer.Language == previous.Language &&
                    GogArchiveOfferBasis.MatchesOffer(current, offer) && !GogArchiveOfferBasis.MatchesOffer(previous, offer))))
                return false;
            using var source = archive.OpenDirectory(current.SourceDirectory);
            return source != null && MatchesFiles(archive, source, current, historicalReceipt: true);
        }
    }
}
