using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using static Retromind.Services.Stores.Gog.GogArchiveInstallerParts;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveImportStatus { Confirmed, Suggested, Ambiguous, Unknown, Conflict, NotAssessed, Provisional }
internal enum GogArchiveImportReason
{
    None, WeakEvidence, CompetingProducts, FamilyUnclear, ConflictingEvidence, ExistingAssignment, MultipleFolders,
    MissingMetadata, Interrupted,
    AdditionalInstaller = 10, // Keep the retired checkpoint value 9 unused.
    AdditionalInstallerPart
}
internal enum GogArchiveImportAction { Preview, Review, Continue }

[Flags]
internal enum GogArchiveImportHint { None = 0, Directory = 1, InstallerName = 2, ProviderName = 4, Marker = 8, Receipt = 16 }

internal sealed record GogArchiveImportRow(string Path, GogArchiveImportStatus Status,
    IReadOnlyList<GogArchiveProduct> Products, GogArchiveImportHint Hints, GogArchiveImportReason Reason = default,
    GogArchiveLocalInstallerSet? Installer = null, string? ReviewProductId = null, bool IsRegisteredInstaller = false);

internal sealed record GogArchiveLocalInstallerSet(GogArchiveInstallerReference Reference, IReadOnlyList<string> Files,
    LinuxFileSystemHelper.EntryIdentity? PrimaryIdentity)
{
    internal bool HasNumberingGap => GogArchiveInstallerParts.HasNumberingGap(Reference.FileName, Files);
    internal IReadOnlyDictionary<string, LinuxFileSystemHelper.EntryIdentity>? PartIdentities { get; init; }
}

internal sealed record GogArchiveImportChoice(GogArchiveAssignment Assignment, LinuxFileSystemHelper.EntryIdentity? DirectoryIdentity,
    GogArchiveLocalInstallerSet? Installer = null, string? PreviousProductId = null, bool Remove = false);

internal sealed record GogArchiveImportCatalog(IReadOnlyList<GogArchiveProduct> Products,
    IReadOnlySet<string> UnclearParents, IReadOnlySet<string> LoadedDlcLists)
{
    internal static readonly GogArchiveImportCatalog Empty = new([], new HashSet<string>(), new HashSet<string>());

    internal bool NeedsDlcLookup(string id) => !LoadedDlcLists.Contains(id) ||
        Products.Any(item => item.BaseProductId == id && !item.HasKnownTitle);
}

internal sealed record GogArchiveImportPreview(GogArchiveManifestSnapshot Manifest, object AccountGeneration,
    GogArchiveReadStatus ReadStatus, GogArchiveCatalogStatus CatalogStatus, GogArchiveImportCatalog Catalog,
    IReadOnlyList<GogArchiveImportRow> Rows, IReadOnlyDictionary<string, LinuxFileSystemHelper.EntryIdentity> Directories,
    GogArchiveInventoryMetrics Metrics, GogArchiveHttpObservation? HttpRestriction,
    DateTimeOffset? RetryAt, bool ReviewPaused, string? BlockedProduct, bool Cancelled, int HttpResponses, bool PickerPaused,
    bool CanInitializeIgnoreManifest = false)
{
    internal IReadOnlyList<GogArchiveProduct> Products => Catalog.Products;
}

public sealed partial class GogArchiveInventory
{
    internal Task<GogArchiveImportPreview> PreviewImportAsync(GogArchiveManifestStore store, DownloadSettings settings,
        IProgress<GogArchiveInventoryProgress>? progress = null, CancellationToken ct = default,
        GogArchiveImportAction work = GogArchiveImportAction.Preview, string? checkpointFile = null, GogArchiveInstallerReference? localIgnore = null)
    {
        var account = auth.CatalogAccountGeneration;
        return Task.Run(async () =>
        {
            await _importGate.WaitAsync(ct).ConfigureAwait(false);
            var elapsed = Stopwatch.StartNew();
            var diagnostics = new GogArchiveImportHttpDiagnostics(work.ToString());
            GogArchiveImportPreview? preview = null;
            try
            {
                var manifest = await store.LoadAsync(settings, ct).ConfigureAwait(false);
                preview = await new Scan(auth, library, installer, new(FileSystemPathIdentity.Comparer), progress,
                    completedDirectories: null, adoption: null, ct, diagnostics)
                    .PreviewImportAsync(this, store, settings, manifest, account, work, checkpointFile, localIgnore)
                    .ConfigureAwait(false);
                return preview;
            }
            finally
            {
                _importGate.Release();
                diagnostics.Report(errorService, preview, elapsed.Elapsed, ct.IsCancellationRequested);
            }
        }, ct);
    }

    private sealed partial class Scan
    {
        private readonly HashSet<string> _unclearParents = new(StringComparer.Ordinal);
        private bool _importOwnershipLoaded;

