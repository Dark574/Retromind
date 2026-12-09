using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveAdoptionSelection(string Source, GogArchivePackageResult Package);

internal sealed class GogArchiveAdoptionSession(GogArchiveManifestStore store, DownloadSettings settings,
    GogArchiveManifestSnapshot snapshot, GogArchiveReceiptIndex index, GogArchiveAdoptionSelection? selection,
    IProgress<GogArchiveAdoptionItem>? progress)
{
    internal List<GogArchiveAdoptionItem> Items { get; } = [];
    private bool _targetChanged;

    internal bool IncludesFolder(string relativePath) =>
        !_targetChanged && (selection == null || selection.Source == relativePath) &&
        snapshot.Assignments.Any(assignment => GogArchiveManifestStore.ContainsDirectory(assignment.RelativePath, relativePath));

    internal bool IncludesParts(IEnumerable<string> names) =>
        selection == null || names.Intersect(selection.Package.Parts.Select(part => part.Name), StringComparer.Ordinal).Any();

    internal GogArchivePackageReceipt? PreviouslyRecorded(string source, GogArchiveProduct product, GogArchiveVariant variant) =>
        index.Receipts.FirstOrDefault(receipt => receipt.SourceDirectory == source && receipt.MatchesOffer(product, variant) &&
            HasUsableMetadata(receipt) &&
            (selection == null || MatchesContent(receipt, selection.Package)) &&
            store.IsRecordedAtCurrentLocation(settings, snapshot, receipt));

    internal GogArchivePackageReceipt? PreviouslyRecordedHistory(string source, string revision, string payload) =>
        index.Receipts.FirstOrDefault(receipt => receipt.SourceDirectory == source &&
            receipt.Evidence == GogArchiveReceiptEvidence.Historical && receipt.PackageRevision == revision &&
            HasUsableMetadata(receipt) &&
            receipt.PayloadRevision == payload && (selection == null || MatchesContent(receipt, selection.Package)) &&
            store.IsRecordedAtCurrentLocation(settings, snapshot, receipt));

    internal void Publish(GogArchiveDirectoryResult directory, LinuxFileSystemHelper.EntryIdentity sourceIdentity,
        Func<bool> providerSessionCurrent, CancellationToken ct)
    {
        foreach (var package in directory.Packages)
        {
            ct.ThrowIfCancellationRequested();
            if (_targetChanged)
                break;
            var assignment = snapshot.Assignments.FirstOrDefault(candidate => candidate.ProductId == package.Product.Id &&
                GogArchiveManifestStore.ContainsDirectory(candidate.RelativePath, directory.RelativePath));
            if (assignment == null || selection != null && !MatchesSelection(package, selection.Package))
                continue;
            if (directory.Mapping == GogArchiveMappingStatus.Ambiguous || package.VariantAmbiguous ||
                package.Evidence == GogArchiveEvidence.Historical && selection == null ||
                package.RecordedReceipt?.Evidence == GogArchiveReceiptEvidence.Historical && selection == null)
            {
                Add(new(package.Product.Id, directory.RelativePath, GogArchiveAdoptionStatus.Rejected));
                continue;
            }
            if (package.RecordedReceipt is { } recorded)
            {
                Add(store.ConfirmPreviouslyRecorded(settings, snapshot, recorded, ct));
                continue;
            }
            Add(store.PublishPackage(settings, snapshot, assignment, directory.RelativePath, sourceIdentity,
                package, providerSessionCurrent, ct));
        }
    }

    private void Add(GogArchiveAdoptionItem result)
    {
        _targetChanged |= result.Status == GogArchiveAdoptionStatus.StaleAssignment;
        Items.Add(result);
        progress?.Report(result);
    }

    private bool HasUsableMetadata(GogArchivePackageReceipt receipt) => !index.Issues.Any(issue =>
        issue.RelativePath == "." ||
        (System.IO.Path.GetDirectoryName(issue.RelativePath) is { Length: > 0 } directory ? directory : ".") ==
        receipt.Assignment.RelativePath);

    private static bool MatchesSelection(GogArchivePackageResult current, GogArchivePackageResult selected)
    {
        if (current.Product.Id != selected.Product.Id || current.Variant.Platform != selected.Variant.Platform ||
            current.Variant.Language != selected.Variant.Language || current.Variant.GroupId != selected.Variant.GroupId ||
            current.LegacyRevision != selected.LegacyRevision || current.Parts.Count != selected.Parts.Count)
            return false;
        if (current.RecordedReceipt is { } receipt)
            return MatchesContent(receipt, selected);
        // Match the exact previously displayed bytes. A changed offer needs a new scan and explicit consent.
        return current.Parts.All(part => part.Sha256 != null &&
            selected.Parts.Any(prior => prior.Name == part.Name && prior.Sha256 == part.Sha256));
    }

    private static bool MatchesContent(GogArchivePackageReceipt receipt, GogArchivePackageResult selected) =>
        receipt.Assignment.ProductId == selected.Product.Id && receipt.Platform == selected.Variant.Platform &&
        receipt.Files.Length == selected.Parts.Count &&
        receipt.Files.All(file => selected.Parts.Any(part => part.Name == file.RelativePath && part.Sha256 == file.Sha256));
}

public sealed partial class GogArchiveInventory
{
    internal async Task<GogArchiveAdoptionResult> AdoptAsync(GogArchiveManifestStore store, DownloadSettings settings,
        GogArchiveManifestSnapshot snapshot, GogArchiveAdoptionSelection? selection,
        IProgress<GogArchiveInventoryProgress>? scanProgress = null, IProgress<GogArchiveAdoptionItem>? progress = null,
        CancellationToken ct = default)
    {
        if (snapshot.Status != GogArchiveManifestStatus.Ready || selection != null &&
            (selection.Package.VariantAmbiguous ||
             selection.Package.Evidence is not (GogArchiveEvidence.Current or GogArchiveEvidence.Historical)))
            return new([new(selection?.Package.Product.Id ?? string.Empty, selection?.Source ?? ".",
                GogArchiveAdoptionStatus.Rejected)], null);

        GogArchiveAdoptionSession? session = null;
        try
        {
            var index = await store.ReadPackagesAsync(settings, snapshot, ct).ConfigureAwait(false);
            if (index.Issues.Any(issue => issue is { RelativePath: ".", Problem: GogArchiveReceiptProblem.Unsafe }))
                return new([new(selection?.Package.Product.Id ?? string.Empty, selection?.Source ?? ".",
                    GogArchiveAdoptionStatus.StaleAssignment)], null);
            session = new GogArchiveAdoptionSession(store, settings, snapshot, index, selection, progress);
            var outcome = await ScanAsync(settings, progress: scanProgress, ct: ct, adoption: session).ConfigureAwait(false);
            if (selection != null && session.Items.Count == 0)
                session.Items.Add(new(selection.Package.Product.Id, selection.Source, GogArchiveAdoptionStatus.Rejected));
            return new(session.Items.ToArray(), outcome.Metrics, ReadStatus: outcome.ReadStatus,
                CatalogStatus: outcome.CatalogStatus);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(session?.Items.ToArray() ?? [], null, Cancelled: true);
        }
    }
}
