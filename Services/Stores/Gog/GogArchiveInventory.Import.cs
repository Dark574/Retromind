using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveImportStatus { Confirmed, Suggested, Ambiguous, Unknown, Conflict }

[Flags]
internal enum GogArchiveImportHint { None = 0, Directory = 1, InstallerName = 2, ProviderName = 4, Marker = 8, Receipt = 16 }

internal sealed record GogArchiveImportRow(string Path, GogArchiveImportStatus Status,
    IReadOnlyList<GogArchiveProduct> Products, GogArchiveImportHint Hints);

internal sealed record GogArchiveImportChoice(GogArchiveAssignment Assignment, LinuxFileSystemHelper.EntryIdentity DirectoryIdentity);

internal sealed record GogArchiveImportPreview(GogArchiveManifestSnapshot Manifest, object AccountGeneration,
    GogArchiveReadStatus ReadStatus, GogArchiveCatalogStatus CatalogStatus, IReadOnlyList<GogArchiveProduct> Products,
    IReadOnlyList<GogArchiveImportRow> Rows, IReadOnlyDictionary<string, LinuxFileSystemHelper.EntryIdentity> Directories,
    GogArchiveInventoryMetrics Metrics, GogArchiveHttpObservation? HttpRestriction);

public sealed partial class GogArchiveInventory
{
    internal Task<GogArchiveImportPreview> PreviewImportAsync(GogArchiveManifestStore store, DownloadSettings settings,
        IProgress<GogArchiveInventoryProgress>? progress = null, CancellationToken ct = default)
    {
        var account = auth.CatalogAccountGeneration;
        return Task.Run(async () =>
        {
            var manifest = await store.LoadAsync(settings, ct).ConfigureAwait(false);
            var diagnostics = new GogArchiveImportHttpDiagnostics();
            try
            {
                return await new Scan(auth, library, installer, new(FileSystemPathIdentity.Comparer), progress,
                    completedDirectories: null, adoption: null, ct, diagnostics).PreviewImportAsync(store, settings, manifest, account)
                    .ConfigureAwait(false);
            }
            finally { diagnostics.Report(errorService); }
        }, ct);
    }

    private sealed partial class Scan
    {
        private readonly HashSet<string> _unclearParents = new(StringComparer.Ordinal);

        internal async Task<GogArchiveImportPreview> PreviewImportAsync(GogArchiveManifestStore store,
            DownloadSettings settings, GogArchiveManifestSnapshot manifest, object account)
        {
            _previewImport = true;
            var resolvedAccount = account;
            try
            {
                EnumerateArchive(settings);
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
                    var receiptDirectories = _folders.Values.Where(folder =>
                        folder.Files.Keys.Any(name => name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.Ordinal)));
                    var index = store.ReadImportReceipts(settings, manifest,
                        receiptDirectories.Select(folder => folder.RelativePath), ct);
                    foreach (var receipt in index.Receipts)
                    {
                        if (_folders.TryGetValue(receipt.SourceDirectory, out var source))
                            source.ImportReceipts.Add(receipt.Assignment.ProductId);
                        if (_folders.TryGetValue(receipt.Assignment.RelativePath, out var assigned))
                            assigned.ImportReceipts.Add(receipt.Assignment.ProductId);
                    }
                    if (index.Issues.Count > 0)
                        _readStatus = GogArchiveReadStatus.Partial;
                }

                var session = await LoadCatalogAsync(account).ConfigureAwait(false);
                VerifyArchive(session);
                resolvedAccount = session?.Generation ?? account;
                Report(GogArchiveScanPhase.Suggesting, true);
                var rows = BuildImportRows(manifest);
                VerifyArchive(session);
                if (_catalogStatus == GogArchiveCatalogStatus.AccountChanged)
                    rows = BuildImportRows(manifest);
                return Result(_readStatus, rows);
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                return Result(ReadStatus(ex), []);
            }

