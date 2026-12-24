using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveOfferSnapshot(DownloadSettings Settings, GogArchiveOverview Overview, GogArchiveComparison Comparison);

internal sealed record GogArchivePlannedDownload(GogArchiveDownload Download, bool CreatesDirectory);

internal sealed record GogManualArchiveChoice(GogArchivePlannedDownload Planned, bool Present, bool Pending,
    long DownloadBytes, bool EstimateIsUpperBound)
{
    internal GogArchiveDownload Download => Planned.Download;
    internal bool NeedsQueue => !Present && !Pending;
}

internal sealed record GogManualArchiveFamily(GogArchiveOfferSnapshot Snapshot, GogManualArchiveChoice Main,
    GogManualArchiveChoice[] Dlcs, int UnavailableDlc);

internal static class GogArchiveDownloadPlanning
{
    internal static async Task<GogManualArchiveFamily?> PrepareManualFamilyAsync(GogArchiveInventory inventory,
        GogArchiveManifestStore store, GogArchiveOfferSnapshot snapshot, GogArchiveUpdatePlan plan,
        bool dlcOnly, Func<GogArchiveDownload, bool> isPending, CancellationToken ct)
    {
        var plans = new List<GogArchiveUpdatePlan> { plan };
        var unavailableDlc = 0;
        if (plan.Kind != GogArchivePlanKind.RestrictedArchiveOffer && plan.BaseProductId == null && snapshot.Comparison.AccountProducts.Any(product => product.BaseProductId == plan.ProductId))
        {
            var comparison = await inventory.CompareArchiveAsync(store, snapshot.Settings, snapshot.Overview,
                plan.ProductId, ct: ct, onlySelected: true, knownCatalog: snapshot.Comparison.AccountProducts,
                includeCurrentDownload: true, selectedFamily: (plan.Offer.Platform, plan.Offer.Language)).ConfigureAwait(false);
            if (!ReferenceEquals(snapshot.Comparison.AccountGeneration, comparison.AccountGeneration) ||
                comparison.Status is not (GogArchiveComparisonStatus.Complete or GogArchiveComparisonStatus.Partial))
                return null;
            var basePlan = comparison.Variants.Select(row => row.Plan).FirstOrDefault(candidate => candidate != null &&
                candidate.ProductId == plan.ProductId && GogArchiveOfferBasis.Revision(candidate.ProductId, candidate.Offer) ==
                GogArchiveOfferBasis.Revision(plan.ProductId, plan.Offer));
            if (basePlan == null) return null;
            plans = [basePlan, .. comparison.Variants.Select(row => row.Plan).OfType<GogArchiveUpdatePlan>()
                .Where(candidate => candidate.BaseProductId == plan.ProductId)];
            var children = comparison.AccountProducts.Where(product => product.BaseProductId == plan.ProductId)
                .Select(product => product.Id).ToHashSet(StringComparer.Ordinal);
            unavailableDlc = comparison.Variants.Where(row => children.Contains(row.ProductId) &&
                row.Plan == null && row.Problem?.IsFailure == true).Select(row => row.ProductId).Distinct().Count();
            snapshot = snapshot with { Comparison = comparison };
        }
        var prepared = await PrepareAsync(inventory, store, snapshot, plans, ct).ConfigureAwait(false);
        if (!prepared.Any(candidate => candidate.Download.Product.Id == plan.ProductId)) return null;
        var offerByProduct = plans.ToDictionary(candidate => candidate.ProductId);
        var products = prepared.Select(candidate => candidate.Download.Product.Id).ToHashSet(StringComparer.Ordinal);
        var presence = await Task.Run(() => store.ReadSelectedPresence(snapshot.Settings, snapshot.Overview, products, ct), ct).ConfigureAwait(false);
        if (!presence.Available) return null;
        var choices = prepared.Select(candidate => DescribeManualDownload(candidate, offerByProduct[candidate.Download.Product.Id], presence,
            isPending(candidate.Download))).ToArray();
        var main = choices.Single(candidate => candidate.Download.Product.Id == plan.ProductId);
        if (dlcOnly && !main.Present) return null;
        var dlcs = choices.Where(candidate => candidate != main).OrderBy(candidate => candidate.Download.Product.Title,
            StringComparer.CurrentCultureIgnoreCase).ToArray();
        return new(snapshot, main, dlcs, unavailableDlc);
    }