        internal async Task<GogArchiveImportPreview> PreviewImportAsync(GogArchiveInventory owner, GogArchiveManifestStore store,
            DownloadSettings settings, GogArchiveManifestSnapshot manifest, object account, GogArchiveImportAction work,
            string? checkpointFile, GogArchiveInstallerReference? localIgnore)
        {
            _previewImport = true;
            _owner = owner;
            var resolvedAccount = account;
            var hasReceiptEntries = false;
            try
            {
                EnumerateArchive(settings, localIgnore is { } reference
                    ? path => GogArchiveManifestStore.ContainsDirectory(path, reference.Directory) : null);
                foreach (var folder in _folders.Values)
                {
                    ct.ThrowIfCancellationRequested();
                    if (TryReadFolderKey(folder.RelativePath) is { } known)
                        folder.ImportMarkers.Add(known.Product);
                    foreach (var file in folder.Files.Values)
                        if (file.Size == 0 && TryReadPackageKey(file.Name, MarkerPrefix) is { } marker)
                            folder.ImportMarkers.Add(marker.Product);
                }
                if (manifest.Status is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing)
                {
                    if (manifest.DirectoryIdentity != _root.Entry)
                        return Result(GogArchiveReadStatus.DifferentVolume, []);
                    var receiptDirectories = ReceiptDirectories();
                    hasReceiptEntries = receiptDirectories.Length > 0;
                    var index = store.ReadImportReceipts(settings, manifest, receiptDirectories, ct);
                    foreach (var receipt in index.Receipts)
                    {
                        if (receipt.IsFullyRemoved)
                            continue;
                        if (_folders.TryGetValue(receipt.SourceDirectory, out var source))
                        {
                            source.ImportReceipts.Add(receipt.Assignment.ProductId);
                            foreach (var file in receipt.ActiveParts())
                                source.AddReceiptPart(file.RelativePath, receipt.Assignment.ProductId);
                        }
                        if (_folders.TryGetValue(receipt.Assignment.RelativePath, out var assigned))
                            assigned.ImportReceipts.Add(receipt.Assignment.ProductId);
                    }
                    ExcludeUnpublishedFiles(index.Issues);
                    ApplyIgnoredImports(manifest, index.Receipts);
                    MarkCoveredImportReceipts(manifest, index);
                }

                if (localIgnore is { } requested)
                {
                    _root.Verify();
                    VerifyFolder(_root.Path);
                    var scopedRows = BuildImportRows(manifest, requested).Select(row => row.Installer is { } set &&
                        _folders.TryGetValue(requested.Directory, out var source) && set.Files.All(source.Files.ContainsKey)
                        ? row with { Installer = set with { PartIdentities = set.Files.ToDictionary(name => name,
                            name => source.Files[name].Identity, StringComparer.Ordinal) } } : row).ToArray();
                    return Result(_readStatus, scopedRows);
                }

                var session = await LoadImportAsync(settings, manifest, account, work, checkpointFile).ConfigureAwait(false);
                resolvedAccount = session?.Generation ?? account;
                _root.Verify();
                VerifyFolder(_root.Path);
                InvalidateCatalogIfNeeded(session);
                Report(GogArchiveScanPhase.Suggesting, true);
                var rows = BuildImportRows(manifest);
                InvalidateCatalogIfNeeded(session);
                if (_catalogStatus == GogArchiveCatalogStatus.AccountChanged)
                    rows = BuildImportRows(manifest);
                SaveImportResults(rows, work, session);
                return Result(_readStatus, rows);
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                return Result(ReadStatus(ex), []);
            }

            GogArchiveImportPreview Result(GogArchiveReadStatus state, IReadOnlyList<GogArchiveImportRow> rows) =>
                new(manifest, resolvedAccount, state, _catalogStatus,
                    _catalogStatus == GogArchiveCatalogStatus.AccountChanged ? GogArchiveImportCatalog.Empty : _importCatalog, rows,
                    _folders.ToDictionary(item => item.Key, item => item.Value.Directory.Entry, FileSystemPathIdentity.Comparer),
                    Finish(state, [], []).Metrics, importHttp?.FirstRestriction, _review?.RetryAt,
                    _review?.Paused == true || _review?.PendingPaths.Length > 0, _review?.BlockedProduct,
                    ct.IsCancellationRequested, importHttp?.Responses ?? 0, _review?.PickerPaused == true,
                    manifest.Status == GogArchiveManifestStatus.Missing && state == GogArchiveReadStatus.Available &&
                    !hasReceiptEntries && !ct.IsCancellationRequested);
        }

