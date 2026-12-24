using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveAdoptionSelection(string Source, GogArchivePackageResult Package);

internal readonly record struct GogArchiveVerificationSetKey(string Product, string Source, string? EntryPoint, string Files)
{
    internal static GogArchiveVerificationSetKey From(GogArchiveAdoptionItem item) =>
        new(item.ProductId, item.Source, item.LocalInstaller?.FileName,
            item.LocalInstaller == null ? string.Join('\0', item.LocalFiles.Order(StringComparer.Ordinal)) : string.Empty);
}

internal sealed class GogArchiveAdoptionSession(GogArchiveManifestStore store, DownloadSettings settings,
    GogArchiveManifestSnapshot snapshot, GogArchiveReceiptIndex index, GogArchiveAdoptionSelection? selection,
    IProgress<GogArchiveAdoptionItem>? progress, IReadOnlySet<string>? importProducts, bool includeHistorical,
    ILookup<string, GogArchiveInstallerReference?>? importInstallers, IReadOnlyList<GogArchivePackageReceipt>? unchanged)
{
    private readonly ILookup<string, GogArchivePackageReceipt> _receiptsBySource =
        index.Receipts.ToLookup(receipt => receipt.SourceDirectory, FileSystemPathIdentity.Comparer);
    private readonly Dictionary<GogArchiveVerificationSetKey, int> _importResultIndices = new();
    internal List<GogArchiveAdoptionItem> Items { get; } = [];
    private bool _targetChanged;
    private readonly HashSet<string> _excludedProducts = new(StringComparer.Ordinal);
    private readonly HashSet<GogArchiveInstallerReference> _excludedAfterScan = [];
    private Func<string, IEnumerable<string>, bool>? _isIgnoredImport;
    internal bool IsImport => importProducts != null;
    internal bool IsResuming => unchanged != null;
    internal bool VerifyHistorical => !IsImport || includeHistorical;
    internal IEnumerable<GogArchiveInstallerReference> BoundInstallers => snapshot.Assignments.SelectMany(assignment => assignment.BoundInstallers);
    internal IEnumerable<GogArchivePackageReceipt> UnchangedProductReceipts(string productId) =>
        (unchanged ?? []).Where(receipt => receipt.Assignment.ProductId == productId);
    internal IEnumerable<GogArchiveInstallerReference> PendingInstallers(string productId) =>
        unchanged == null ? [] : importInstallers![productId].OfType<GogArchiveInstallerReference>()
            .Where(reference => _isIgnoredImport?.Invoke(reference.Directory, [reference.FileName]) != true);

    internal IEnumerable<GogArchivePackageReceipt> UnchangedInFolder(string source) => (unchanged ?? [])
        .Where(receipt => receipt.SourceDirectory == source && _receiptsBySource[source].Any(current => current == receipt ||
            current.GenerationId == receipt.GenerationId && current.VerifiedUtc == receipt.VerifiedUtc && current.Files.SequenceEqual(receipt.Files)) &&
            store.IsRecordedAtCurrentLocation(settings, snapshot, receipt));

    internal bool IncludesFolder(string relativePath) =>
        !_targetChanged && (selection == null || selection.Source == relativePath) &&
        snapshot.Assignments.Any(assignment => IncludesProduct(assignment.ProductId) &&
            IncludesImportSelection(relativePath, assignment.ProductId) &&
            GogArchiveManifestStore.ContainsDirectory(assignment.RelativePath, relativePath));

    internal bool IncludesProduct(string productId) => !_excludedProducts.Contains(productId) &&
        (importProducts == null || importProducts.Contains(productId));

    internal bool IncludesCandidate(string relativePath, string productId) => IsImport
        ? !_targetChanged && IncludesProduct(productId) && IncludesImportSelection(relativePath, productId) &&
            snapshot.Assignments.Any(assignment => assignment.ProductId == productId &&
            (assignment.HasDirectoryScope && GogArchiveManifestStore.ContainsDirectory(assignment.RelativePath, relativePath) ||
             assignment.BoundInstallers.Any(reference => reference.Directory == relativePath))) : IncludesFolder(relativePath);

    internal bool IsExpectedArchive(StoreDirectoryDeletionHelper.DirectoryIdentity directory) =>
        directory.Entry == snapshot.DirectoryIdentity && FileSystemPathIdentity.Equals(directory.Path, snapshot.Root);

    internal GogArchiveManifestSnapshot Manifest => snapshot;
    internal IReadOnlyList<GogArchivePackageReceipt> Receipts => index.Receipts;

    internal bool RestrictIgnoredImports(Func<string, IEnumerable<string>, bool> isIgnored,
        Func<GogArchiveAssignment, bool> onlyIgnoredInScope)
    {
        _isIgnoredImport = isIgnored;
        if (selection != null && isIgnored(selection.Source, selection.Package.Parts.Select(part => part.Name)))
            return false;
        foreach (var assignment in snapshot.Assignments.Where(assignment => IncludesProduct(assignment.ProductId)))
        {
            var selected = importInstallers?[assignment.ProductId].ToArray();
            if (selected is { Length: > 0 } && !selected.Contains(null)
                ? selected.OfType<GogArchiveInstallerReference>().All(reference => IsIgnored(reference.Directory, [reference.FileName]))
                : onlyIgnoredInScope(assignment))
                _excludedProducts.Add(assignment.ProductId);
        }
        return snapshot.Assignments.Any(assignment => IncludesProduct(assignment.ProductId));
    }

    private bool IsIgnored(string source, IEnumerable<string> names) =>
        _isIgnoredImport?.Invoke(source, names) == true ||
        _excludedAfterScan.Count > 0 && names.Any(name => _excludedAfterScan.Contains(new(source, name)));

    internal IEnumerable<GogArchivePackageReceipt> RecordedForImport(string source) =>
        _receiptsBySource[source].Where(receipt => receipt.Evidence != GogArchiveReceiptEvidence.LocalDownload && IncludesProduct(receipt.Assignment.ProductId) &&
            IncludesImportSelection(source, receipt.Assignment.ProductId, receipt.Files.Select(file => file.RelativePath)) &&
            HasUsableMetadata(receipt) &&
            store.IsRecordedAtCurrentLocation(settings, snapshot, receipt));

    internal bool IncludesInstaller(string relativePath, string productId, IEnumerable<string> names) =>
        IncludesImportSelection(relativePath, productId, names) &&
        snapshot.Assignments.Any(assignment => assignment.ProductId == productId &&
            GogArchiveManifestStore.IncludesInstaller(snapshot.Assignments, assignment, relativePath, names));

    // A folder assignment covers its existing directory scope. A set assignment only covers the chosen entry point.
    private bool IncludesImportSelection(string relativePath, string productId, IEnumerable<string>? names = null) =>
        (names == null || !IsIgnored(relativePath, names)) &&
        (importInstallers == null || importInstallers[productId].Any(reference => reference == null ||
            reference.Directory == relativePath && (names == null || names.Contains(reference.FileName, StringComparer.Ordinal))));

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
        Func<bool> providerSessionCurrent, Func<string, bool> isLocalFile, IReadOnlyList<GogArchiveLocalInstallerSet> localSets,
        CancellationToken ct)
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
            // IncludesInstaller already excludes sets containing an entry point bound to another product.
            // An explicit binding identifies this set even when other packages make the directory ambiguous.
            var conflictingBase = assignment.BaseProductId is { } assignedBase &&
                package.Product.BaseProductId is { } providerBase && assignedBase != providerBase;
            var ambiguousMapping = conflictingBase || directory.Mapping == GogArchiveMappingStatus.Ambiguous &&
                !assignment.BoundInstallers.Any(reference => reference.Directory == directory.RelativePath &&
                    names.Contains(reference.FileName, StringComparer.Ordinal));
            var parts = package.Parts.Where(part => part.Status is not
                (GogArchivePartStatus.Verified or GogArchivePartStatus.Recorded or GogArchivePartStatus.Unchecked)).ToArray();
            if (ambiguousMapping || package.VariantAmbiguous ||
                package.Evidence == GogArchiveEvidence.Historical && selection == null && !includeHistorical ||
                package.RecordedReceipt?.Evidence == GogArchiveReceiptEvidence.Historical && selection == null)
            {
                var issue = ambiguousMapping ? GogArchiveAdoptionIssue.Ambiguous
                    : package.VariantAmbiguous ? GogArchiveAdoptionIssue.AmbiguousVariants : GogArchiveAdoptionIssue.None;
                AddResult(new(package.Product.Id, directory.RelativePath, GogArchiveAdoptionStatus.Rejected, Evidence: package.Evidence,
                    Issue: issue, PartIssues: parts));
                continue;
            }
            if (package.RecordedReceipt is { } recorded)
            {
                AddResult(store.ConfirmPreviouslyRecorded(settings, snapshot, recorded, ct));
                continue;
            }
            var result = store.PublishPackage(settings, snapshot, assignment, directory.RelativePath, sourceIdentity,
                package, providerSessionCurrent, ct);
            if (result.Status == GogArchiveAdoptionStatus.Ignored)
            {
                foreach (var name in names)
                    _excludedAfterScan.Add(new(directory.RelativePath, name));
                continue;
            }
            AddResult(result with { Evidence = package.Evidence, PartIssues = parts,
                Issue = package.Evidence == GogArchiveEvidence.Unverified && package.LegacyRevision == null
                    ? GogArchiveAdoptionIssue.ProviderMetadataUnavailable : GogArchiveAdoptionIssue.None });

            void AddResult(GogArchiveAdoptionItem item)
            {
                if (!IsImport)
                {
                    Add(item);
                    return;
                }
                var files = names.Where(isLocalFile).ToHashSet(StringComparer.Ordinal);
                var sets = localSets.Where(set => set.Files.Any(files.Contains)).Take(2).ToArray();
                var local = sets is [var set] ? set : null;
                var entryPoints = names.Where(name => GogArchiveInventory.LooksLikeInstaller(name) &&
                    !System.IO.Path.GetExtension(name).Equals(".bin", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                Add(item with
                {
                    ProductTitle = package.Product.HasKnownTitle ? package.Product.Title : assignment.ProductTitle,
                    LocalInstaller = local?.Reference ?? (entryPoints is [var entry] ? new(directory.RelativePath, entry) : null),
                    LocalFiles = local != null && item.Status == GogArchiveAdoptionStatus.Rejected ? local.Files : files.ToArray(),
                    Variants = package.Variant.Language.Length == 0 ? [] :
                        [new(package.Variant.Platform, package.Variant.Language, package.Variant.Version, package.Variant.GroupId)]
                });
            }
        }
    }

    internal void IncludeUnverifiedAssignments(Func<string, GogArchiveAdoptionIssue> explain,
        Func<string, GogArchiveProduct?> findProduct, Func<GogArchiveInstallerReference, IReadOnlyList<string>> findLocalFiles)
    {
        var resultsByProduct = Items.ToLookup(item => item.ProductId, StringComparer.Ordinal);
        foreach (var assignment in snapshot.Assignments.Where(assignment => IncludesProduct(assignment.ProductId)))
        {
            var results = resultsByProduct[assignment.ProductId];
            var product = findProduct(assignment.ProductId);
            var unmatched = new GogArchiveAdoptionItem(assignment.ProductId, assignment.RelativePath, GogArchiveAdoptionStatus.Rejected,
                Evidence: GogArchiveEvidence.Unverified, Issue: explain(assignment.ProductId))
            {
                ProductTitle = product is { HasKnownTitle: true } ? product.Title : assignment.ProductTitle
            };
            var references = assignment.BoundInstallers.Concat(PendingInstallers(assignment.ProductId)).Distinct();
            if (!references.Any() && !results.Any())
                Add(unmatched);
            foreach (var reference in references)
            {
                if (!IncludesImportSelection(reference.Directory, assignment.ProductId, [reference.FileName]) ||
                    results.Any(item => item.LocalInstaller == reference || item.Source == reference.Directory &&
                        item.LocalFiles.Contains(reference.FileName, StringComparer.Ordinal)))
                    continue;
                var files = findLocalFiles(reference);
                Add(files.Count == 0
                    ? unmatched with { Source = reference.Directory, LocalInstaller = reference, Issue = GogArchiveAdoptionIssue.None,
                        Evidence = GogArchiveEvidence.IncompleteOrDamaged, PartIssues = [new(reference.FileName, GogArchivePartStatus.Missing, null)] }
                    : unmatched with { Source = reference.Directory, LocalInstaller = reference, LocalFiles = files });
            }
        }
    }

    internal void IncludeNewerOffers(Func<GogArchiveAdoptionItem, IReadOnlyList<GogArchiveVerificationOffer>> find)
    {
        for (var index = 0; index < Items.Count; index++)
        {
            var offers = find(Items[index]);
            if (offers.Count != 0)
                Items[index] = Items[index] with { NewerOffers = offers };
        }
    }

    private void Add(GogArchiveAdoptionItem result)
    {
        _targetChanged |= result.Status == GogArchiveAdoptionStatus.StaleAssignment;
        if (IsImport && (result.LocalInstaller != null || result.LocalFiles.Count != 0))
        {
            var key = GogArchiveVerificationSetKey.From(result);
            if (_importResultIndices.TryGetValue(key, out var index))
            {
                var previous = Items[index];
                var preferred = Priority(result) > Priority(previous) ? result : previous;
                var sameFinding = previous.Status == result.Status && previous.Issue == result.Issue && previous.Evidence == result.Evidence;
                Items[index] = preferred with
                {
                    Variants = previous.Variants.Concat(result.Variants).Distinct().ToArray(),
                    PartIssues = sameFinding ? (previous.PartIssues ?? []).Concat(result.PartIssues ?? []).Distinct().ToArray() : preferred.PartIssues,
                    MetadataBytes = previous.MetadataBytes + result.MetadataBytes
                };
                return;
            }
            _importResultIndices.Add(key, Items.Count);
        }
        Items.Add(result);
        progress?.Report(result);

        static int Priority(GogArchiveAdoptionItem item) => item.Status switch
        {
            GogArchiveAdoptionStatus.Saved => 6,
            GogArchiveAdoptionStatus.AlreadyRecorded => 5,
            not GogArchiveAdoptionStatus.Rejected => 4,
            _ when item.Issue is GogArchiveAdoptionIssue.AmbiguousVariants or GogArchiveAdoptionIssue.Ambiguous => 3,
            _ when item.PartIssues is { Count: > 0 } => 2,
            _ => 1
        };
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
    private const int MaxImportVerificationIssues = 4096;
    private sealed record ImportVerificationIssue(GogArchiveAdoptionItem Item, GogArchiveAssignment Assignment, DateTimeOffset CheckedUtc);
    private sealed record ImportVerification(GogArchiveTarget Target, GogArchiveManifestSnapshot Scope, object Account,
        Dictionary<GogArchiveVerificationSetKey, ImportVerificationIssue> Issues)
    {
        internal bool Matches(GogArchiveTarget target, GogArchiveManifestSnapshot manifest, object account) =>
            Target == target && Scope.ArchiveId == manifest.ArchiveId && Scope.DirectoryIdentity == manifest.DirectoryIdentity &&
            ReferenceEquals(Account, account);
    }

    private readonly object _importVerificationLock = new();
    private ImportVerification? _lastImportVerification;

    internal object? ResolveImportVerificationAccount(object expected) => auth.ResolveCatalogAccountGeneration(expected);

    internal IEnumerable<GogArchiveAdoptionItem> ReadImportVerificationIssues(DownloadSettings selection, GogArchiveOverview overview)
    {
        lock (_importVerificationLock)
        {
            if (overview.Manifest.Status != GogArchiveManifestStatus.Ready || _lastImportVerification is not { } report ||
                !report.Matches(GogArchiveTarget.Capture(selection), overview.Manifest, auth.CatalogAccountGeneration))
                return [];
            var assignments = overview.Manifest.Assignments.ToDictionary(assignment => assignment.ProductId, StringComparer.Ordinal);
            var ignored = GogArchiveManifestStore.EffectiveIgnoredImportFiles(overview.Manifest.Document, overview.Receipts);
            var receipts = overview.Receipts.Where(receipt => !receipt.HasRemoval)
                .ToLookup(receipt => (receipt.Assignment.ProductId, receipt.SourceDirectory));
            foreach (var (key, finding) in report.Issues.ToArray())
                if (!StillAssigned(finding, assignments) || Names(finding.Item).Intersect(ignored[key.Source], StringComparer.Ordinal).Any() ||
                    receipts[(key.Product, key.Source)].Any(receipt => receipt.VerifiedUtc > finding.CheckedUtc &&
                        (key.EntryPoint is { } entry ? receipt.Files.Any(file => file.RelativePath == entry) :
                            receipt.Files.Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal).SetEquals(finding.Item.LocalFiles))))
                    report.Issues.Remove(key);
            return report.Issues.Values.Select(finding => finding.Item).ToArray();
        }
    }

    private void KeepImportVerificationIssues(DownloadSettings settings, GogArchiveManifestSnapshot snapshot,
        object account, IEnumerable<GogArchiveAdoptionItem> items)
    {
        var target = GogArchiveTarget.Capture(settings);
        var assignments = snapshot.Assignments.ToDictionary(assignment => assignment.ProductId, StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        lock (_importVerificationLock)
        {
            if (!ReferenceEquals(account, auth.CatalogAccountGeneration))
                return;
            if (_lastImportVerification is not { } report || !report.Matches(target, snapshot, account))
                _lastImportVerification = report = new(target, snapshot, account, []);
            foreach (var (key, finding) in report.Issues.ToArray())
                if (!StillAssigned(finding, assignments))
                    report.Issues.Remove(key);
            foreach (var item in items)
            {
                if (item.LocalInstaller == null && item.LocalFiles.Count == 0 ||
                    item.Status == GogArchiveAdoptionStatus.StaleAssignment ||
                    !assignments.TryGetValue(item.ProductId, out var assignment))
                    continue;
                var key = GogArchiveVerificationSetKey.From(item);
                if (item.Status is GogArchiveAdoptionStatus.Saved or GogArchiveAdoptionStatus.AlreadyRecorded)
                    report.Issues.Remove(key);
                else if (item.Issue != GogArchiveAdoptionIssue.ProviderMetadataUnavailable || !report.Issues.ContainsKey(key))
                    report.Issues[key] = new(item, assignment, now);
            }
            if (report.Issues.Count > MaxImportVerificationIssues)
                foreach (var key in report.Issues.OrderBy(pair => pair.Value.CheckedUtc)
                    .Take(report.Issues.Count - MaxImportVerificationIssues).Select(pair => pair.Key).ToArray())
                    report.Issues.Remove(key);
        }
    }

    private static bool StillAssigned(ImportVerificationIssue finding, IReadOnlyDictionary<string, GogArchiveAssignment> assignments)
    {
        var item = finding.Item;
        return assignments.TryGetValue(item.ProductId, out var existing) &&
            existing.RelativePath == finding.Assignment.RelativePath && existing.BaseProductId == finding.Assignment.BaseProductId &&
            (item.LocalInstaller is not { } reference || !finding.Assignment.BoundInstallers.Contains(reference) ||
                existing.BoundInstallers.Contains(reference)) &&
            GogArchiveManifestStore.IncludesInstaller(assignments.Values, existing, item.Source, Names(item));
    }

    private static IReadOnlyList<string> Names(GogArchiveAdoptionItem item) =>
        item.LocalInstaller is { } reference && !item.LocalFiles.Contains(reference.FileName, StringComparer.Ordinal)
            ? [reference.FileName, .. item.LocalFiles] : item.LocalFiles;

    private void DropDisappearedImportIssues(DownloadSettings settings, GogArchiveManifestSnapshot snapshot, string? productId,
        Func<GogArchiveAdoptionItem, bool> isGone)
    {
        lock (_importVerificationLock)
        {
            if (_lastImportVerification is not { } report ||
                !report.Matches(GogArchiveTarget.Capture(settings), snapshot, auth.CatalogAccountGeneration))
                return;
            foreach (var (key, finding) in report.Issues.ToArray())
                if ((productId == null || productId == key.Product) && isGone(finding.Item))
                    report.Issues.Remove(key);
        }
    }

    internal async Task<GogArchiveAdoptionResult> AdoptAsync(GogArchiveManifestStore store, DownloadSettings settings,
        GogArchiveManifestSnapshot snapshot, GogArchiveAdoptionSelection? selection,
        IProgress<GogArchiveInventoryProgress>? scanProgress = null, IProgress<GogArchiveAdoptionItem>? progress = null,
        CancellationToken ct = default, IReadOnlySet<string>? importProducts = null, bool includeHistorical = false,
        ILookup<string, GogArchiveInstallerReference?>? importInstallers = null, object? expectedAccount = null,
        GogArchiveVerificationCancellation? cancellation = null, IReadOnlyList<GogArchivePackageReceipt>? unchanged = null)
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
                importProducts != null && includeHistorical, importInstallers, unchanged);
            var outcome = await ScanAsync(settings, progress: scanProgress, ct: ct, adoption: session,
                expectedAccount: account, diagnostics: diagnostics).ConfigureAwait(false);
            if (selection != null && session.Items.Count == 0)
                session.Items.Add(new(selection.Package.Product.Id, selection.Source, GogArchiveAdoptionStatus.Rejected));
            var currentAccount = account == null ? null : ResolveImportVerificationAccount(account);
            if (currentAccount != null && outcome.CatalogStatus != GogArchiveCatalogStatus.AccountChanged &&
                outcome.ReadStatus is GogArchiveReadStatus.Available or GogArchiveReadStatus.Partial)
                KeepImportVerificationIssues(settings, snapshot, currentAccount, session.Items);
            return result = new(session.Items.ToArray(), outcome.Metrics, ReadStatus: outcome.ReadStatus,
                CatalogStatus: account != null && currentAccount == null ? GogArchiveCatalogStatus.AccountChanged : outcome.CatalogStatus);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (session != null && account != null && ResolveImportVerificationAccount(account) is { } currentAccount)
                KeepImportVerificationIssues(settings, snapshot, currentAccount, session.Items);
            return result = new(session?.Items.ToArray() ?? [], diagnostics?.VerificationMetrics, Cancelled: true);
        }
        finally { diagnostics?.Report(errorService, null, elapsed.Elapsed, ct.IsCancellationRequested, result, cancellation); }
    }
}