    internal static async Task<IReadOnlyList<GogArchivePlannedDownload>> PrepareAsync(
        GogArchiveInventory inventory, GogArchiveManifestStore store, GogArchiveOfferSnapshot snapshot,
        IEnumerable<GogArchiveUpdatePlan> selected, CancellationToken ct, bool updateOnly = false)
    {
        var (settings, overview, comparison) = snapshot;
        if (!await IsCurrentAsync(inventory, store, snapshot, settings, ct).ConfigureAwait(false) ||
            inventory.ArchiveAccount(comparison.AccountGeneration) is not { } account)
            return [];

        var products = comparison.AccountProducts.ToDictionary(product => product.Id, StringComparer.Ordinal);
        var target = GogArchiveTarget.Capture(settings);
        var result = new List<GogArchivePlannedDownload>();
        var plans = selected.Where(plan => plan.Offer.GroupId is { Length: > 0 } &&
            plan.ArchiveId == overview.Manifest.ArchiveId && products.TryGetValue(plan.ProductId, out var product) &&
            plan.BaseProductId == product.BaseProductId && (!updateOnly || plan.Kind == GogArchivePlanKind.ReplaceDifferentPackage))
            .Select(plan => (Plan: plan, Product: products[plan.ProductId],
                Parent: plan.BaseProductId == null ? null : products.GetValueOrDefault(plan.BaseProductId))).ToArray();
        if (plans.Length == 0) return result;
        var directories = await store.PlanDirectoriesAsync(settings, overview.Manifest,
            plans.Select(entry => (entry.Product, entry.Parent)), ct).ConfigureAwait(false);
        var archivedProducts = overview.Receipts.Where(receipt => receipt.Evidence == GogArchiveReceiptEvidence.Provider)
            .Select(receipt => receipt.Assignment.ProductId).ToHashSet(StringComparer.Ordinal);
        foreach (var (plan, product, parent) in plans)
        {
            ct.ThrowIfCancellationRequested();
            if (!directories.TryGetValue(product.Id, out var directory) || directory.RelativePath is not { } path ||
                plan.RelativeDirectory != null && plan.RelativeDirectory != path)
                continue;

            var offer = plan.Offer;
            var group = offer.GroupId!;
            var revision = GogArchivePackageReceipt.CurrentRevision(product.Id, new(offer.Platform, offer.Language,
                group, offer.VersionLabel, offer.Files.Select(part => new GogArchiveFileMetadata(null, part.Name, part.Size, part.Md5)).ToArray()));
            var reason = plan.Kind == GogArchivePlanKind.RestrictedArchiveOffer ? GogArchiveDownloadReason.RestrictedArchiveOffer :
                plan.Kind == GogArchivePlanKind.ReplaceDifferentPackage
                ? GogArchiveDownloadReason.UpdateVariant :
                plan.GenerationIds.Length != 0 ? GogArchiveDownloadReason.ArchiveOffer :
                plan.RelativeDirectory == null ? GogArchiveDownloadReason.FirstArchive :
                archivedProducts.Contains(product.Id) ? GogArchiveDownloadReason.AdditionalVariant :
                    GogArchiveDownloadReason.ArchiveOffer;
            var job = new GogArchiveDownload(target, account, product, parent, path, offer.Platform, offer.Language,
                group, revision, plan.GenerationIds, reason,
                reason == GogArchiveDownloadReason.UpdateVariant ? settings.CleanupConsentFor(plan.ArchiveId) : null,
                ImportedCleanupConsent: reason == GogArchiveDownloadReason.UpdateVariant ? settings.ConfirmedGogImportedCleanupConsent : null,
                Predecessor: plan.Predecessor);
            if (job.IsValid)
                result.Add(new(job, directory.Kind == GogArchiveDirectoryPlanKind.New));
        }
        return result;
    }

