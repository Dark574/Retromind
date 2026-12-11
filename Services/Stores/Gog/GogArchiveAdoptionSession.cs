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
    IProgress<GogArchiveAdoptionItem>? progress, IReadOnlySet<string>? importProducts, bool includeHistorical,
    ILookup<string, GogArchiveInstallerReference?>? importInstallers)
{
    private readonly ILookup<string, GogArchivePackageReceipt> _receiptsBySource =
        index.Receipts.ToLookup(receipt => receipt.SourceDirectory, FileSystemPathIdentity.Comparer);
    internal List<GogArchiveAdoptionItem> Items { get; } = [];
    private bool _targetChanged;
    internal bool IsImport => importProducts != null;
    internal bool VerifyHistorical => !IsImport || includeHistorical;
    internal IEnumerable<GogArchiveInstallerReference> BoundInstallers => snapshot.Assignments.SelectMany(assignment => assignment.BoundInstallers);

    internal bool IncludesFolder(string relativePath) =>
        !_targetChanged && (selection == null || selection.Source == relativePath) &&
        snapshot.Assignments.Any(assignment => IncludesProduct(assignment.ProductId) &&
            IncludesImportSelection(relativePath, assignment.ProductId) &&
            GogArchiveManifestStore.ContainsDirectory(assignment.RelativePath, relativePath));

    internal bool IncludesProduct(string productId) => importProducts == null || importProducts.Contains(productId);

    internal bool IncludesCandidate(string relativePath, string productId) => IsImport
        ? !_targetChanged && IncludesProduct(productId) && IncludesImportSelection(relativePath, productId) &&
            snapshot.Assignments.Any(assignment => assignment.ProductId == productId &&
            (assignment.HasDirectoryScope && GogArchiveManifestStore.ContainsDirectory(assignment.RelativePath, relativePath) ||
             assignment.BoundInstallers.Any(reference => reference.Directory == relativePath))) : IncludesFolder(relativePath);

    internal bool IsExpectedArchive(StoreDirectoryDeletionHelper.DirectoryIdentity directory) =>
        directory.Entry == snapshot.DirectoryIdentity && FileSystemPathIdentity.Equals(directory.Path, snapshot.Root);

    internal IEnumerable<GogArchivePackageReceipt> RecordedForImport(string source) =>
        _receiptsBySource[source].Where(receipt => IncludesProduct(receipt.Assignment.ProductId) &&
            IncludesImportSelection(source, receipt.Assignment.ProductId, receipt.Files.Select(file => file.RelativePath)) &&
            HasUsableMetadata(receipt) &&
            store.IsRecordedAtCurrentLocation(settings, snapshot, receipt));

    internal bool IncludesInstaller(string relativePath, string productId, IEnumerable<string> names) =>
        IncludesImportSelection(relativePath, productId, names) &&
        snapshot.Assignments.Any(assignment => assignment.ProductId == productId &&
            GogArchiveManifestStore.IncludesInstaller(snapshot.Assignments, assignment, relativePath, names));

    // A folder assignment covers its existing directory scope. A set assignment only covers the chosen entry point.
    private bool IncludesImportSelection(string relativePath, string productId, IEnumerable<string>? names = null) =>
        importInstallers == null || importInstallers[productId].Any(reference => reference == null ||
            reference.Directory == relativePath && (names == null || names.Contains(reference.FileName, StringComparer.Ordinal)));

    internal bool IncludesParts(IEnumerable<string> names) =>
        selection == null || names.Intersect(selection.Package.Parts.Select(part => part.Name), StringComparer.Ordinal).Any();

    internal GogArchivePackageReceipt? PreviouslyRecorded(string source, GogArchiveProduct product, GogArchiveVariant variant) =>
        _receiptsBySource[source].FirstOrDefault(receipt => receipt.MatchesOffer(product, variant) &&
            HasUsableMetadata(receipt) &&
            (selection == null || MatchesContent(receipt, selection.Package)) &&
            store.IsRecordedAtCurrentLocation(settings, snapshot, receipt));

    internal GogArchivePackageReceipt? PreviouslyRecordedHistory(string source, string revision, string payload) =>
        _receiptsBySource[source].FirstOrDefault(receipt => receipt.Evidence == GogArchiveReceiptEvidence.Historical && receipt.PackageRevision == revision &&
            HasUsableMetadata(receipt) &&
            receipt.PayloadRevision == payload && (selection == null || MatchesContent(receipt, selection.Package)) &&
            store.IsRecordedAtCurrentLocation(settings, snapshot, receipt));

    internal void Publish(GogArchiveDirectoryResult directory, LinuxFileSystemHelper.EntryIdentity sourceIdentity,
        Func<bool> providerSessionCurrent, Func<string, bool> isLocalFile, CancellationToken ct)
    {
        foreach (var package in directory.Packages)
        {
            ct.ThrowIfCancellationRequested();
            if (_targetChanged)
                break;
            var names = package.Parts.Select(part => part.Name);
            if (!IncludesImportSelection(directory.RelativePath, package.Product.Id, names))
                continue;
            var assignment = snapshot.Assignments.FirstOrDefault(candidate => candidate.ProductId == package.Product.Id &&
                GogArchiveManifestStore.IncludesInstaller(snapshot.Assignments, candidate, directory.RelativePath, names));
            if (assignment == null || !IncludesProduct(package.Product.Id) || selection != null && !MatchesSelection(package, selection.Package))
                continue;
            if (IsImport && package.RecordedReceipt is { } unchanged)
            {
                AddResult(store.ConfirmPreviouslyRecorded(settings, snapshot, unchanged, ct) with { Evidence = unchanged.Evidence ==
                    GogArchiveReceiptEvidence.Historical ? GogArchiveEvidence.Historical : GogArchiveEvidence.Recorded });
                continue;
            }
            if (directory.Mapping == GogArchiveMappingStatus.Ambiguous || package.VariantAmbiguous ||
                package.Evidence == GogArchiveEvidence.Historical && selection == null && !includeHistorical ||
                package.RecordedReceipt?.Evidence == GogArchiveReceiptEvidence.Historical && selection == null)
            {
                var issue = directory.Mapping == GogArchiveMappingStatus.Ambiguous || package.VariantAmbiguous
                    ? GogArchiveAdoptionIssue.Ambiguous : GogArchiveAdoptionIssue.None;
                AddResult(new(package.Product.Id, directory.RelativePath, GogArchiveAdoptionStatus.Rejected, Evidence: package.Evidence,
                    Issue: issue));
                continue;
            }
            if (package.RecordedReceipt is { } recorded)
            {
                AddResult(store.ConfirmPreviouslyRecorded(settings, snapshot, recorded, ct));
                continue;
            }
            var result = store.PublishPackage(settings, snapshot, assignment, directory.RelativePath, sourceIdentity,
                package, providerSessionCurrent, ct);
            var parts = package.Parts.Where(part => part.Status is not
                (GogArchivePartStatus.Verified or GogArchivePartStatus.Recorded or GogArchivePartStatus.Unchecked)).ToArray();
            AddResult(result with { Evidence = package.Evidence, PartIssues = parts,
                Issue = package.Evidence == GogArchiveEvidence.Unverified && package.LegacyRevision == null
                    ? GogArchiveAdoptionIssue.ProviderMetadataUnavailable : GogArchiveAdoptionIssue.None });

            void AddResult(GogArchiveAdoptionItem item) => Add(IsImport ? item with
            {
                ProductTitle = package.Product.HasKnownTitle ? package.Product.Title : assignment.ProductTitle,
                LocalFiles = names.Where(isLocalFile).Distinct(StringComparer.Ordinal).ToArray()
            } : item);
        }
    }

    internal void IncludeUnverifiedAssignments(Func<string, GogArchiveAdoptionIssue> explain,
        Func<string, GogArchiveProduct?> findProduct, Func<GogArchiveInstallerReference, IReadOnlyList<string>> findLocalFiles)
    {
        var handled = Items.Select(item => item.ProductId).ToHashSet(StringComparer.Ordinal);
        foreach (var assignment in snapshot.Assignments)
            if (IncludesProduct(assignment.ProductId) && !handled.Contains(assignment.ProductId))
            {
                var product = findProduct(assignment.ProductId);
                Add(new(assignment.ProductId, assignment.RelativePath, GogArchiveAdoptionStatus.Rejected,
                    Evidence: GogArchiveEvidence.Unverified, Issue: explain(assignment.ProductId))
                {
                    ProductTitle = product is { HasKnownTitle: true } ? product.Title : assignment.ProductTitle,
                    LocalFiles = assignment.BoundInstallers.Where(reference =>
                            IncludesImportSelection(reference.Directory, assignment.ProductId, [reference.FileName]))
                        .SelectMany(findLocalFiles).Distinct(StringComparer.Ordinal).ToArray()
                });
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
    private sealed record ImportVerification(GogArchiveTarget Target, GogArchiveManifestSnapshot Scope, object Account,
        DateTimeOffset Finished, IReadOnlyList<GogArchiveAdoptionItem> Issues);

    private ImportVerification? _lastImportVerification;

    internal object? ResolveImportVerificationAccount(object expected) => auth.ResolveCatalogAccountGeneration(expected);

    internal IEnumerable<GogArchiveAdoptionItem> ReadImportVerificationIssues(DownloadSettings selection, GogArchiveOverview overview)
    {
        var report = Volatile.Read(ref _lastImportVerification);
        if (report == null || report.Target != GogArchiveTarget.Capture(selection) ||
            report.Scope.ArchiveId != overview.Manifest.ArchiveId || report.Scope.DirectoryIdentity != overview.Manifest.DirectoryIdentity ||
            !ReferenceEquals(report.Account, auth.CatalogAccountGeneration))
            return [];

        var unchanged = overview.Manifest.Assignments.Intersect(report.Scope.Assignments)
            .Select(assignment => assignment.ProductId).ToHashSet(StringComparer.Ordinal);
        var renewed = overview.Receipts.Where(receipt => receipt.VerifiedUtc > report.Finished)
            .Select(receipt => receipt.Assignment.ProductId).ToHashSet(StringComparer.Ordinal);
        return report.Issues.Where(item => unchanged.Contains(item.ProductId) && !renewed.Contains(item.ProductId));
    }

    internal async Task<GogArchiveAdoptionResult> AdoptAsync(GogArchiveManifestStore store, DownloadSettings settings,
        GogArchiveManifestSnapshot snapshot, GogArchiveAdoptionSelection? selection,
        IProgress<GogArchiveInventoryProgress>? scanProgress = null, IProgress<GogArchiveAdoptionItem>? progress = null,
        CancellationToken ct = default, IReadOnlySet<string>? importProducts = null, bool includeHistorical = false,
        ILookup<string, GogArchiveInstallerReference?>? importInstallers = null, object? expectedAccount = null,
        GogArchiveVerificationCancellation? cancellation = null)
    {
        if (snapshot.Status != GogArchiveManifestStatus.Ready || selection != null &&
            (selection.Package.VariantAmbiguous ||
             selection.Package.Evidence is not (GogArchiveEvidence.Current or GogArchiveEvidence.Historical)))
            return new([new(selection?.Package.Product.Id ?? string.Empty, selection?.Source ?? ".",
                GogArchiveAdoptionStatus.Rejected)], null);

        var account = importProducts == null ? null : expectedAccount ?? auth.CatalogAccountGeneration;
        var diagnostics = importProducts == null ? null : new GogArchiveImportHttpDiagnostics();
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        GogArchiveAdoptionSession? session = null;
        GogArchiveAdoptionResult? result = null;
        try
        {
            var index = await store.ReadPackagesAsync(settings, snapshot, ct).ConfigureAwait(false);
            if (index.Issues.Any(issue => issue is { RelativePath: ".", Problem: GogArchiveReceiptProblem.Unsafe }))
                return new([new(selection?.Package.Product.Id ?? string.Empty, selection?.Source ?? ".",
                    GogArchiveAdoptionStatus.StaleAssignment)], null);
            session = new GogArchiveAdoptionSession(store, settings, snapshot, index, selection, progress, importProducts,
                importProducts != null && includeHistorical, importInstallers);
            var outcome = await ScanAsync(settings, progress: scanProgress, ct: ct, adoption: session,
                expectedAccount: account, diagnostics: diagnostics).ConfigureAwait(false);
            if (selection != null && session.Items.Count == 0)
                session.Items.Add(new(selection.Package.Product.Id, selection.Source, GogArchiveAdoptionStatus.Rejected));
            var currentAccount = account == null ? null : ResolveImportVerificationAccount(account);
            if (currentAccount != null && outcome.CatalogStatus != GogArchiveCatalogStatus.AccountChanged &&
                outcome.ReadStatus is GogArchiveReadStatus.Available or GogArchiveReadStatus.Partial)
                Volatile.Write(ref _lastImportVerification, new(GogArchiveTarget.Capture(settings), snapshot, currentAccount,
                    DateTimeOffset.UtcNow, session.Items.Where(item => item.Status is not
                        (GogArchiveAdoptionStatus.Saved or GogArchiveAdoptionStatus.AlreadyRecorded)).ToArray()));
            return result = new(session.Items.ToArray(), outcome.Metrics, ReadStatus: outcome.ReadStatus,
                CatalogStatus: account != null && currentAccount == null ? GogArchiveCatalogStatus.AccountChanged : outcome.CatalogStatus);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return result = new(session?.Items.ToArray() ?? [], diagnostics?.VerificationMetrics, Cancelled: true);
        }
        finally { diagnostics?.Report(errorService, null, elapsed.Elapsed, ct.IsCancellationRequested, result, cancellation); }
    }
}
