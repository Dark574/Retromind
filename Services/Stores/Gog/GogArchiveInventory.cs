using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog.Auth;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveCatalogStatus { Available, SignInRequired, AccessDenied, Unavailable, Partial, RateLimited, AccountChanged }
internal enum GogArchiveReadStatus { Available, Missing, UnsafeOrUnreadable, DifferentVolume, Partial }
internal enum GogArchiveMappingStatus { Unknown, Suggested, Manual, Verified, Historical, Ambiguous }
internal enum GogArchiveEvidence { Current, Historical, IncompleteOrDamaged, DifferentFromCurrent, Unverified, Recorded }
internal enum GogArchivePartStatus { Verified, Missing, Different, Unreadable, NoProviderDigest, Recorded, Unchecked, WrongSize }
internal enum GogArchiveScanPhase { Enumerating, Catalog, Verifying, Suggesting }

internal sealed record GogArchiveInventoryProgress(GogArchiveScanPhase Phase, int Directories, int Files,
    int MetadataRequests, long BytesRead);
internal sealed record GogArchiveInventoryMetrics(int Directories, int Files, int InstallerCandidates,
    int InstallerOpens, int ReceiptOpens, int HashPasses, long BytesRead, int MetadataRequests, TimeSpan Elapsed);
internal sealed record GogArchivePartResult(string Name, GogArchivePartStatus Status, string? Sha256,
    LinuxFileSystemHelper.FileStamp? Stamp = null, long? ExpectedSize = null, long? ObservedSize = null);
internal sealed record GogArchivePackageResult(GogArchiveProduct Product, GogArchiveVariant Variant,
    GogArchiveEvidence Evidence, IReadOnlyList<GogArchivePartResult> Parts, string? LegacyRevision = null, bool VariantAmbiguous = false,
    string? LegacyPayloadRevision = null, GogArchivePackageReceipt? RecordedReceipt = null, DateTimeOffset? CheckedAt = null);
internal sealed record GogArchiveDirectoryResult(string RelativePath, GogArchiveMappingStatus Mapping,
    IReadOnlyList<GogArchiveProduct> Products, IReadOnlyList<GogArchivePackageResult> Packages,
    IReadOnlyList<string> ProtectedFiles, bool SharesProductWithAnotherDirectory, GogArchiveProduct? ManualProduct = null)
{
    private bool HasProvenProducts => Mapping is GogArchiveMappingStatus.Verified or GogArchiveMappingStatus.Historical ||
        Mapping == GogArchiveMappingStatus.Ambiguous && Packages.Any(package =>
            package.Evidence is GogArchiveEvidence.Current or GogArchiveEvidence.Historical);

    private bool ManualConflicts => ManualProduct != null && HasProvenProducts &&
        !Products.Any(product => product.Id == ManualProduct.Id || product.BaseProductId == ManualProduct.Id);
    internal GogArchiveMappingStatus EffectiveMapping => ManualConflicts ? GogArchiveMappingStatus.Ambiguous :
        ManualProduct != null && !HasProvenProducts ? GogArchiveMappingStatus.Manual : Mapping;
    internal IReadOnlyList<GogArchiveProduct> EffectiveProducts => ManualProduct == null ? Products :
        ManualConflicts ? Products.Append(ManualProduct).ToArray() : HasProvenProducts ? Products : [ManualProduct];
}
internal sealed record GogArchiveInventoryResult(GogArchiveReadStatus ReadStatus, GogArchiveCatalogStatus CatalogStatus,
    IReadOnlyList<GogArchiveProduct> Products, IReadOnlyList<GogArchiveDirectoryResult> Directories, GogArchiveInventoryMetrics Metrics);