        private string[] ReceiptDirectories() => _folders.Values.Where(folder =>
            folder.Files.Keys.Concat(folder.Skipped).Any(name =>
                name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            .Select(folder => folder.RelativePath).ToArray();

        private void ExcludeUnpublishedFiles(IReadOnlyList<GogArchiveReceiptIssue> issues)
        {
            if (issues.Count == 0)
                return;
            _readStatus = GogArchiveReadStatus.Partial;
            foreach (var folder in _folders.Values)
            {
                ct.ThrowIfCancellationRequested();
                bool Unpublished(string name) => LooksLikeInstaller(name) && !folder.ImportReceiptFiles.ContainsKey(name) &&
                    GogArchiveManifestStore.IsUnpublishedArchivePath(issues, folder.RelativePath, [name]);
                foreach (var name in folder.Files.Keys.Where(Unpublished).ToArray())
                    folder.Files.Remove(name);
                folder.Skipped.RemoveAll(Unpublished);
            }
        }

        private ILookup<string, string>? _ignoredImportFiles;
        private readonly HashSet<(string Path, string ProductId, GogArchiveInstallerReference Installer)> _managedFolderInstallers = [];

        private void MarkCoveredImportReceipts(GogArchiveManifestSnapshot manifest, GogArchiveReceiptIndex index)
        {
            if (manifest.Status != GogArchiveManifestStatus.Ready || index.Receipts.Count == 0)
                return;
            var assignments = manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
            var bindings = new GogArchiveInstallerBindingIndex(manifest);
            var folderAssignments = assignments.Values.Where(entry => entry.HasDirectoryScope)
                .ToLookup(entry => entry.RelativePath, FileSystemPathIdentity.Comparer);
            var problems = index.Issues.Select(issue =>
                Path.GetDirectoryName(issue.RelativePath) is { Length: > 0 } directory ? directory : ".")
                .ToHashSet(FileSystemPathIdentity.Comparer);
            foreach (var group in index.Receipts.Where(receipt => !receipt.IsFullyRemoved)
                .GroupBy(receipt => receipt.Assignment.RelativePath, FileSystemPathIdentity.Comparer))
            {
                ct.ThrowIfCancellationRequested();
                var scopes = folderAssignments[group.Key];
                var hasFolderScope = scopes.Any();
                if (!_folders.TryGetValue(group.Key, out var parent) || problems.Contains(group.Key) ||
                    hasFolderScope && scopes.All(scope => !scope.BoundInstallers.IsEmpty) ||
                    parent.ImportReceiptFiles.Count != 0 || parent.Files.Keys.Any(LooksLikeInstaller) ||
                    parent.Skipped.Any(LooksLikeInstaller))
                    continue;

                if (!group.All(receipt =>
                    assignments.TryGetValue(receipt.Assignment.ProductId, out var current) &&
                    current.RelativePath == receipt.Assignment.RelativePath &&
                    current.BaseProductId == receipt.Assignment.BaseProductId &&
                    IsCoveredManagedReceipt(receipt, current, bindings)))
                    continue;

                if (!hasFolderScope)
                {
                    parent.ImportReceiptsCoveredByManagedInstallers = true;
                    continue;
                }

                // Folder-scope evidence still enters the preview. Only a confirmed row with a concrete
                // representation can replace its receipt-only parent row after resolving conflicts.
                foreach (var receipt in group.Where(receipt => assignments[receipt.Assignment.ProductId].BoundInstallers.IsEmpty))
                    foreach (var part in receipt.Files.Where(part => LooksLikeInstaller(part.RelativePath) && !IsPart(part.RelativePath)))
                        _managedFolderInstallers.Add((group.Key, receipt.Assignment.ProductId,
                            new(receipt.SourceDirectory, part.RelativePath)));
            }
        }

        private bool IsCoveredManagedReceipt(GogArchivePackageReceipt receipt, GogArchiveAssignment assignment,
            GogArchiveInstallerBindingIndex bindings)
        {
            if (receipt.HasRemoval || !GogArchiveManifestStore.IsManagedPublishedGeneration(receipt) ||
                !_folders.TryGetValue(receipt.SourceDirectory, out var source) ||
                receipt.SourceIdentity is not { } expectedSource ||
                !GogArchiveRecordedFileStamp.SameLocalIdentity(expectedSource, source.Directory.Entry) ||
                !receipt.Files.Any(part => LooksLikeInstaller(part.RelativePath) && !IsPart(part.RelativePath) &&
                    (assignment.BoundInstallers.IsEmpty ||
                     assignment.BoundInstallers.Contains(new(receipt.SourceDirectory, part.RelativePath)))) ||
                !bindings.Includes(assignment, receipt.SourceDirectory, receipt.Files.Select(part => part.RelativePath)))
                return false;

            try
            {
                using var directory = new LinuxFileSystemHelper.DirectoryHandle(source.Directory.Path, source.Directory.Entry);
                foreach (var part in receipt.Files)
                {
                    if (!source.Files.TryGetValue(part.RelativePath, out var scanned) ||
                        directory.ObserveFile(part.RelativePath) is not { } actual || actual.Identity != scanned.Identity)
                        return false;
                    const UnixFileMode readBits = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
                    if ((actual.Mode & readBits) == 0 || !part.RecordedFileIdentity.MatchesLocalObservation(actual))
                        return false;
                }
                return true;
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                return false;
            }
        }

        private void ApplyIgnoredImports(GogArchiveManifestSnapshot manifest, IReadOnlyList<GogArchivePackageReceipt> receipts)
        {
            if (manifest.IgnoredImports.IsEmpty)
                return;
            _ignoredImportFiles = GogArchiveManifestStore.EffectiveIgnoredImportFiles(manifest.Document, receipts);
            foreach (var ignored in _ignoredImportFiles)
            {
                if (!_folders.TryGetValue(ignored.Key, out var folder))
                    continue;
                var names = ignored.ToHashSet(FileSystemPathIdentity.Comparer);
                foreach (var name in names)
                    if (folder.Files.Remove(name, out var file))
                        folder.IgnoredFiles.Add(file);
                folder.Skipped.RemoveAll(names.Contains);
            }
        }

        private bool IsIgnoredImport(string directory, IEnumerable<string> names) =>
            _ignoredImportFiles?.Contains(directory) == true &&
            names.Intersect(_ignoredImportFiles[directory], FileSystemPathIdentity.Comparer).Any();

        private void IndexImportHints()
        {
            var titles = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var installerTitles = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var editions = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var prefixes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var product in _products.Values)
            {
                if (!product.HasKnownTitle)
                    continue;
                var title = GogArchiveImportNames.Title(product.Title);
                Index(titles, title, product.Id);
                var legacyTitle = GogArchiveImportNames.WithApostropheSeparators(product.Title);
                Index(titles, legacyTitle, product.Id);
                Index(installerTitles, title, product.Id);
                Index(installerTitles, legacyTitle, product.Id);
                if (GogArchiveImportNames.WithoutGOTY(title) is { } edition)
                    Index(editions, edition, product.Id);
                for (var split = title.IndexOf(' '); split >= 0; split = title.IndexOf(' ', split + 1))
                    if (split >= 4 && !char.IsDigit(title[split + 1]))
                        Index(prefixes, title[..split], product.Id);

                if (product.BaseProductId is { } baseId && _products.TryGetValue(baseId, out var parent))
                {
                    var parentTitle = GogArchiveImportNames.Title(parent.Title);
                    var dlcTitle = title.EndsWith(" dlc", StringComparison.Ordinal) ? title[..^4] : title;
                    Index(installerTitles, dlcTitle, product.Id);
                    if (parent.HasKnownTitle)
                        Index(installerTitles, parentTitle + " " + dlcTitle, product.Id);
                    if (GogArchiveImportNames.WithoutSubtitle(parent.Title) is { } shortTitle)
                        Index(installerTitles, shortTitle + " " + dlcTitle, product.Id);
                }
            }

            foreach (var folder in _folders.Values)
            {
                var name = Path.GetFileName(folder.RelativePath);
                var title = GogArchiveImportNames.Title(name);
                if (titles.TryGetValue(title, out var exact) ||
                    GogArchiveImportNames.WithoutFirstRomanNumber(name) is { } first && titles.TryGetValue(first, out exact))
                {
                    folder.ImportDirectoryHints.UnionWith(exact);
                    folder.ImportDirectoryHintExact = exact.Count == 1;
                }
                else
                {
                    if (editions.TryGetValue(GogArchiveImportNames.WithoutGOTY(title) ?? title, out var edition))
                        folder.ImportDirectoryHints.UnionWith(edition);
                    if (prefixes.TryGetValue(title, out var prefix))
                        folder.ImportDirectoryHints.UnionWith(prefix);
                }

                if (TryReadFolderId(name) is { } pathId && _products.ContainsKey(pathId))
                    folder.ImportMarkers.Add(pathId);
                foreach (var file in folder.Files.Values)
                {
                    if (!LooksLikeInstaller(file.Name))
                        continue;
                    var parsed = GogArchiveImportNames.ReadImportName(file.Name);
                    var exactProducts = parsed.Stems.SelectMany(stem => installerTitles.GetValueOrDefault(stem) ?? []).ToHashSet(StringComparer.Ordinal);
                    // Legacy GOG shell installers can omit Classic from the title of a separately owned release.
                    if (file.Name.StartsWith("gog_", StringComparison.OrdinalIgnoreCase) &&
                        file.Name.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
                        foreach (var stem in parsed.Stems.Where(titles.ContainsKey))
                            exactProducts.UnionWith(titles.GetValueOrDefault(stem + " classic") ?? []);
                    var exactNames = exactProducts;
                    if (parsed.PossibleNumberedTitle is { } numbered && prefixes.TryGetValue(numbered, out var numberedProducts))
                        exactNames = exactProducts.Concat(numberedProducts).ToHashSet(StringComparer.Ordinal);
                    var ids = exactNames.Count > 0 ? exactNames : parsed.Stems
                        .SelectMany(stem => prefixes.GetValueOrDefault(stem) ?? []).ToHashSet(StringComparer.Ordinal);
                    if (ids.Count == 0)
                    {
                        if (parsed is { CanSupportAssignment: true, HasVersion: true })
                        {
                            folder.ImportUnmatchedInstallerTitles.UnionWith(parsed.Stems);
                            folder.ImportFileHints[file.Name] = new(ids, null, parsed.Stems);
                        }
                        continue;
                    }
                    folder.ImportNameHints.Add(ids);
                    if (exactNames.Count == 1 && parsed.CanSupportAssignment)
                    {
                        folder.ImportStrongNames.Add(exactNames.Single());
                        folder.ImportFileHints[file.Name] = new(ids, exactNames.Single(), [], exactProducts);
                    }
                    else
                        folder.ImportFileHints[file.Name] = new(ids, null, [], exactProducts);
                }
            }

            static void Index(Dictionary<string, HashSet<string>> index, string key, string id)
            {
                if (key.Length == 0)
                    return;
                if (!index.TryGetValue(key, out var ids))
                    index.Add(key, ids = new(StringComparer.Ordinal));
                ids.Add(id);
            }
        }

        private bool HasUnidentifiedCompanion(Folder folder, string id)
        {
            if (folder.ImportUnmatchedInstallerTitles.Count == 0 || !folder.ImportStrongNames.Contains(id) ||
                !_products.TryGetValue(id, out var product) || product.BaseProductId != null)
                return false;
            if (_review?.Products.GetValueOrDefault(id) is { DlcIds.Length: 0 } metadata &&
                GogArchiveImportCheckpoint.IsFresh(metadata.FetchedAt))
                return false;
            return HasUnmatchedDlcName(folder, product);
        }

        private static bool HasUnmatchedDlcName(Folder folder, GogArchiveProduct product)
        {
            var title = GogArchiveImportNames.Title(product.Title);
            var shortTitle = GogArchiveImportNames.WithoutSubtitle(product.Title);
            return folder.ImportUnmatchedInstallerTitles.Any(stem => Matches(stem, title) ||
                shortTitle != null && Matches(stem, shortTitle));

            static bool Matches(string stem, string title) => stem.Length > title.Length + 1 &&
                stem.StartsWith(title, StringComparison.Ordinal) && stem[title.Length] == ' ' &&
                char.IsLetter(stem[title.Length + 1]);
        }

        private IEnumerable<Folder> Ancestors(Folder folder)
        {
            var path = folder.RelativePath;
            while (_folders.TryGetValue(path, out var parent))
            {
                yield return parent;
                if (path == ".")
                    break;
                path = Path.GetDirectoryName(path) is { Length: > 0 } containing ? containing : ".";
            }
        }

        private IReadOnlyList<GogArchiveImportRow> BuildImportRows(GogArchiveManifestSnapshot manifest, GogArchiveInstallerReference? localIgnore = null)
        {
            var byId = manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
            var byPath = manifest.Assignments.Where(entry => entry.HasDirectoryScope)
                .ToLookup(entry => entry.RelativePath, FileSystemPathIdentity.Comparer);
            var registeredScopes = RegisteredImportScopes(manifest);
            var dlcNames = RegisteredDlcInstallerNames(registeredScopes);
            var foldedProductNames = _products.Values.Where(product => product.HasKnownTitle)
                .ToLookup(product => DlcName(product.Title), product => product.Id, StringComparer.Ordinal);
            var bindings = manifest.Assignments.SelectMany(entry => entry.BoundInstallers.Select(reference => (reference, entry)))
                .ToDictionary(item => item.reference, item => item.entry);
            var boundByDirectory = bindings.Keys.ToLookup(reference => reference.Directory, FileSystemPathIdentity.Comparer);
            var seen = new HashSet<GogArchiveInstallerReference>();
            var rows = new List<GogArchiveImportRow>();
            var hasCatalog = _catalogStatus != GogArchiveCatalogStatus.AccountChanged && _products.Count > 0;
            foreach (var directory in _folders.Values.Where(folder => localIgnore == null || folder.RelativePath == localIgnore.Directory))
            foreach (var (folder, installer, shared, canUseFolderHint, additionalReason) in
                ImportSets(directory, boundByDirectory, includeAdditionalFiles: true))
            {
                if (localIgnore != null && installer?.Reference != localIgnore) continue;
                if (additionalReason is { } extraReason)
                {
                    rows.Add(new(directory.RelativePath, GogArchiveImportStatus.NotAssessed, [],
                        GogArchiveImportHint.None, extraReason, installer));
                    continue;
                }
                if (installer != null && bindings.TryGetValue(installer.Reference, out var owner))
                {
                    seen.Add(installer.Reference);
                    rows.Add(new(owner.RelativePath, GogArchiveImportStatus.Confirmed, [Product(owner.ProductId)],
                        GogArchiveImportHint.None, Installer: installer));
                    continue;
                }

                var ancestors = Ancestors(directory).ToArray();
                var registeredBase = hasCatalog && installer?.PrimaryIdentity != null ? RegisteredImportBase(ancestors, registeredScopes) : null;
                var installerTitle = registeredBase == null ? null : GogArchiveImportNames.ReadImportName(installer!.Reference.FileName);
                var containing = ancestors.Select(parent => byPath[parent.RelativePath]).FirstOrDefault(entries => entries.Any())
                    ?.ToArray() ?? [];
                // A directory-only assignment without a bound set or a locally visible
                // receipt is still a registration. An offline, scoped preview cannot
                // establish that a recognizable candidate is unrelated to that product.
                if (localIgnore != null && installer != null && containing.Any(entry => entry.BoundInstallers.IsEmpty &&
                    !ancestors.Any(parent => parent.ImportReceipts.Contains(entry.ProductId))))
                {
                    rows.Add(new(directory.RelativePath, GogArchiveImportStatus.Confirmed, containing.Select(entry =>
                        Product(entry.ProductId)).ToArray(), GogArchiveImportHint.Directory, Installer: installer, IsRegisteredInstaller: true));
                    continue;
                }
                var nameMatch = hasCatalog ? ancestors.FirstOrDefault(parent => parent.ImportDirectoryHintExact) ??
                    ancestors.FirstOrDefault(parent => parent.ImportDirectoryHints.Count > 0) : null;
                var evidence = new List<(IEnumerable<string> Ids, GogArchiveImportHint Hint)>();
                if (hasCatalog)
                {
                    evidence.AddRange(folder.ImportNameHints.Select(ids => ((IEnumerable<string>)ids, GogArchiveImportHint.InstallerName)));
                    evidence.AddRange(folder.Candidates
                        .SelectMany(candidate => candidate.Variant.Files.Where(file => file.Name != null &&
                            folder.Files.TryGetValue(file.Name, out var local) &&
                            MatchesImportSize(file.Size, local.Size, HasProviderNameContext(folder, candidate.Product)))
                            .Select(file => (Name: file.Name!, Id: candidate.Product.Id)))
                        .GroupBy(file => file.Name, FileSystemPathIdentity.Comparer)
                        .Select(parts => (parts.Select(part => part.Id), GogArchiveImportHint.ProviderName)));
                }
                if (folder.ImportMarkers.Count > 0)
                    evidence.Add((folder.ImportMarkers, GogArchiveImportHint.Marker));
                if (folder.ImportReceipts.Count > 0)
                    evidence.Add((folder.ImportReceipts, GogArchiveImportHint.Receipt));
                var namedDlcs = MatchRegisteredDlc(registeredBase, installerTitle, dlcNames);
                if (namedDlcs.Length > 0)
                {
                    var exactCatalogueNames = installerTitle!.Stems.SelectMany(stem => foldedProductNames[DlcName(stem)]);
                    var competingNames = namedDlcs.Concat(folder.ImportExactNames).Concat(exactCatalogueNames).Concat(evidence
                        .Where(entry => entry.Hint != GogArchiveImportHint.InstallerName).SelectMany(entry => entry.Ids))
                        .Distinct(StringComparer.Ordinal).ToArray();
                    if (competingNames.Length > 1)
                    {
                        rows.Add(new(folder.RelativePath, GogArchiveImportStatus.Ambiguous, competingNames.Select(Product).ToArray(),
                            GogArchiveImportHint.InstallerName, GogArchiveImportReason.CompetingProducts, installer));
                        continue;
                    }
                    // Weak name prefixes and the registered parent describe the family, not a second installer candidate.
                    evidence.RemoveAll(entry => entry.Hint == GogArchiveImportHint.InstallerName);
                    folder.ImportStrongNames.Add(namedDlcs[0]);
                    evidence.Add((namedDlcs, GogArchiveImportHint.InstallerName));
                    evidence.Add((namedDlcs, GogArchiveImportHint.Directory));
                }
                var localFamilies = evidence.SelectMany(entry => entry.Ids).Select(Family).ToHashSet(StringComparer.Ordinal);
                var baseHint = nameMatch is { ImportDirectoryHintExact: true, ImportDirectoryHints.Count: 1 }
                    ? _products.GetValueOrDefault(nameMatch.ImportDirectoryHints.Single()) : null;
                if (registeredBase != null && installerTitle is { HasVersion: true, CanSupportAssignment: true } &&
                    localFamilies.Count == 0)
                {
                    rows.Add(new(folder.RelativePath, GogArchiveImportStatus.NotAssessed, [], GogArchiveImportHint.Directory,
                        GogArchiveImportReason.AdditionalInstaller, installer, registeredBase.ProductId));
                    continue;
                }
                if (localFamilies.Count == 0 && baseHint is { BaseProductId: null } && HasUnmatchedDlcName(folder, baseHint))
                {
                    rows.Add(new(folder.RelativePath, GogArchiveImportStatus.NotAssessed, [], GogArchiveImportHint.None,
                        GogArchiveImportReason.AdditionalInstaller, installer, baseHint.Id));
                    continue;
                }
                if (nameMatch != null && (namedDlcs.Length == 0 || nameMatch.ImportDirectoryHintExact &&
                        nameMatch.ImportDirectoryHints.All(id => Family(id) != registeredBase!.ProductId)) &&
                    (canUseFolderHint || nameMatch.ImportDirectoryHints.Select(Family).Any(localFamilies.Contains)))
                    evidence.Add((nameMatch.ImportDirectoryHints, GogArchiveImportHint.Directory));
                if (shared)
                    containing = containing.Where(entry => localFamilies.Contains(Family(entry.ProductId))).ToArray();

                var ids = evidence.SelectMany(entry => entry.Ids).Distinct(StringComparer.Ordinal).ToArray();
                var hints = evidence.Aggregate(GogArchiveImportHint.None, (all, entry) => all | entry.Hint);
                if (ids.Length == 0)
                {
                    if (installer != null || containing.Length == 0)
                    {
                        var baseId = nameMatch?.ImportDirectoryHints.Count == 1 ? nameMatch.ImportDirectoryHints.Single() : null;
                        var companion = baseId != null && HasUnidentifiedCompanion(directory, baseId);
                        AddIssue(GogArchiveImportStatus.NotAssessed, companion
                            ? GogArchiveImportReason.AdditionalInstaller : MissingReason(), [], shared ? baseId : null);
                    }
                    continue;
                }

                var families = ids.Select(Family).ToHashSet(StringComparer.Ordinal);
                var common = new HashSet<string>(families, StringComparer.Ordinal);
                foreach (var entry in evidence)
                    common.IntersectWith(entry.Ids.Select(Family));

                if (common.Count == 0 || ids.Any(id => _unclearParents.Contains(id)) ||
                    containing.Length > 0 && !containing.Any(saved => common.Contains(Family(saved.ProductId))))
                {
                    var involved = ids.Concat(containing.Select(entry => entry.ProductId)).Distinct(StringComparer.Ordinal).ToArray();
                    var actualConflict = common.Count == 0 && involved.All(FamilyKnown) ||
                        folder.ImportReceipts.Count > 0 && folder.ImportMarkers.Count > 0 &&
                        !folder.ImportReceipts.Overlaps(folder.ImportMarkers) && involved.All(FamilyKnown);
                    AddIssue(actualConflict ? GogArchiveImportStatus.Conflict : GogArchiveImportStatus.NotAssessed,
                        actualConflict ? GogArchiveImportReason.ConflictingEvidence : GogArchiveImportReason.FamilyUnclear, involved);
                    continue;
                }

                var family = common.Count == 1 ? common.Single() : null;
                var competing = family == null || families.Count > 1 && !ids.Where(id => Family(id) != family).All(FamilyKnown);
                if (competing)
                {
                    AddIssue(GogArchiveImportStatus.Ambiguous, GogArchiveImportReason.CompetingProducts, ids);
                    continue;
                }

                var registeredAnchor = registeredBase?.ProductId == family ? registeredBase?.RelativePath : null;
                var anchor = registeredAnchor ?? containing.FirstOrDefault()?.RelativePath ?? nameMatch?.RelativePath ?? folder.RelativePath;
                var firstRow = rows.Count;
                foreach (var id in ids.Where(id => Family(id) == family))
                {
                    if (byId.TryGetValue(id, out var saved))
                    {
                        if (!Contains(saved.RelativePath, folder.RelativePath))
                            rows.Add(new(folder.RelativePath, GogArchiveImportStatus.Conflict, [Product(id)], hints,
                                GogArchiveImportReason.ExistingAssignment, installer));
                        else if (saved.HasDirectoryScope && (folder.ImportStrongNames.Contains(id) ||
                                 folder.ImportReceipts.Contains(id) || !shared && ids.Length == 1))
                            rows.Add(new(saved.RelativePath, GogArchiveImportStatus.Confirmed, [Product(id)], hints, Installer: installer));
                        else if (installer != null)
                            rows.Add(new(saved.RelativePath, GogArchiveImportStatus.Provisional, [Product(id)], hints,
                                GogArchiveImportReason.WeakEvidence, installer));
                        continue;
                    }

                    var providerNames = folder.Candidates.Any(candidate => candidate.Product.Id == id &&
                        candidate.Variant.Files.Any(part => part.Name != null && folder.Files.TryGetValue(part.Name, out var file) &&
                            MatchesImportSize(part.Size, file.Size, HasProviderNameContext(folder, candidate.Product))));
                    var sameDirectoryProduct = registeredAnchor != null && id != family || nameMatch is { ImportDirectoryHintExact: true } &&
                        nameMatch.ImportDirectoryHints.Count == 1 && nameMatch.ImportDirectoryHints.Select(Family).Contains(family);
                    var strong = folder.ImportReceipts.Contains(id) ||
                        folder.ImportStrongNames.Contains(id) && (sameDirectoryProduct || folder.ImportMarkers.Contains(id) || providerNames) ||
                        providerNames && (sameDirectoryProduct || folder.ImportMarkers.Contains(id));
                    var (status, reason) = EvaluateCandidate(id, strong);
                    if (id != family && !folder.ImportStrongNames.Contains(id) && !providerNames &&
                        !folder.ImportReceipts.Contains(id) && !folder.ImportMarkers.Contains(id))
                        continue;
                    if (id == family && ids.Any(other => other != id && Family(other) == id) &&
                        !folder.ImportStrongNames.Contains(id) && !providerNames && !folder.ImportReceipts.Contains(id) &&
                        !folder.ImportMarkers.Contains(id))
                        continue;
                    var destination = status == GogArchiveImportStatus.Suggested ? anchor : folder.RelativePath;
                    rows.Add(new(destination, status, [Product(id)], hints, reason, installer));
                }
                if (installer != null && firstRow == rows.Count)
                    AddIssue(GogArchiveImportStatus.NotAssessed, MissingReason(), ids);

                void AddIssue(GogArchiveImportStatus status, GogArchiveImportReason reason, IEnumerable<string> options, string? reviewId = null) =>
                    rows.Add(new(folder.RelativePath, status, options.Distinct(StringComparer.Ordinal).Select(Product)
                        .OrderBy(item => item.Title, StringComparer.CurrentCulture).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray(),
                        hints, reason, installer, reviewId));
            }

            foreach (var (reference, owner) in bindings)
                if (localIgnore == null && !seen.Contains(reference))
                    rows.Add(new(owner.RelativePath, GogArchiveImportStatus.Confirmed, [Product(owner.ProductId)],
                        GogArchiveImportHint.None, Installer: new(reference, [reference.FileName], null)));
            foreach (var entry in manifest.Assignments.Where(entry => localIgnore == null && entry.HasDirectoryScope))
                if (!rows.Any(row => row.Status == GogArchiveImportStatus.Confirmed && row.Products[0].Id == entry.ProductId))
                    rows.Add(new(entry.RelativePath, GogArchiveImportStatus.Confirmed, [Product(entry.ProductId)], GogArchiveImportHint.None));

            var combined = rows.GroupBy(row => row.Installer == null
                    ? (Reference: (GogArchiveInstallerReference?)null, row.Path, Ids: string.Join(',', row.Products.Select(product => product.Id)))
                    : (Reference: row.Installer.Reference, Path: string.Empty, Ids: string.Empty))
                .Select(group =>
                {
                    var first = group.First();
                    var hints = group.Aggregate(GogArchiveImportHint.None, (all, row) => all | row.Hints);
                    var products = group.SelectMany(row => row.Products).DistinctBy(product => product.Id).ToArray();
                    return products.Length > 1 && group.Skip(1).Any()
                        ? first with { Path = first.Installer!.Reference.Directory, Status = GogArchiveImportStatus.Ambiguous,
                            Reason = GogArchiveImportReason.CompetingProducts, Hints = hints, Products = products }
                        : first with { Hints = hints };
                }).ToArray();
            var repeated = combined.Where(row => row.Status == GogArchiveImportStatus.Suggested)
                .GroupBy(row => row.Products[0].Id).Where(group => group.Select(row => row.Path)
                    .Distinct(FileSystemPathIdentity.Comparer).Skip(1).Any()).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            var pendingPaths = _review?.Paused == true ? _review.PendingPaths.ToHashSet(FileSystemPathIdentity.Comparer) : null;
            return WithoutRepresentedFolderRows(combined).Select(row =>
                row.Status == GogArchiveImportStatus.Provisional && pendingPaths?.Contains(row.Path) == true
                        ? row with { Status = GogArchiveImportStatus.NotAssessed, Reason = GogArchiveImportReason.Interrupted }
                    : row.Status == GogArchiveImportStatus.Suggested && repeated.Contains(row.Products[0].Id)
                        ? row with { Status = GogArchiveImportStatus.Ambiguous, Reason = GogArchiveImportReason.MultipleFolders }
                        : row)
                .Select(row => row.Installer is { } installer && _folders.TryGetValue(installer.Reference.Directory, out var folder) &&
                    installer.Files.Any(name => folder.ImportReceiptFiles.ContainsKey(name) ||
                        bindings.ContainsKey(new(installer.Reference.Directory, name)))
                    ? row with { IsRegisteredInstaller = true } : row)
                .OrderBy(row => row.Status).ThenBy(row => row.Path, FileSystemPathIdentity.Comparer)
                .ThenBy(row => row.Installer?.Reference.FileName, FileSystemPathIdentity.Comparer).ToArray();

            GogArchiveProduct Product(string id)
            {
                var assignment = byId.GetValueOrDefault(id);
                var product = _products.GetValueOrDefault(id);
                return new(id, assignment?.ProductTitle ?? product?.Title ?? $"GOG {id}", assignment?.BaseProductId ?? product?.BaseProductId);
            }
            GogArchiveImportReason MissingReason() => _review?.Paused == true
                ? GogArchiveImportReason.Interrupted : GogArchiveImportReason.MissingMetadata;
            (GogArchiveImportStatus Status, GogArchiveImportReason Reason) EvaluateCandidate(string id, bool strong)
            {
                if (!_importOwnershipLoaded)
                    return (GogArchiveImportStatus.NotAssessed, MissingReason());
                if (!_products.ContainsKey(id))
                    return (GogArchiveImportStatus.Unknown, GogArchiveImportReason.MissingMetadata);
                if (strong)
                    return (GogArchiveImportStatus.Suggested, GogArchiveImportReason.None);
                if (_review is { Paused: true } pending && pending.BlockedProduct == id)
                    return (GogArchiveImportStatus.NotAssessed, GogArchiveImportReason.Interrupted);
                if (_review?.Products.GetValueOrDefault(id)?.Missing == true)
                    return (GogArchiveImportStatus.NotAssessed, GogArchiveImportReason.MissingMetadata);
                return (GogArchiveImportStatus.Provisional, GogArchiveImportReason.WeakEvidence);
            }
            bool FamilyKnown(string id) => Product(id).BaseProductId != null ||
                _review?.Products.GetValueOrDefault(id) is { Missing: false, DlcIds.Length: > 0 } data &&
                GogArchiveImportCheckpoint.IsFresh(data.FetchedAt);
            string Family(string id) => Product(id).BaseProductId ?? id;
            static bool Contains(string root, string source) => GogArchiveManifestStore.ContainsDirectory(root, source);
        }

        private IEnumerable<GogArchiveImportRow> WithoutRepresentedFolderRows(GogArchiveImportRow[] rows)
        {
            if (_managedFolderInstallers.Count == 0)
                return rows;
            var represented = rows.Where(row => row.Status == GogArchiveImportStatus.Confirmed &&
                    row.Installer is { PrimaryIdentity: not null } installer && row.Products is [var product] &&
                    _managedFolderInstallers.Contains((row.Path, product.Id, installer.Reference)))
                .Select(row => (row.Path, row.Products[0].Id)).ToHashSet();
            var folderFindings = rows.Where(row => row.Installer == null && row.Status != GogArchiveImportStatus.Confirmed)
                .Select(row => row.Path).ToHashSet(FileSystemPathIdentity.Comparer);
            const GogArchiveImportHint receiptHints = GogArchiveImportHint.Receipt | GogArchiveImportHint.Directory;
            return rows.Where(row => !(row.Installer == null && row.Status == GogArchiveImportStatus.Confirmed &&
                row.Products is [var product] && row.Hints.HasFlag(GogArchiveImportHint.Receipt) &&
                (row.Hints & ~receiptHints) == 0 && !folderFindings.Contains(row.Path) &&
                represented.Contains((row.Path, product.Id))));
        }
    }
}