            GogArchiveImportPreview Result(GogArchiveReadStatus state, IReadOnlyList<GogArchiveImportRow> rows) =>
                new(manifest, resolvedAccount, state, _catalogStatus, CatalogProducts(), rows,
                    _folders.ToDictionary(item => item.Key, item => item.Value.Directory.Entry, FileSystemPathIdentity.Comparer),
                    Finish(state, [], []).Metrics, importHttp?.FirstRestriction);
        }

        private void IndexImportHints()
        {
            var titles = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var variants = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var prefixes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var product in _products.Values)
            {
                var title = SearchKey(product.Title);
                if (title.Length == 0 || product.Title == $"GOG {product.Id}")
                    continue;
                Index(titles, title, product.Id);
                var variant = ImportTitleKey(title);
                if (variant.Length == 0)
                    continue;
                Index(variants, variant, product.Id);
                for (var split = variant.IndexOf(' '); split >= 0; split = variant.IndexOf(' ', split + 1))
                    if (split >= 4)
                        Index(prefixes, variant[..split], product.Id);
            }

            foreach (var folder in _folders.Values)
            {
                ct.ThrowIfCancellationRequested();
                var key = SearchKey(Path.GetFileName(folder.RelativePath));
                var variant = ImportTitleKey(key);
                if (titles.TryGetValue(key, out var exact) || variants.TryGetValue(variant, out exact))
                {
                    folder.ImportDirectoryHintExact = true;
                    folder.ImportDirectoryHints.UnionWith(exact);
                }
                else if (prefixes.TryGetValue(variant, out var prefix))
                    folder.ImportDirectoryHints.UnionWith(prefix);

                if (TryReadFolderId(Path.GetFileName(folder.RelativePath)) is { } pathId && _products.ContainsKey(pathId))
                    folder.ImportMarkers.Add(pathId);
                foreach (var file in folder.Files.Values)
                {
                    if (!LooksLikeInstaller(file.Name))
                        continue;
                    var stem = Path.GetFileNameWithoutExtension(file.Name);
                    var nameKey = SearchKey(stem);
                    if (nameKey.StartsWith("setup ", StringComparison.Ordinal) || nameKey.StartsWith("gog ", StringComparison.Ordinal))
                        nameKey = nameKey[(nameKey.IndexOf(' ') + 1)..];
                    else if (Path.GetExtension(file.Name).ToLowerInvariant() is not (".sh" or ".run"))
                        continue;
                    // Prefer the longest title match. The rest can be a version, part or language label.
                    while (nameKey.Length > 0)
                    {
                        if (titles.TryGetValue(nameKey, out var names) || variants.TryGetValue(nameKey, out names))
                        {
                            folder.ImportNameHints.Add(names);
                            break;
                        }
                        var split = nameKey.LastIndexOf(' ');
                        nameKey = split < 0 ? string.Empty : nameKey[..split];
                    }
                }
            }

            foreach (var folder in _folders.Values)
            {
                ct.ThrowIfCancellationRequested();
                if (!folder.Files.Keys.Any(LooksLikeInstaller))
                    continue;
                foreach (var id in Ancestors(folder).SelectMany(parent => parent.ImportDirectoryHints)
                    .Concat(folder.ImportMarkers).Concat(folder.ImportReceipts).Concat(folder.ImportNameHints.SelectMany(ids => ids)))
                    if (_products.ContainsKey(id))
                        AddHint(folder, id);
            }

            static void Index(Dictionary<string, HashSet<string>> index, string key, string id)
            {
                if (!index.TryGetValue(key, out var ids))
                    index.Add(key, ids = new(StringComparer.Ordinal));
                ids.Add(id);
            }
        }

        private static string ImportTitleKey(string key)
        {
            // Standalone I can label the first entry in a series. II and later remain significant.
            key = string.Join(' ', key.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where((word, index) => index == 0 || word != "i"));
            foreach (var suffix in new[] { " game of the year edition", " game of the year", " goty edition", " goty" })
                if (key.EndsWith(suffix, StringComparison.Ordinal))
                    return key[..^suffix.Length];
            return key;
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

        private IReadOnlyList<GogArchiveImportRow> BuildImportRows(GogArchiveManifestSnapshot manifest)
        {
            var byId = manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
            var byPath = manifest.Assignments.ToLookup(entry => entry.RelativePath, FileSystemPathIdentity.Comparer);
            var rows = manifest.Assignments.Select(entry => new GogArchiveImportRow(entry.RelativePath,
                GogArchiveImportStatus.Confirmed, [new(entry.ProductId, entry.ProductTitle ?? Product(entry.ProductId).Title, entry.BaseProductId)],
                GogArchiveImportHint.None)).ToList();
            var hasCatalog = _catalogStatus is GogArchiveCatalogStatus.Available or GogArchiveCatalogStatus.Partial or
                GogArchiveCatalogStatus.AccessDenied or GogArchiveCatalogStatus.RateLimited;
            foreach (var folder in _folders.Values)
            {
                ct.ThrowIfCancellationRequested();
                if (!folder.Files.Keys.Any(LooksLikeInstaller) && !folder.Skipped.Any(LooksLikeInstaller) &&
                    folder.ImportReceipts.Count == 0 && folder.ImportMarkers.Count == 0)
                    continue;

                var ancestors = Ancestors(folder).ToArray();
                var containing = ancestors.Select(parent => byPath[parent.RelativePath]).FirstOrDefault(entries => entries.Any())
                    ?.ToArray() ?? [];
                var nameMatch = hasCatalog ? ancestors.FirstOrDefault(parent => parent.ImportDirectoryHintExact) ??
                    ancestors.FirstOrDefault(parent => parent.ImportDirectoryHints.Count > 0) : null;
                var evidence = new List<(IEnumerable<string> Ids, GogArchiveImportHint Hint)>();
                if (nameMatch != null)
                    evidence.Add((nameMatch.ImportDirectoryHints, GogArchiveImportHint.Directory));
                if (hasCatalog)
                {
                    evidence.AddRange(folder.ImportNameHints.Select(ids => ((IEnumerable<string>)ids, GogArchiveImportHint.InstallerName)));
                    evidence.AddRange(folder.Candidates
                        .SelectMany(candidate => candidate.Variant.Files.Where(file => file.Name != null && folder.Files.ContainsKey(file.Name))
                            .Select(file => (Name: file.Name!, Id: candidate.Product.Id)))
                        .GroupBy(file => file.Name, FileSystemPathIdentity.Comparer)
                        .Select(parts => (parts.Select(part => part.Id), GogArchiveImportHint.ProviderName)));
                }
                if (folder.ImportMarkers.Count > 0)
                    evidence.Add((folder.ImportMarkers, GogArchiveImportHint.Marker));
                if (folder.ImportReceipts.Count > 0)
                    evidence.Add((folder.ImportReceipts, GogArchiveImportHint.Receipt));

                var ids = evidence.SelectMany(entry => entry.Ids).Distinct(StringComparer.Ordinal).ToArray();
                var hints = evidence.Aggregate(GogArchiveImportHint.None, (all, entry) => all | entry.Hint);
                var families = ids.Select(Family).ToHashSet(StringComparer.Ordinal);
                var common = new HashSet<string>(families, StringComparer.Ordinal);
                foreach (var entry in evidence)
                    common.IntersectWith(entry.Ids.Select(Family));
                var existing = containing.Select(entry => entry.BaseProductId ?? entry.ProductId).ToHashSet(StringComparer.Ordinal);
                if ((families.Count > 0 && common.Count == 0) || existing.Count > 0 && families.Any(family => !existing.Contains(family)))
                {
                    AddIssue(GogArchiveImportStatus.Conflict, ids.Concat(containing.Select(entry => entry.ProductId)));
                    continue;
                }
                if (common.Count > 1 || ids.Any(_unclearParents.Contains))
                {
                    AddIssue(GogArchiveImportStatus.Ambiguous, ids);
                    continue;
                }
                if (common.Count == 0)
                {
                    if (containing.Length == 0)
                        AddIssue(GogArchiveImportStatus.Unknown, []);
                    continue;
                }

                var family = common.Single();
                var anchor = containing.FirstOrDefault()?.RelativePath ??
                    ancestors.FirstOrDefault(parent => parent.ImportDirectoryHints.Count > 0 &&
                        parent.ImportDirectoryHints.All(id => Family(id) == family))?.RelativePath ?? folder.RelativePath;
                foreach (var id in ids.Where(id => Family(id) == family))
                {
                    var status = byId.TryGetValue(id, out var saved)
                        ? GogArchiveImportStatus.Conflict
                        : hasCatalog && _products.ContainsKey(id) ? GogArchiveImportStatus.Suggested : GogArchiveImportStatus.Unknown;
                    if (saved != null && Contains(saved.RelativePath, folder.RelativePath))
                        continue;
                    rows.Add(new(anchor, status, [Product(id)], hints));
                }

                void AddIssue(GogArchiveImportStatus status, IEnumerable<string> options) =>
                    rows.Add(new(folder.RelativePath, status, options.Distinct(StringComparer.Ordinal).Select(Product)
                        .OrderBy(item => item.Title, StringComparer.CurrentCulture).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray(), hints));
            }

            var combined = rows.GroupBy(row => (row.Path, row.Status, Ids: string.Join(',', row.Products.Select(product => product.Id))))
                .Select(group => group.First() with { Hints = group.Aggregate(GogArchiveImportHint.None, (hints, row) => hints | row.Hints) })
                .ToArray();
            var repeated = combined.Where(row => row.Status == GogArchiveImportStatus.Suggested)
                .GroupBy(row => row.Products[0].Id).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            var conflicts = combined.Where(row => row.Status == GogArchiveImportStatus.Conflict)
                .Select(row => row.Path).ToHashSet(FileSystemPathIdentity.Comparer);
            var conflictParents = conflicts.Where(_folders.ContainsKey).SelectMany(path => Ancestors(_folders[path]))
                .Select(folder => folder.RelativePath).ToHashSet(FileSystemPathIdentity.Comparer);
            return combined.Select(row => row.Status != GogArchiveImportStatus.Suggested ? row :
                _folders.TryGetValue(row.Path, out var folder) && Ancestors(folder).Any(parent => conflicts.Contains(parent.RelativePath)) ||
                conflictParents.Contains(row.Path) ? row with { Status = GogArchiveImportStatus.Conflict } :
                repeated.Contains(row.Products[0].Id) ? row with { Status = GogArchiveImportStatus.Ambiguous } : row)
                .OrderBy(row => row.Status).ThenBy(row => row.Path, FileSystemPathIdentity.Comparer).ToArray();

            GogArchiveProduct Product(string id) => _products.GetValueOrDefault(id) ??
                new(id, byId.GetValueOrDefault(id)?.ProductTitle ?? $"GOG {id}", byId.GetValueOrDefault(id)?.BaseProductId);
            string Family(string id) => Product(id).BaseProductId ?? id;
            static bool Contains(string root, string source) => GogArchiveManifestStore.ContainsDirectory(root, source);
        }
    }
}