    internal static GogManualArchiveChoice DescribeManualDownload(GogArchivePlannedDownload planned,
        GogArchiveUpdatePlan offer, GogArchivePresence presence, bool pending)
    {
        var download = planned.Download;
        if (download.Reason == GogArchiveDownloadReason.UpdateVariant)
            planned = planned with { Download = download with { Reason = GogArchiveDownloadReason.ManualVariantUpdate,
                CleanupConsent = null, ImportedCleanupConsent = null } };
        var parts = offer.Offer.Files;
        var sets = presence[download.Product.Id].ToArray();
        var identical = sets.Where(set => set.Receipt is { } receipt && !receipt.HasRemoval &&
            receipt.Evidence == GogArchiveReceiptEvidence.Provider && receipt.Assignment.BaseProductId == offer.BaseProductId &&
            receipt.Platform == offer.Offer.Platform && receipt.Language == offer.Offer.Language &&
            receipt.Files.Length == parts.Length && parts.All(part => receipt.Files.Any(file =>
                file.RelativePath == part.Name && file.Size == part.Size &&
                string.Equals(file.ProviderMd5, part.Md5, StringComparison.OrdinalIgnoreCase)))).ToArray();
        if (identical.Any(set => set.State == GogArchivePresenceState.Complete))
            return new(planned, true, false, 0, false);
        if (pending)
            return new(planned, false, true, 0, false);
        var bytes = parts.Aggregate(0L, (total, part) => StoreDiskSpaceHelper.SaturatingAdd(total, part.Size));
        var estimate = !presence.Available || sets.Any(set => set.State is GogArchivePresenceState.Unknown or GogArchivePresenceState.Unassessable);
        // Missing parts of a documented generation can be repaired in place.
        // Confirm every retained part against its recorded file identity first.
        foreach (var set in identical.Where(set => set.State == GogArchivePresenceState.Incomplete &&
            set.MissingParts is { Count: > 0 } && set.Receipt!.PackageRevision == download.ProviderRevision))
        {
            if (set.CheckedParts == null || set.Receipt!.Files.Any(file => !set.MissingParts!.Contains(file.RelativePath) &&
                (set.CheckedParts.GetValueOrDefault(file.RelativePath) is not { } stamp || !file.RecordedFileIdentity.MatchesLocalObservation(stamp))))
                continue;
            bytes = Math.Min(bytes, parts.Where(part => set.MissingParts!.Contains(part.Name))
                .Aggregate(0L, (total, part) => StoreDiskSpaceHelper.SaturatingAdd(total, part.Size)));
        }
        return new(planned, false, false, bytes, estimate);
    }

    // A streaming comparison has already established the assignment and checked the
    // provider package. The queue's existing execution checks revalidate the target.
    internal static IEnumerable<GogArchiveDownload> ObservedUpdates(GogArchiveInventory inventory,
        DownloadSettings settings, GogArchiveOverview overview, GogArchiveComparison comparison)
    {
        if (inventory.ArchiveAccount(comparison.AccountGeneration) is not { } account)
            yield break;
        var products = comparison.AccountProducts.ToDictionary(product => product.Id, StringComparer.Ordinal);
        foreach (var row in comparison.Variants)
        {
            if (row is not { Status: GogArchiveUpdateStatus.UpdateAvailable, Plan: { Kind: GogArchivePlanKind.ReplaceDifferentPackage } plan } ||
                plan.RelativeDirectory is not { } path || plan.Offer.GroupId is not { Length: > 0 } group ||
                !products.TryGetValue(plan.ProductId, out var product) || product.BaseProductId != plan.BaseProductId ||
                plan.ArchiveId != overview.Manifest.ArchiveId)
                continue;
            var offer = plan.Offer;
            var job = new GogArchiveDownload(GogArchiveTarget.Capture(settings), account, product,
                plan.BaseProductId == null ? null : products.GetValueOrDefault(plan.BaseProductId),
                path, offer.Platform, offer.Language, group, GogArchiveOfferBasis.Revision(product.Id, offer),
                plan.GenerationIds, GogArchiveDownloadReason.UpdateVariant, settings.CleanupConsentFor(plan.ArchiveId),
                ImportedCleanupConsent: settings.ConfirmedGogImportedCleanupConsent, Predecessor: plan.Predecessor);
            if (job.IsValid) yield return job;
        }
    }

    internal static async Task<bool> IsCurrentAsync(GogArchiveInventory inventory, GogArchiveManifestStore store,
        GogArchiveOfferSnapshot snapshot, DownloadSettings settings, CancellationToken ct) =>
        snapshot.Settings == settings && ReferenceEquals(snapshot.Comparison.AccountGeneration, inventory.ComparisonAccountGeneration) &&
        snapshot.Overview.CanCompare &&
        await Task.Run(() => store.IsCurrentOverview(settings, snapshot.Overview, ct), ct).ConfigureAwait(false);
}
