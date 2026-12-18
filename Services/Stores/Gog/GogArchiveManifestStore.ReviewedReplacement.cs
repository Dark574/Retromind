using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private GogArchiveCleanupPreview ProposeReviewedReplacementLinks(DownloadSettings selection,
        GogArchiveCleanupPreview preview, CancellationToken ct)
    {
        var overview = preview.Overview;
        if (checks == null || overview.CheckBinding is not { } binding || overview.Issues.Count != 0)
            return preview;

        var candidates = preview.Rows.Where(row => row.Reason == GogArchiveCleanupReason.NoReplacement &&
            row.Previous.Evidence == GogArchiveReceiptEvidence.Provider && !row.Previous.HasRemoval)
            .ToDictionary(row => row.Previous.GenerationId, StringComparer.Ordinal);
        var variants = overview.Receipts.Where(receipt => !receipt.HasRemoval &&
            receipt.Evidence == GogArchiveReceiptEvidence.Provider)
            .ToLookup(receipt => (receipt.Assignment.ProductId, (GogInstallPlatform?)receipt.Platform, receipt.Language));
        var products = variants.Where(group => group.Take(3).Count() == 2 &&
            group.Any(receipt => candidates.ContainsKey(receipt.GenerationId)))
            .Select(group => group.Key.ProductId).ToHashSet(StringComparer.Ordinal);
        var basis = new GogArchiveOfferBasis(overview);
        foreach (var offer in checks.ReadOffers(GogArchiveTarget.Capture(selection), products))
        {
            ct.ThrowIfCancellationRequested();
            if (!binding.Continues(offer.Binding) || basis.PublishedOffer(offer) is not { } published ||
                variants[(offer.ProductId, offer.Platform, offer.Language)]
                    .Where(receipt => receipt.GenerationId != published.GenerationId).Take(2).ToArray() is not [var previous] ||
                !candidates.TryGetValue(previous.GenerationId, out var row))
                continue;
            // The profile comparison nominates a pair. It cannot authorize removal.
            // The exact receipt variant, ownership, file stamps, contents and explicit
            // confirmation are still checked by the existing reviewed-cleanup path.
            var observedPair = offer.Status == GogArchiveUpdateStatus.UpdateAvailable &&
                offer.Generations is [var generation] && generation == previous.GenerationId &&
                offer.AttemptedAt >= previous.VerifiedUtc && offer.AttemptedAt <= published.VerifiedUtc ||
                offer.Status == GogArchiveUpdateStatus.Current && offer.MatchingGeneration == published.GenerationId &&
                offer.AttemptedAt >= published.VerifiedUtc;
            var proposed = published with { Predecessors = [GogArchivePredecessor.From(previous)] };
            if (!observedPair || !CanDocumentReviewedReplacement(preview, previous, proposed))
                continue;
            candidates[previous.GenerationId] = row with
            {
                Replacement = proposed,
                RemovalReplacement = proposed,
                CanCheck = true,
                Reason = GogArchiveCleanupReason.RecordedOfferMatch,
                ProposedReplacementLink = true
            };
        }
        return preview with { Rows = preview.Rows.Select(row => candidates.GetValueOrDefault(row.Previous.GenerationId) ?? row).ToArray() };
    }

    private static bool CanDocumentReviewedReplacement(GogArchiveCleanupPreview preview, GogArchivePackageReceipt previous,
        GogArchivePackageReceipt proposed)
    {
        var overview = preview.Overview;
        var actual = overview.Receipts.FirstOrDefault(receipt => receipt.GenerationId == proposed.GenerationId);
        if (actual is not { Replaces.IsEmpty: true, CleanupConsent: null, InstallCleanup: null, DownloadCompletion: null,
                OriginalPublication: null, HasRemoval: false } ||
            actual.PreparedByInstallation != null || actual.OriginalPublications().Any() ||
            previous.HasRemoval || previous.VerifiedUtc >= actual.VerifiedUtc || !proposed.IsReplacementFor(previous) ||
            ByteEvidence(proposed).SequenceEqual(ByteEvidence(previous)) ||
            proposed.Replaces is not [var link] || link != GogArchivePredecessor.From(previous) ||
            proposed != (actual with { Predecessors = proposed.Predecessors }) ||
            ReviewedPairConflict(overview, preview.References, previous, proposed) != null)
            return false;
        if (previous.Origin == GogArchiveReceiptOrigin.Downloaded)
            return IsReviewedManagedPair(previous, proposed);
        if (previous.Origin != GogArchiveReceiptOrigin.Adopted)
            return false;
        var assignment = overview.Manifest.Assignments.FirstOrDefault(entry => entry.ProductId == previous.Assignment.ProductId);
        var primary = previous.Files.FirstOrDefault(file => IsInstallerEntry(file.RelativePath));
        return assignment != null && primary != null && CanReviewAdoptedPair(overview, previous, proposed, assignment,
            new(previous.SourceDirectory, primary.RelativePath));
    }
}