public sealed partial class GogArchiveInventory(GogAuthService auth, GogLibraryService library, GogInstallService installer,
    IErrorService? errorService = null)
{
    internal GogArchiveCheckStore? CheckStore { get; init; }

    internal Task<GogArchiveInventoryResult> ScanAsync(DownloadSettings selection,
        IReadOnlyDictionary<string, string>? manualMappings = null,
        IProgress<GogArchiveInventoryProgress>? progress = null, CancellationToken ct = default,
        IProgress<IReadOnlyList<GogArchiveDirectoryResult>>? completedDirectories = null,
        GogArchiveAdoptionSession? adoption = null, object? expectedAccount = null,
        GogArchiveImportHttpDiagnostics? diagnostics = null)
    {
        // Snapshot caller-owned input before moving directory enumeration and hashing off the UI thread.
        var mappings = manualMappings == null
            ? new Dictionary<string, string>(FileSystemPathIdentity.Comparer)
            : new Dictionary<string, string>(manualMappings, FileSystemPathIdentity.Comparer);
        var accountGeneration = expectedAccount ?? auth.CatalogAccountGeneration;
        return Task.Run(async () =>
        {
            var scan = new Scan(auth, library, installer, mappings, progress, completedDirectories, adoption, ct, diagnostics);
            try { return await scan.RunAsync(selection, accountGeneration).ConfigureAwait(false); }
            finally
            {
                if (diagnostics != null)
                    diagnostics.VerificationMetrics = scan.Metrics();
            }
        }, ct);
    }

    private sealed partial class Scan(GogAuthService auth, GogLibraryService library, GogInstallService installer,
        Dictionary<string, string> manual, IProgress<GogArchiveInventoryProgress>? progress,
        IProgress<IReadOnlyList<GogArchiveDirectoryResult>>? completedDirectories, GogArchiveAdoptionSession? adoption,
        CancellationToken ct, GogArchiveImportHttpDiagnostics? importHttp = null)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Dictionary<string, Folder> _folders = new(FileSystemPathIdentity.Comparer);
        private readonly Dictionary<string, GogArchiveProduct> _products = new(StringComparer.Ordinal);
        private readonly Dictionary<string, GogInstallService.ArchiveProductMetadata> _metadata = new(StringComparer.Ordinal);
        private readonly Dictionary<string, GogArchiveFileMetadata> _parts = new(StringComparer.Ordinal);
        private readonly HashSet<GogInstallService.ArchiveGroup> _groupsOutsidePendingScope = [];
        private readonly Dictionary<long, HashSet<Folder>> _sizes = [];
        private readonly Dictionary<long, HashSet<Folder>> _roundedSizes = [];
        private readonly Dictionary<string, HashSet<Folder>> _productHints = new(StringComparer.Ordinal);
        private readonly Dictionary<string, GogArchiveChecksumResult> _importChecksums = new(StringComparer.Ordinal);
        private bool _previewImport;
        private bool UsesImportMetadata => adoption?.IsImport == true;
        private GogArchiveVolume? _volume;
        private StoreDirectoryDeletionHelper.DirectoryIdentity _root;
        private GogArchiveCatalogStatus _catalogStatus = GogArchiveCatalogStatus.Unavailable;
        private GogArchiveReadStatus _readStatus = GogArchiveReadStatus.Available;
        private long _lastProgress;
        private int _files, _installerCandidates, _installerOpens, _receiptOpens, _hashPasses, _requests;
        private long _bytesRead;

        internal async Task<GogArchiveInventoryResult> RunAsync(DownloadSettings settings, object accountGeneration)
        {
            var loadCatalog = true;
            try
            {
                EnumerateArchive(settings);
                if (_volume?.ArchiveId != null && ReceiptDirectories() is { Length: > 0 } receiptDirectories)
                {
                    var store = new GogArchiveManifestStore();
                    var manifest = adoption?.Manifest ?? await store.LoadAsync(settings).ConfigureAwait(false);
                    var index = store.ReadImportReceipts(settings, manifest, receiptDirectories, ct);
                    if (index.Issues.Count > 0)
                    {
                        foreach (var receipt in index.Receipts)
                            if (_folders.TryGetValue(receipt.SourceDirectory, out var folder))
                                foreach (var file in receipt.ActiveParts())
                                    folder.AddReceiptPart(file.RelativePath, receipt.Assignment.ProductId);
                        ExcludeUnpublishedFiles(index.Issues);
                    }
                }
                if (adoption is { Manifest.IgnoredImports.IsEmpty: false })
                {
                    ApplyIgnoredImports(adoption.Manifest, adoption.Receipts);
                    if (_ignoredImportFiles!.Count > 0)
                        loadCatalog = adoption.RestrictIgnoredImports(IsIgnoredImport, OnlyIgnoredInstallers);
                }
                IndexCandidateSizes();
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                return Finish(ReadStatus(ex), [], []);
            }

            var session = loadCatalog ? await LoadCatalogAsync(accountGeneration).ConfigureAwait(false) : null;
            var bindings = adoption?.IsImport == true
                ? adoption.BoundInstallers.ToLookup(reference => reference.Directory, FileSystemPathIdentity.Comparer) : null;
            try
            {
                await VerifyDirectoriesAsync(session, bindings).ConfigureAwait(false);
                VerifyArchive(session);
                if (adoption != null && bindings != null && _catalogStatus != GogArchiveCatalogStatus.AccountChanged &&
                    _readStatus is GogArchiveReadStatus.Available or GogArchiveReadStatus.Partial)
                {
                    adoption.IncludeUnverifiedAssignments(ExplainUnmatchedInstaller, id => _products.GetValueOrDefault(id),
                        reference => FindBoundInstallerFiles(reference, bindings));
                    adoption.IncludeNewerOffers(FindNewerOffers);
                }
                return Finish(_readStatus, CatalogProducts(), BuildDirectories());
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                return Finish(ReadStatus(ex), [], []);
            }

            bool OnlyIgnoredInstallers(GogArchiveAssignment assignment)
            {
                if (!assignment.BoundInstallers.IsEmpty ||
                    !_ignoredImportFiles!.Any(folder => GogArchiveManifestStore.ContainsDirectory(assignment.RelativePath, folder.Key)))
                    return false;
                return !_folders.Values.Any(folder => GogArchiveManifestStore.ContainsDirectory(assignment.RelativePath, folder.RelativePath) &&
                    folder.Files.Keys.Concat(folder.Skipped).Any(name => LooksLikeInstaller(name) &&
                        GogArchiveManifestStore.IncludesInstaller(adoption!.Manifest.Assignments, assignment, folder.RelativePath, [name])));
            }
        }

        private GogArchiveAdoptionIssue ExplainUnmatchedInstaller(string productId)
        {
            if (!_products.ContainsKey(productId) || _unclearParents.Contains(productId) ||
                !_metadata.TryGetValue(productId, out var data) || !data.HasCompleteVariantList ||
                data.Groups.Where(group => !_groupsOutsidePendingScope.Contains(group)).SelectMany(group => group.Parts).Any(part =>
                    part.Downlink == null || _parts.GetValueOrDefault(part.Downlink) is not { Name: not null, Md5: not null }))
                return GogArchiveAdoptionIssue.ProviderMetadataUnavailable;
            return GogArchiveAdoptionIssue.NoMatchingOffer;
        }

        private void EnumerateArchive(DownloadSettings settings, Func<string, bool>? includeDirectory = null,
            List<GogArchiveScanGap>? gaps = null)
        {
            var root = GogInstallerArchive.GetArchiveRoot(settings);
            _volume = settings.GogArchiveIdentity != null || string.IsNullOrWhiteSpace(settings.EffectiveGogArchiveDirectory)
                ? GogArchiveVolume.Validate(settings) : null;
            _root = StoreDirectoryDeletionHelper.CaptureDirectory(root);
            _volume?.VerifyPath(root);
            if (adoption?.IsImport == true && !adoption.IsExpectedArchive(_root))
                throw new GogArchiveVolumeException(Downloads.DownloadReason.ArchiveVolumeDifferent);
            Enumerate(includeDirectory, gaps);
        }

        private async Task<GogAuthService.CatalogSession?> LoadCatalogAsync(object accountGeneration)
        {
            GogAuthService.CatalogSession? session = null;
            try
            {
                if (auth.ResolveCatalogAccountGeneration(accountGeneration) == null)
                    throw new AccountChangedException();
                var authenticated = await auth.GetCatalogSessionAsync(ct).ConfigureAwait(false);
                var current = auth.ResolveCatalogAccountGeneration(accountGeneration);
                if (current == null || authenticated != null && !ReferenceEquals(current, authenticated.Generation))
                    throw new AccountChangedException();
                session = authenticated;
                _catalogStatus = session == null ? GogArchiveCatalogStatus.SignInRequired : GogArchiveCatalogStatus.Available;
                if (session != null)
                    await CatalogAsync(session).ConfigureAwait(false);
            }
            catch (AccountChangedException)
            {
                _catalogStatus = GogArchiveCatalogStatus.AccountChanged;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsMetadataError(ex))
            {
                _catalogStatus = CatalogStatus(ex, GogArchiveCatalogStatus.Unavailable);
            }

            return session;
        }

        private IReadOnlyList<GogArchiveProduct> CatalogProducts() => _products.Values
            .OrderBy(product => product.Title, StringComparer.CurrentCulture).ThenBy(product => product.Id, StringComparer.Ordinal).ToArray();

        private void VerifyArchive(GogAuthService.CatalogSession? session)
        {
            _root.Verify();
            VerifyFolder(_root.Path);
            ct.ThrowIfCancellationRequested();
            InvalidateCatalogIfNeeded(session);
        }

        private async Task CatalogAsync(GogAuthService.CatalogSession session)
        {
            GogArchiveResponseObserver? observeResponse = importHttp == null ? null : importHttp.Observe;
            var resolvingPending = adoption?.IsResuming == true;
            var namedParts = new Dictionary<string, (GogArchiveFileMetadata Metadata, GogResolvedDownloadLink? Link)>(StringComparer.Ordinal);
            Report(GogArchiveScanPhase.Catalog, true);
            IReadOnlyList<Models.Stores.StoreGameRecord> games = [];
            try
            {
                games = await library.GetOwnedGamesAsync(session, ct, RequestStarted, observeResponse: observeResponse)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsMetadataError(ex))
            {
                if (importHttp?.FirstRestriction?.CatalogStatus is { } interrupted)
                {
                    _catalogStatus = interrupted;
                    return;
                }
                _catalogStatus = GogArchiveCatalogStatus.Partial;
            }
            var token = await AccessTokenAsync(session).ConfigureAwait(false);
            RequestStarted();
            var ids = await installer.ReadOwnedProductIdsAsync(token, ct, requireOwnedList: true, metadataOnly: UsesImportMetadata,
                observeResponse: observeResponse)
                .ConfigureAwait(false);
            ids.UnionWith(games.Select(game => game.StoreGameId).Where(GogInstallService.IsArchiveProductId));

            var titles = games.ToDictionary(game => game.StoreGameId, game => game.Title, StringComparer.Ordinal);
            var parents = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var id in ids.Order(StringComparer.Ordinal))
            {
                if (adoption?.IncludesProduct(id) == false)
                    continue;
                try
                {
                    token = await AccessTokenAsync(session).ConfigureAwait(false);
                    RequestStarted();
                    Report(GogArchiveScanPhase.Catalog);
                    var data = await installer.ReadArchiveProductAsync(id, token, ct, metadataOnly: UsesImportMetadata,
                        observeResponse: observeResponse).ConfigureAwait(false);
                    _metadata.Add(id, data);
                    if (!string.IsNullOrWhiteSpace(data.Title))
                        titles[id] = data.Title;
                    if (!data.HasInstallerList && _catalogStatus == GogArchiveCatalogStatus.Available)
                        _catalogStatus = GogArchiveCatalogStatus.Partial;
                    foreach (var child in data.DlcIds.Where(ids.Contains))
                        AddParent(child, id);
                    if (UsesImportMetadata && data.BaseProductId is { } parent && ids.Contains(parent))
                        AddParent(id, parent);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && IsMetadataError(ex))
                {
                    _catalogStatus = CatalogStatus(ex, GogArchiveCatalogStatus.Partial);
                    if (_catalogStatus is GogArchiveCatalogStatus.AccessDenied or GogArchiveCatalogStatus.RateLimited)
                        break;
                }
            }

            if (_catalogStatus == GogArchiveCatalogStatus.AccessDenied)
                return;
            foreach (var id in ids)
                _products.Add(id, new GogArchiveProduct(id, titles.GetValueOrDefault(id) ?? $"GOG {id}",
                    parents.TryGetValue(id, out var bases) && bases.Count == 1 ? bases.Single() : null));
            if (UsesImportMetadata)
                _unclearParents.UnionWith(parents.Where(item => item.Value.Count > 1).Select(item => item.Key));
            IndexProductHints();
            if (_catalogStatus is GogArchiveCatalogStatus.AccessDenied or GogArchiveCatalogStatus.RateLimited)
                return;
            Report(UsesImportMetadata ? GogArchiveScanPhase.Catalog : GogArchiveScanPhase.Verifying, true);

            foreach (var (id, data) in _metadata)
            {
                var product = _products[id];
                if (UsesImportMetadata && _unclearParents.Contains(id) || adoption?.IncludesProduct(id) == false)
                    continue;
                var assignedFolders = adoption?.IsImport == true
                    ? _folders.Values.Where(folder => folder.Files.Keys.Any(LooksLikeInstaller) &&
                        adoption.IncludesCandidate(folder.RelativePath, id)).ToArray()
                    : [];
                foreach (var group in data.Groups)
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsUnchangedVerificationGroup(id, data, group))
                    {
                        _groupsOutsidePendingScope.Add(group);
                        continue;
                    }
                    var candidates = FindCandidates(product, group);
                    candidates.UnionWith(assignedFolders);
                    if (adoption != null)
                        candidates.RemoveWhere(folder => !adoption.IncludesCandidate(folder.RelativePath, product.Id) ||
                            OnlyIgnoredGroupMatches(folder, group));
                    if (candidates.Count == 0)
                        continue;

                    var checkNames = resolvingPending || candidates.Any(folder => _ignoredImportFiles?.Contains(folder.RelativePath) == true);
                    if (checkNames)
                    {
                        var named = await ReadPartsAsync(group, resolveName: true, namesOnly: true).ConfigureAwait(false);
                        if (named == null)
                            return;
                        var names = named.Select(file => file.Name).OfType<string>().ToArray();
                        candidates.RemoveWhere(folder => IsIgnoredImport(folder.RelativePath, names) ||
                            resolvingPending && names.Length == group.Parts.Length &&
                            !adoption!.IncludesInstaller(folder.RelativePath, id, names));
                        if (candidates.Count == 0)
                        {
                            _groupsOutsidePendingScope.Add(group);
                            continue;
                        }
                    }

                    var files = await ReadPartsAsync(group, resolveName: checkNames, namesOnly: false).ConfigureAwait(false);
                    if (files == null)
                        return;
                    AddCandidates(candidates, product, group, files);
                }
            }

            async Task<List<GogArchiveFileMetadata>?> ReadPartsAsync(GogInstallService.ArchiveGroup group, bool resolveName, bool namesOnly)
            {
                var files = new List<GogArchiveFileMetadata>(group.Parts.Length);
                foreach (var part in group.Parts)
                {
                    var missing = new GogArchiveFileMetadata(part.Id, null, null, null);
                    try
                    {
                        var access = await AccessTokenAsync(session).ConfigureAwait(false);
                        if (part.Downlink is not { Length: > 0 } key)
                        {
                            if (_catalogStatus == GogArchiveCatalogStatus.Available)
                                _catalogStatus = GogArchiveCatalogStatus.Partial;
                            files.Add(missing);
                            continue;
                        }
                        if (_parts.TryGetValue(key, out var cached))
                        {
                            files.Add(cached with { Id = part.Id });
                            continue;
                        }

                        GogArchiveFileMetadata file;
                        if (resolveName)
                        {
                            if (!namedParts.TryGetValue(key, out var resolved))
                            {
                                resolved = await installer.ResolveArchivePartNameAsync(part, access, ImportRequestStarted, ct,
                                    observeResponse).ConfigureAwait(false);
                                namedParts.Add(key, resolved);
                            }
                            if (namesOnly)
                            {
                                files.Add(resolved.Metadata with { Id = part.Id });
                                continue;
                            }
                            file = await installer.ReadResolvedArchiveChecksumAsync(part, resolved.Metadata, resolved.Link,
                                _importChecksums, ImportRequestStarted, ct, observeResponse).ConfigureAwait(false);
                        }
                        else
                        {
                            file = UsesImportMetadata
                                ? await installer.ReadComparisonPartAsync(part, access, _importChecksums, ImportRequestStarted,
                                    ImportRequestStarted, ct, observeResponse: observeResponse).ConfigureAwait(false)
                                : await installer.ReadArchivePartAsync(part, access, RequestStarted, ct).ConfigureAwait(false);
                        }

                        _parts.Add(key, file);
                        files.Add(file with { Id = part.Id });
                        if (file.Md5 == null && _catalogStatus == GogArchiveCatalogStatus.Available)
                            _catalogStatus = GogArchiveCatalogStatus.Partial;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && IsMetadataError(ex))
                    {
                        _catalogStatus = CatalogStatus(ex, GogArchiveCatalogStatus.Partial);
                        if (_catalogStatus is GogArchiveCatalogStatus.AccessDenied or GogArchiveCatalogStatus.RateLimited)
                            return null;
                        if (part.Downlink is { Length: > 0 } key)
                            _parts.TryAdd(key, missing);
                        files.Add(missing);
                    }
                }
                return files;
            }

            void AddParent(string child, string parent)
            {
                if (!parents.TryGetValue(child, out var bases))
                    parents.Add(child, bases = new HashSet<string>(StringComparer.Ordinal));
                bases.Add(parent);
            }

            void ImportRequestStarted()
            {
                RequestStarted();
                Report(GogArchiveScanPhase.Catalog);
            }

            void AddCandidates(HashSet<Folder> candidates, GogArchiveProduct product, GogInstallService.ArchiveGroup group,
                List<GogArchiveFileMetadata> files)
            {
                var names = files.Select(file => file.Name).OfType<string>().ToArray();
                if (adoption != null && !adoption.IncludesParts(names))
                    return;
                var variant = new GogArchiveVariant(group.Platform, group.Language, group.Id, group.Version, files);
                foreach (var folder in candidates)
                    if (!IsIgnoredImport(folder.RelativePath, names) &&
                        (names.Any(folder.Files.ContainsKey) || names.Any(folder.Skipped.Contains)) &&
                        (adoption?.IsImport != true || adoption.IncludesInstaller(folder.RelativePath, product.Id, names)))
                        folder.Candidates.Add((product, variant, group.HasConsistentFileList));
            }
        }

        private static bool OnlyIgnoredGroupMatches(Folder folder, GogInstallService.ArchiveGroup group)
        {
            // Before resolving downlinks the catalogue gives sizes, but cannot identify local names.
            // Do not fetch a group that fits only excluded files. Keep uncertain size matches
            // eligible, including GOG's rounded sizes, and check resolved names before checksums.
            return folder.IgnoredFiles.Count > 0 &&
                group.Parts.All(part => folder.IgnoredFiles.Any(file => MatchesImportSize(part.Size, file.Size, allowRounded: true))) &&
                !folder.Files.Values.Any(file => LooksLikeInstaller(file.Name) && Matches(file)) &&
                !folder.Skipped.Any(LooksLikeInstaller);

            bool Matches(ArchiveFile file) => group.Parts.Any(part => MatchesImportSize(part.Size, file.Size, allowRounded: true));
        }

        private async Task VerifyDirectoriesAsync(GogAuthService.CatalogSession? session,
            ILookup<string, GogArchiveInstallerReference>? bindings)
        {
            InvalidateCatalogIfNeeded(session);
            if (adoption?.IsImport == true)
                Report(GogArchiveScanPhase.Verifying, true);
            var batch = new List<GogArchiveDirectoryResult>();
            var lastBatch = _clock.ElapsedMilliseconds;
            var previewSent = false;
            foreach (var folder in _folders.Values.OrderBy(folder => folder.RelativePath, FileSystemPathIdentity.Comparer))
            {
                ct.ThrowIfCancellationRequested();
                if (adoption != null && !adoption.IncludesFolder(folder.RelativePath))
                    continue;
                InvalidateCatalogIfNeeded(session);
                if (adoption?.IsImport == true && _catalogStatus == GogArchiveCatalogStatus.AccountChanged)
                    break;
                if (adoption?.IsImport == true)
                    AddRecordedImportPackages(folder);
                foreach (var candidate in folder.Candidates)
                    await CompareCurrentAsync(folder, candidate.Product, candidate.Variant, candidate.Consistent).ConfigureAwait(false);
                var localSets = bindings != null && folder.Packages.Count > 0
                    ? ImportSets(folder, bindings).Select(set => set.Installer).OfType<GogArchiveLocalInstallerSet>().ToArray() : [];
                folder.Candidates.Clear();
                if (adoption?.VerifyHistorical != false)
                    await ReadHistoricalAsync(folder).ConfigureAwait(false);
                InvalidateCatalogIfNeeded(session);
                if (adoption?.IsImport == true && _catalogStatus == GogArchiveCatalogStatus.AccountChanged)
                    break;

                if (completedDirectories == null && adoption == null)
                    continue;
                var result = BuildDirectory(folder);
                if (adoption != null)
                    adoption.Publish(result, folder.Directory.Entry,
                        () => session == null || auth.IsSameCatalogAccount(session),
                        name => folder.Files.ContainsKey(name) || folder.Skipped.Contains(name), localSets, ct);
                if (completedDirectories == null)
                    continue;
                batch.Add(result);
                if (batch.Count >= 24 || _clock.ElapsedMilliseconds - lastBatch >= 150 ||
                    !previewSent && result.Mapping is GogArchiveMappingStatus.Verified or GogArchiveMappingStatus.Historical)
                {
                    ReportBatch();
                    previewSent = true;
                }
            }
            if (batch.Count > 0)
                ReportBatch();

            void ReportBatch()
            {
                _root.Verify();
                VerifyFolder(_root.Path);
                completedDirectories?.Report(batch.ToArray());
                batch.Clear();
                lastBatch = _clock.ElapsedMilliseconds;
            }
        }

        private bool _providerResultsInvalidated;

        private void InvalidateCatalogIfNeeded(GogAuthService.CatalogSession? session)
        {
            if (session != null && !auth.IsSameCatalogAccount(session))
                _catalogStatus = GogArchiveCatalogStatus.AccountChanged;
            if (_providerResultsInvalidated || _catalogStatus != GogArchiveCatalogStatus.AccountChanged &&
                (_previewImport || _catalogStatus != GogArchiveCatalogStatus.AccessDenied))
                return;
            _providerResultsInvalidated = true;
            _products.Clear();
            _productHints.Clear();
            foreach (var folder in _folders.Values)
            {
                folder.Candidates.Clear();
                folder.Packages.RemoveAll(package => package.LegacyRevision == null);
                for (var index = 0; index < folder.Packages.Count; index++)
                {
                    var package = folder.Packages[index];
                    folder.Packages[index] = package with
                    {
                        Product = new GogArchiveProduct(package.Product.Id, $"GOG {package.Product.Id}", null)
                    };
                }
            }
        }

        private async Task<string> AccessTokenAsync(GogAuthService.CatalogSession initial)
        {
            ct.ThrowIfCancellationRequested();
            if (!auth.IsSameCatalogAccount(initial))
                throw new AccountChangedException();
            var current = await auth.GetCatalogSessionAsync(ct).ConfigureAwait(false);
            if (!auth.IsSameCatalogAccount(initial))
                throw new AccountChangedException();
            return current?.AccessToken ?? throw new HttpRequestException("GOG archive session expired.", null, HttpStatusCode.Unauthorized);
        }

        private void RequestStarted() => _requests++;

        private void Report(GogArchiveScanPhase phase, bool force = false)
        {
            if (progress == null || !force && _clock.ElapsedMilliseconds - _lastProgress < 150)
                return;
            _lastProgress = _clock.ElapsedMilliseconds;
            progress.Report(new GogArchiveInventoryProgress(phase, _folders.Count, _files, _requests, _bytesRead));
        }

        private GogArchiveInventoryResult Finish(GogArchiveReadStatus status, IReadOnlyList<GogArchiveProduct> products,
            IReadOnlyList<GogArchiveDirectoryResult> directories) => new(status, _catalogStatus, products, directories, Metrics());

        internal GogArchiveInventoryMetrics Metrics() => new(_folders.Count, _files, _installerCandidates, _installerOpens,
            _receiptOpens, _hashPasses, _bytesRead, _requests, _clock.Elapsed);

        private static bool IsReadError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException;
        internal static bool IsMetadataError(Exception error) =>
            error is HttpRequestException or JsonException or IOException or InvalidOperationException or TimeoutException or OperationCanceledException;
        private static GogArchiveCatalogStatus CatalogStatus(Exception error, GogArchiveCatalogStatus fallback) => error switch
        {
            HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } =>
                GogArchiveCatalogStatus.AccessDenied,
            HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => GogArchiveCatalogStatus.RateLimited,
            _ => fallback
        };

        private static GogArchiveReadStatus ReadStatus(Exception error) => error switch
        {
            DirectoryNotFoundException or GogArchiveVolumeException { Reason: Downloads.DownloadReason.ArchiveVolumeMissing } =>
                GogArchiveReadStatus.Missing,
            GogArchiveVolumeException { Reason: Downloads.DownloadReason.ArchiveVolumeDifferent } =>
                GogArchiveReadStatus.DifferentVolume,
            _ => GogArchiveReadStatus.UnsafeOrUnreadable
        };

        private sealed class AccountChangedException : Exception;
    }
}
