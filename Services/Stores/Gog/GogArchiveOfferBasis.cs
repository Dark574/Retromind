using System;
using System.Collections.Generic;
using System.Linq;

namespace Retromind.Services.Stores.Gog;

internal sealed class GogArchiveOfferBasis(GogArchiveOverview overview)
{
    private readonly Dictionary<string, GogArchiveAssignment> _assignments =
        overview.Manifest.Assignments.ToDictionary(item => item.ProductId, StringComparer.Ordinal);
    private readonly ILookup<string, GogArchivePackageReceipt> _receipts =
        overview.Receipts.ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);

    internal IEnumerable<GogArchiveOfferObservation> Create(IEnumerable<GogArchiveVariantComparison> rows, DateTimeOffset at)
    {
        foreach (var row in rows.Where(row => _assignments.ContainsKey(row.ProductId)))
        {
            var receipts = Relevant(row.ProductId, row.Platform, row.Language, row.MatchingGeneration).ToArray();
            var offer = row.ObservedOffer ?? row.Plan?.Offer;
            var successful = row.Status is GogArchiveUpdateStatus.Current or GogArchiveUpdateStatus.UpdateAvailable or
                GogArchiveUpdateStatus.NotOffered or GogArchiveUpdateStatus.NotInAccount or GogArchiveUpdateStatus.OfferWithoutReceipt;
            yield return new(row.ProductId, row.Platform, row.Language, offer?.GroupId, row.CurrentVersion,
                offer == null ? null : Revision(row.ProductId, offer), Key(row.ProductId, receipts),
                receipts.Select(receipt => receipt.GenerationId).ToArray(), row.MatchingGeneration,
                row.Status, at, successful ? at : null);
        }
    }

    internal bool IsCurrent(GogArchiveOfferObservation row, GogArchivePresence presence, GogArchiveCheckBinding? previous = null)
    {
        if (!_assignments.ContainsKey(row.ProductId))
            return false;
        var receipts = Relevant(row.ProductId, row.Platform, row.Language, row.MatchingGeneration).ToArray();
        if (row.Basis != Key(row.ProductId, receipts, previous))
            return false;
        return receipts.All(receipt => presence[row.ProductId].Any(set =>
            set.Receipt?.GenerationId == receipt.GenerationId && set.State == GogArchivePresenceState.Complete));
    }

    private IEnumerable<GogArchivePackageReceipt> Relevant(string product, GogInstallPlatform? platform, string? language,
        string? anchor) => _receipts[product].Where(receipt => !receipt.IsFullyRemoved && (anchor != null
        ? receipt.GenerationId == anchor
        : platform == null || receipt.Platform == platform && (receipt.Language == null || receipt.Language == language)));

    private string Key(string product, GogArchivePackageReceipt[] receipts, GogArchiveCheckBinding? previous = null) =>
        overview.Issues.Any(issue => issue.Pending?.Assignment.ProductId == product)
            ? GogArchiveManifestStore.CheckKey(overview.Issues.Where(issue => issue.Pending?.Assignment.ProductId == product)
                .Select(issue => issue.Pending!.GenerationId).Order(StringComparer.Ordinal).ToArray())
            : GogArchiveManifestStore.CheckKey(new
        {
            Assignment = _assignments.GetValueOrDefault(product),
            Receipts = receipts.OrderBy(receipt => receipt.GenerationId, StringComparer.Ordinal)
                .Select(receipt => new
                {
                    Scope = GogArchiveManifestStore.CheckReceiptKey(receipt),
                    Identity = ReceiptIdentity(receipt, previous)
                }).ToArray()
        });

    private Helpers.LinuxFileSystemHelper.EntryIdentity? ReceiptIdentity(GogArchivePackageReceipt receipt, GogArchiveCheckBinding? previous)
    {
        var identity = overview.Directories.GetValueOrDefault(receipt.Assignment.RelativePath)?.Metadata
            .FirstOrDefault(file => file.Name == receipt.FileName)?.Stamp.Identity;
        return previous != null && overview.CheckBinding is { } current ? current.InPreviousMount(identity, previous) : identity;
    }

    private static string Revision(string product, GogArchiveOffer offer) => GogArchivePackageReceipt.CurrentRevision(product,
        new(offer.Platform, offer.Language, offer.GroupId, offer.VersionLabel,
            offer.Files.Select(part => new GogArchiveFileMetadata(null, part.Name, part.Size, part.Md5)).ToArray()));
}
