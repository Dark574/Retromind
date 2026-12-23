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

internal static class GogArchiveDownloadPlanning
{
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
        var plans = selected.ToArray();
        foreach (var plan in plans)
        {
            ct.ThrowIfCancellationRequested();
            if (plan.Offer.GroupId is not { Length: > 0 } group ||
                plan.ArchiveId != overview.Manifest.ArchiveId || !products.TryGetValue(plan.ProductId, out var product) ||
                plan.BaseProductId != product.BaseProductId || updateOnly && plan.Kind != GogArchivePlanKind.ReplaceDifferentPackage)
                continue;
            var parent = plan.BaseProductId == null ? null : products.GetValueOrDefault(plan.BaseProductId);
            var directory = await store.PlanDirectoryAsync(settings, product, parent, ct).ConfigureAwait(false);
            if (directory.RelativePath is not { } path || plan.RelativeDirectory != null && plan.RelativeDirectory != path)
                continue;

            var offer = plan.Offer;
            var revision = GogArchivePackageReceipt.CurrentRevision(product.Id, new(offer.Platform, offer.Language,
                group, offer.VersionLabel, offer.Files.Select(part => new GogArchiveFileMetadata(null, part.Name, part.Size, part.Md5)).ToArray()));
            var reason = plan.Kind == GogArchivePlanKind.ReplaceDifferentPackage
                ? GogArchiveDownloadReason.UpdateVariant :
                plan.GenerationIds.Length != 0 ? GogArchiveDownloadReason.ArchiveOffer :
                plan.RelativeDirectory == null ? GogArchiveDownloadReason.FirstArchive :
                overview.Receipts.Any(receipt => receipt.Assignment.ProductId == product.Id &&
                    receipt.Evidence == GogArchiveReceiptEvidence.Provider) ? GogArchiveDownloadReason.AdditionalVariant :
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
