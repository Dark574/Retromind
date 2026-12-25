using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal Task RecordObservedOffersAsync(DownloadSettings selection, string account, IReadOnlyList<GogObservedOffer> offers) =>
        Task.Run(() =>
        {
            if (checks == null || !GogArchiveTarget.Capture(selection).IsConfirmed) return;
            try
            {
                using var archive = Open(selection);
                var manifest = Read(archive, verifyDirectories: false);
                if (manifest.Status != GogArchiveManifestStatus.Ready) return;
                var assignments = manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
                var observations = offers.Where(item => assignments.TryGetValue(item.Product.Id, out var assignment) &&
                    assignment.BaseProductId == item.Product.BaseProductId).Select(item =>
                {
                    var offer = item.Offer;
                    return new GogArchiveOfferObservation(item.Product.Id, offer.Platform, offer.Language, offer.GroupId,
                        offer.VersionLabel, GogArchiveOfferBasis.Revision(item.Product.Id, offer), "", [], null,
                        GogArchiveUpdateStatus.Unchecked, item.CheckedAt, item.CheckedAt, Offer: offer);
                }).ToArray();
                if (observations.Length == 0) return;
                var target = GogArchiveTarget.Capture(selection);
                var binding = ObserveCheckBinding(archive);
                var products = observations.Select(row => row.ProductId).ToHashSet(StringComparer.Ordinal);
                var overview = ReadOverview(archive, CancellationToken.None, checkMissingReceipts: false, integrityProducts: products);
                checks.RecordCleanupOffers(target, binding, observations, overview.Receipts);
                checks.RecordOffers(target, binding, account, observations);
            }
            catch (Exception ex) when (IsFileError(ex)) { checks.ReportObservationFailure(ex); }
        });

    private static GogArchiveContentObservation? VerifiedContent(GogArchivePackageReceipt receipt, EntryIdentity directory,
        IReadOnlyDictionary<string, FileStamp> verifiedParts, DateTimeOffset checkedAt)
    {
        if (receipt.Pending != null || receipt.HasRemoval || receipt.Files.IsDefaultOrEmpty ||
            receipt.Files.Length != verifiedParts.Count || receipt.Files.Any(part => !verifiedParts.ContainsKey(part.RelativePath)))
            return null;
        var parts = receipt.Files.Select(part =>
        {
            var stamp = verifiedParts[part.RelativePath];
            return new GogArchiveCheckPart(part.RelativePath, stamp,
                ClassifyIntegrityFile(part, receipt.SourceIdentity, directory, stamp, part.Sha256, removed: false));
        }).ToArray();
        return new(receipt.Assignment.ProductId, receipt.GenerationId, CheckReceiptKey(receipt), directory, checkedAt,
            parts.All(part => part.Finding == GogArchiveIntegrityFinding.Match) ? checkedAt : null, parts,
            GogArchiveIntegrityStatus.Complete);
    }

    // Display observations never participate in a mutation decision. A failure here
    // cannot change the result of an already committed archive operation.
    private void RecordArchiveCheckChanges(DownloadSettings selection, Archive archive, IEnumerable<string> changedFolders,
        params IReadOnlyList<GogArchiveContentObservation> content)
    {
        if (checks == null)
            return;
        try
        {
            if (content.Count != 0)
                checks.RecordContent(GogArchiveTarget.Capture(selection), ObserveCheckBinding(archive), content);
            RefreshLocalCheck(selection, changedFolders, archive);
        }
        catch (Exception ex) when (IsFileError(ex)) { checks.ReportObservationFailure(ex); }
    }

    internal Task RefreshLocalCheckAsync(DownloadSettings selection, IEnumerable<string> folders, CancellationToken ct) =>
        Task.Run(() =>
        {
            try { RefreshLocalCheck(selection, folders, ct: ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        });

    private void RefreshLocalCheck(DownloadSettings selection, IEnumerable<string> folders, Archive? archive = null,
        CancellationToken ct = default)
    {
        if (checks == null)
            return;
        var roots = folders.Where(IsRelativeDirectory).ToHashSet(StringComparer.Ordinal);
        if (roots.Count > 0)
            checks.RefreshLocal(CheckLocalInventory(selection, ct, captureObservation: true, progress: null, roots, archive), roots);
    }
}
