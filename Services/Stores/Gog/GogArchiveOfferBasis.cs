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
            // Restricted plans authorize a download, but carry no provider observation.
            var offer = row.ObservedOffer;
            var checkedAt = row.CheckedAt ?? at;
            yield return new(row.ProductId, row.Platform, row.Language, offer?.GroupId ?? row.Plan?.Offer.GroupId, row.CurrentVersion,
                offer == null ? null : Revision(row.ProductId, offer), Key(row.ProductId, receipts),
                receipts.Select(receipt => receipt.GenerationId).ToArray(), row.MatchingGeneration,
                row.Status, checkedAt, offer != null ? checkedAt : null, Offer: offer, Problem: row.Problem);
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

    // A provider observation survives receipt publication, retirement, and a failed
    // subsequent request. Re-evaluate the authoritative offer against complete sets.
    internal GogArchiveOfferObservation RecognizePublishedOffer(GogArchiveOfferObservation row, GogArchivePresence presence)
    {
        if (row.Problem == null && row.CheckProblem is { } problem)
            row = row with { Problem = problem };
        // These diagnostics depend on the archive evidence read by the attempt.
        // Provider failures and provider-side observations remain independent.
        if ((row.Problem is { Issue: GogArchiveCheckIssue.PublicationPending } &&
            !overview.Issues.Any(issue => issue.Pending?.Assignment.ProductId == row.ProductId)) ||
            (row.Problem is { Issue: GogArchiveCheckIssue.AmbiguousVariant or GogArchiveCheckIssue.ConflictingEvidence or
                GogArchiveCheckIssue.UnconfirmedRelationship } && !string.IsNullOrEmpty(row.Basis) &&
            row.Basis != Key(row.ProductId, Relevant(row.ProductId, row.Platform, row.Language, row.MatchingGeneration).ToArray(), row.Binding)))
            row = row with { Status = GogArchiveUpdateStatus.Unchecked, Problem = null };
        if (row.SucceededAt == null || row.Platform == null || string.IsNullOrEmpty(row.Language))
            return row;
        var prior = row.SucceededAt == row.AttemptedAt ? row.Status : row.LastSuccessfulStatus;
        var matching = PublishedOffer(row, presence);
        if (matching != null)
            return row with { Status = GogArchiveUpdateStatus.Current, MatchingGeneration = matching.GenerationId,
                Generations = [matching.GenerationId], Basis = Key(row.ProductId, [matching]),
                Problem = row.Problem?.Issue == GogArchiveCheckIssue.MissingReceipt ? null : row.Problem };
        // A missing or changed matching set is a local finding, not evidence that
        // the provider offers a newer version. Only a different known variant can
        // establish an update from a complete, verified provider observation.
        var candidates = _receipts[row.ProductId].Where(receipt => !receipt.HasRemoval &&
            receipt.Evidence == GogArchiveReceiptEvidence.Provider && receipt.Platform == row.Platform &&
            receipt.Language == row.Language).ToArray();
        if (candidates.Select(receipt => receipt.GroupId).Distinct(StringComparer.Ordinal).Take(2).Count() > 1)
            candidates = candidates.Where(receipt => receipt.GroupId == row.GroupId).ToArray();
        if ((prior == GogArchiveUpdateStatus.UpdateAvailable || row.Offer != null) && row.Revision != null && candidates.Length != 0 &&
            candidates.All(receipt => !MatchesOffer(receipt, row)) &&
            !candidates.Any(receipt => !row.Generations.Contains(receipt.GenerationId) && receipt.VerifiedUtc > row.SucceededAt))
            return row with { Status = GogArchiveUpdateStatus.UpdateAvailable, MatchingGeneration = null,
                Generations = candidates.Select(receipt => receipt.GenerationId).ToArray(), Basis = Key(row.ProductId, candidates) };
        return row with { Status = GogArchiveUpdateStatus.Unchecked, MatchingGeneration = null };
    }

    // A missing provider receipt is a property of the currently assigned sets.
    // Unknown-language original installers are kept as their own scope; a
    // provider receipt for another language must not hide them.
    internal static ILookup<(GogInstallPlatform? Platform, string? Language), string> MissingReceiptSets(
        IEnumerable<GogArchiveInstallerPresence> presence, IEnumerable<GogArchiveLocalFinding> findings)
    {
        var sets = presence.Where(set => set.Receipt is { IsFullyRemoved: false, HasRemoval: false } receipt
                ? receipt.Evidence != GogArchiveReceiptEvidence.Provider
                : set.Receipt == null && set.File != null)
            .Select(set => (Key: (Platform: set.Platform ?? (set.File != null ?
                (GogInstallPlatform?)(GogArchiveInstallerParts.IsWindowsEntry(set.File) ? GogInstallPlatform.Windows : GogInstallPlatform.Linux) : null),
                set.Language), Path: set.File == null ? set.Directory :
                set.Directory == "." ? set.File : System.IO.Path.Combine(set.Directory, set.File)));
        var candidates = findings.Where(finding => finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate &&
                !finding.NeedsAssignment && finding.Installer?.AdditionalPart != true &&
                GogArchiveInventory.LooksLikeInstaller(finding.Path) && !GogArchiveInstallerParts.IsPart(finding.Path))
            .Select(finding => (Key: ((GogInstallPlatform?)(GogArchiveInstallerParts.IsWindowsEntry(finding.Path)
                ? GogInstallPlatform.Windows : GogInstallPlatform.Linux), (string?)null), Path: finding.Path));
        return sets.Concat(candidates).Distinct().ToLookup(set => set.Key, set => set.Path);
    }

    internal static GogArchiveCheckProblem? ApplicableProblem(GogArchiveCheckProblem? problem, bool missingReceipt) =>
        problem?.Issue == GogArchiveCheckIssue.MissingReceipt && !missingReceipt ? null :
            problem ?? (missingReceipt ? new(GogArchiveCheckIssue.MissingReceipt) : null);

    internal GogArchivePackageReceipt? PublishedOffer(GogArchiveOfferObservation row, GogArchivePresence? presence = null)
    {
        if (row.SucceededAt == null || row.Platform == null || string.IsNullOrEmpty(row.Language) ||
            string.IsNullOrEmpty(row.Revision) || overview.Issues.Any(issue => issue.Pending?.Assignment.ProductId == row.ProductId))
            return null;
        return _receipts[row.ProductId].Where(receipt => !receipt.HasRemoval &&
            receipt.Evidence == GogArchiveReceiptEvidence.Provider && receipt.Platform == row.Platform &&
            receipt.Language == row.Language && MatchesOffer(receipt, row) &&
            (presence == null || presence[row.ProductId].Any(set => set.Receipt?.GenerationId == receipt.GenerationId &&
                set.State == GogArchivePresenceState.Complete))).OrderByDescending(receipt => receipt.VerifiedUtc).FirstOrDefault();
    }

    internal static bool MatchesOffer(GogArchivePackageReceipt receipt, GogArchiveOfferObservation row) =>
        receipt.PackageRevision == row.Revision || row.Offer is { } offer &&
        receipt.Files.Length == offer.Files.Length && offer.Files.All(part => receipt.Files.Any(file =>
            file.RelativePath == part.Name && file.Size == part.Size &&
            string.Equals(file.ProviderMd5, part.Md5, StringComparison.OrdinalIgnoreCase)));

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

    internal static string Revision(string product, GogArchiveOffer offer) => GogArchivePackageReceipt.CurrentRevision(product,
        new(offer.Platform, offer.Language, offer.GroupId, offer.VersionLabel,
            offer.Files.Select(part => new GogArchiveFileMetadata(null, part.Name, part.Size, part.Md5)).ToArray()));
}
