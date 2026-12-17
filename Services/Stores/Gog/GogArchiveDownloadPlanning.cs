using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveOfferSnapshot(DownloadSettings Settings, GogArchiveOverview Overview, GogArchiveComparison Comparison);

internal sealed record GogArchivePlannedDownload(GogArchiveDownload Download, bool CreatesDirectory);

internal static class GogArchiveDownloadPlanning
{
    internal static async Task<IReadOnlyList<GogArchivePlannedDownload>> PrepareAsync(
        GogArchiveInventory inventory, GogArchiveManifestStore store, GogArchiveOfferSnapshot snapshot,
        IEnumerable<GogArchiveUpdatePlan> selected, CancellationToken ct, bool updateOnly = false, bool manualDownload = false)
    {
        var (settings, overview, comparison) = snapshot;
        if (!await IsCurrentAsync(inventory, store, snapshot, settings, ct).ConfigureAwait(false) ||
            inventory.ArchiveAccount(comparison.AccountGeneration) is not { } account)
            return [];

        var products = comparison.AccountProducts.ToDictionary(product => product.Id, StringComparer.Ordinal);
        var target = GogArchiveTarget.Capture(settings);
        var result = new List<GogArchivePlannedDownload>();
        var plans = selected.ToArray();
        var captured = await Task.Run(() => GogArchiveManifestStore.CaptureOriginalScope(settings, Guid.NewGuid(),
            plans.Select(p => p.ProductId).Distinct().ToArray()), ct).ConfigureAwait(false);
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
                ? (manualDownload ? GogArchiveDownloadReason.ManualVariantUpdate : GogArchiveDownloadReason.UpdateVariant) :
                plan.GenerationIds.Length != 0 ? GogArchiveDownloadReason.ArchiveOffer :
                plan.RelativeDirectory == null ? GogArchiveDownloadReason.FirstArchive :
                overview.Receipts.Any(receipt => receipt.Assignment.ProductId == product.Id &&
                    receipt.Evidence == GogArchiveReceiptEvidence.Provider) ? GogArchiveDownloadReason.AdditionalVariant :
                    GogArchiveDownloadReason.ArchiveOffer;
            var scope = captured?.For(product.Id, new(offer.Platform, offer.Language, group));
            var job = new GogArchiveDownload(target, account, product, parent, path, offer.Platform, offer.Language,
                group, revision, plan.GenerationIds, reason,
                reason == GogArchiveDownloadReason.UpdateVariant || scope != null ? settings.CleanupConsentFor(plan.ArchiveId) : null,
                OriginalScope: scope == null ? null : scope with
                {
                    Operation = Guid.NewGuid(),
                    OriginalsOnly = reason == GogArchiveDownloadReason.ManualVariantUpdate || scope.OriginalsOnly
                });
            if (job.IsValid)
                result.Add(new(job, directory.Kind == GogArchiveDirectoryPlanKind.New));
        }
        return result;
    }

    internal static async Task<bool> IsCurrentAsync(GogArchiveInventory inventory, GogArchiveManifestStore store,
        GogArchiveOfferSnapshot snapshot, DownloadSettings settings, CancellationToken ct) =>
        snapshot.Settings == settings && ReferenceEquals(snapshot.Comparison.AccountGeneration, inventory.ComparisonAccountGeneration) &&
        snapshot.Overview.CanCompare &&
        await Task.Run(() => store.IsCurrentOverview(settings, snapshot.Overview, ct), ct).ConfigureAwait(false);
}
