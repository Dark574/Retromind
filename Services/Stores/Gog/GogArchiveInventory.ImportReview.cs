using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog.Auth;

namespace Retromind.Services.Stores.Gog;

public sealed partial class GogArchiveInventory
{
    internal static string? ImportCheckpointPath => AppPaths.TryResolveDataPathForMutation(
        "Cache/Gog/archive-import-preview.json", out var path) ? path : null;

    internal DateTimeOffset? ImportRetryAt(string? path)
    {
        var id = auth.GetCatalogAccountId(auth.CatalogAccountGeneration);
        if (string.IsNullOrWhiteSpace(id))
            return null;
        var account = GogArchiveImportCheckpoint.Hash(id);
        var memory = _importMemory?.Source.Account == account ? _importMemory.RetryAt : null;
        if (memory > DateTimeOffset.UtcNow)
            return memory;
        var stored = GogArchiveImportCheckpoint.Load(path);
        return stored?.Source.Account == account && stored.RetryAt > DateTimeOffset.UtcNow ? stored.RetryAt : null;
    }

    internal bool DiscardImportCheckpoint(string? path, string? archiveRoot)
    {
        if (ImportRetryAt(path) != null || auth.GetCatalogAccountId(auth.CatalogAccountGeneration) == null &&
            GogArchiveImportCheckpoint.Load(path)?.RetryAt > DateTimeOffset.UtcNow)
            return false;
        _importMemory = null;
        if (path != null && archiveRoot != null && IsOutsideArchive(path, archiveRoot))
            GogArchiveImportCheckpoint.Delete(path);
        return true;
    }

    internal async Task<(GogArchiveImportCatalog? Catalog, GogArchiveCatalogStatus Status)> ResolveImportProductAsync(
        GogArchiveImportPreview preview, GogArchiveProduct product, bool loadDlcs, string archiveRoot, string? checkpointFile,
        CancellationToken ct, bool retryPicker = false)
    {
        await _importGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(preview.AccountGeneration, auth.CatalogAccountGeneration) ||
                !ReferenceEquals(preview.AccountGeneration, _importMemoryGeneration))
                return (null, GogArchiveCatalogStatus.AccountChanged);
            var state = _importMemory;
            if (state == null || !state.Titles.ContainsKey(product.Id))
                return (null, GogArchiveCatalogStatus.Unavailable);
            if (state.RetryAt > DateTimeOffset.UtcNow)
                return (null, GogArchiveCatalogStatus.RateLimited);
            if (state.Paused && !(retryPicker && loadDlcs && state.PickerPaused && state.BlockedStatus != 401))
                return (null, state.BlockedStatus is 401 or 403 ? GogArchiveCatalogStatus.AccessDenied : GogArchiveCatalogStatus.Partial);

            if (!GogArchiveImportCheckpoint.IsFresh(state.CatalogFetchedAt))
                return (null, GogArchiveCatalogStatus.Partial);

            var catalog = state.BuildCatalog();
            var current = catalog.Products.FirstOrDefault(item => item.Id == product.Id);
            if (current == null || loadDlcs && (current.BaseProductId != null || catalog.UnclearParents.Contains(current.Id)))
                return (null, GogArchiveCatalogStatus.Unavailable);
            if (!loadDlcs && current.HasKnownTitle || loadDlcs && !catalog.NeedsDlcLookup(current.Id))
                return (catalog, GogArchiveCatalogStatus.Available);

            var session = await auth.GetCatalogSessionAsync(ct).ConfigureAwait(false);
            if (session == null)
                return (null, GogArchiveCatalogStatus.SignInRequired);
            if (!ReferenceEquals(preview.AccountGeneration, session.Generation))
                return (null, GogArchiveCatalogStatus.AccountChanged);

            var diagnostics = new GogArchiveImportHttpDiagnostics(loadDlcs ? "ResolveDlcs" : "ResolveTitle");
            var clock = Stopwatch.StartNew();
            var changed = state.Paused;
            if (changed)
            {
                state.Paused = false;
                state.PickerPaused = false;
                state.BlockedStatus = null;
                state.RetryAt = null;
            }
            var status = GogArchiveCatalogStatus.Available;
            try
            {
                if (!loadDlcs || !catalog.LoadedDlcLists.Contains(current.Id))
                {
                    status = await ResolveAsync(current.Id, baseProductId: null, loadDlcList: loadDlcs).ConfigureAwait(false);
                    if (loadDlcs && status == GogArchiveCatalogStatus.Available)
                        catalog = state.BuildCatalog();
                }

                if (loadDlcs && status is GogArchiveCatalogStatus.Available or GogArchiveCatalogStatus.Partial)
                {
                    foreach (var dlc in catalog.Products.Where(item => item.BaseProductId == current.Id && !item.HasKnownTitle)
                        .OrderBy(item => item.Id, StringComparer.Ordinal))
                    {
                        var result = await ResolveAsync(dlc.Id, current.Id, loadDlcList: false).ConfigureAwait(false);
                        if (result != GogArchiveCatalogStatus.Available)
                            status = result;
                        if (result is not (GogArchiveCatalogStatus.Available or GogArchiveCatalogStatus.Partial))
                            break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                status = GogArchiveCatalogStatus.Partial;
            }
            finally
            {
                if (changed && checkpointFile != null && IsOutsideArchive(checkpointFile, archiveRoot) &&
                    auth.GetCatalogAccountId(session.Generation) is { Length: > 0 })
                    state.Save(checkpointFile);
                diagnostics.Report(errorService, null, clock.Elapsed, ct.IsCancellationRequested);
            }

            return auth.IsSameCatalogAccount(session)
                ? (state.BuildCatalog(), status) : (null, GogArchiveCatalogStatus.AccountChanged);

            async Task<GogArchiveCatalogStatus> ResolveAsync(string id, string? baseProductId, bool loadDlcList)
            {
                ct.ThrowIfCancellationRequested();
                if (!auth.IsSameCatalogAccount(session))
                    return GogArchiveCatalogStatus.AccountChanged;
                try
                {
                    var metadata = await installer.ReadArchiveProductAsync(id, session.AccessToken, ct,
                        metadataOnly: true, observeResponse: diagnostics.Observe).ConfigureAwait(false);
                    if (!auth.IsSameCatalogAccount(session))
                        return GogArchiveCatalogStatus.AccountChanged;
                    if ((!loadDlcList && !GogArchiveProduct.IsKnownTitle(id, metadata.Title)) ||
                        (baseProductId != null && metadata.BaseProductId is { } reportedParent && reportedParent != baseProductId))
                        return GogArchiveCatalogStatus.Partial;

                    var cached = state.Products.GetValueOrDefault(id);
                    var updated = GogArchiveImportProduct.From(metadata, cached);
                    if (loadDlcList && cached != null && GogArchiveImportCheckpoint.IsFresh(cached.FetchedAt))
                        updated = updated with { DlcIds = updated.DlcIds.Union(cached.DlcIds, StringComparer.Ordinal).ToArray() };
                    state.Products[id] = updated with
                    {
                        BaseProductId = updated.BaseProductId ?? baseProductId ?? cached?.BaseProductId,
                        DlcLookupCompleted = loadDlcList || updated.DlcLookupCompleted
                    };
                    changed = true;
                    return GogArchiveCatalogStatus.Available;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && Scan.IsMetadataError(ex))
                {
                    if (diagnostics.FirstRestriction is not { CatalogStatus: { } blocked } restriction)
                        return GogArchiveCatalogStatus.Partial;
                    state.Paused = true;
                    state.PickerPaused = true;
                    state.BlockedStatus = (int)restriction.Status;
                    state.RetryAt = restriction.RetryAt;
                    changed = true;
                    return blocked;
                }
            }
        }
        finally { _importGate.Release(); }
    }

    private static bool IsOutsideArchive(string path, string archiveRoot)
    {
        var relative = Path.GetRelativePath(archiveRoot, Path.GetFullPath(path));
        return relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relative);
    }

    private GogArchiveImportCheckpoint? _importMemory;
    private object? _importMemoryGeneration;
    private readonly SemaphoreSlim _importGate = new(1, 1);

    private sealed partial class Scan
    {
        private GogArchiveInventory? _owner;
        private GogArchiveImportCheckpoint? _review;
        private GogArchiveImportCatalog _importCatalog = GogArchiveImportCatalog.Empty;
        private string? _reviewFile;
        private object? _reviewAccount;
        private readonly Stopwatch _lastCheckpoint = Stopwatch.StartNew();
        private static readonly Regex ExplicitLanguage = new(@"[\[(](?<code>en|de|fr|es|it|pl|ru|pt|ja|ko|zh|cs|nl|hu|tr)(?:[-_][a-z]{2})?[\])]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        internal async Task<GogAuthService.CatalogSession?> LoadImportAsync(DownloadSettings settings,
            GogArchiveManifestSnapshot manifest, object account, GogArchiveImportAction work, string? checkpointFile)
        {
            GogAuthService.CatalogSession? session = null;
            try
            {
                if (!ReferenceEquals(account, auth.CatalogAccountGeneration))
                    throw new AccountChangedException();
                session = await auth.GetCatalogSessionAsync(ct).ConfigureAwait(false);
                if (session == null)
                {
                    _catalogStatus = GogArchiveCatalogStatus.SignInRequired;
                    return null;
                }

                _reviewAccount = session.Generation;
                var accountId = auth.GetCatalogAccountId(session.Generation);
                var identity = _root.Entry;
                var source = new GogArchiveImportSource(
                    GogArchiveImportCheckpoint.Hash(accountId ?? string.Empty),
                    GogArchiveImportCheckpoint.Hash($"{_root.Path}\n{identity.DeviceMajor}:{identity.DeviceMinor}:{identity.Inode}\n{settings.GogArchiveIdentity}"),
                    GogArchiveImportCheckpoint.Hash(JsonSerializer.Serialize(new { manifest.Status, manifest.ArchiveId, manifest.Assignments })));
                _reviewFile = !string.IsNullOrWhiteSpace(accountId) && checkpointFile != null &&
                    IsOutsideArchive(checkpointFile, _root.Path) ? checkpointFile : null;
                var prior = _owner?._importMemory;
                var priorGeneration = _owner?._importMemoryGeneration;
                var stored = prior?.Source == source ? prior : GogArchiveImportCheckpoint.Load(_reviewFile);
                var reuse = stored?.Source == source && (!string.IsNullOrWhiteSpace(accountId) ||
                    ReferenceEquals(priorGeneration, session.Generation));
                _review = reuse ? stored! : new() { Source = source };
                if (!reuse && stored?.Source.Account == source.Account && stored.RetryAt > DateTimeOffset.UtcNow)
                {
                    _review.RetryAt = stored.RetryAt;
                    _review.Paused = true;
                    _review.BlockedStatus = 429;
                }
                if (_owner != null)
                {
                    _owner._importMemory = _review;
                    _owner._importMemoryGeneration = session.Generation;
                }
                _catalogStatus = GogArchiveCatalogStatus.Available;
                _importOwnershipLoaded = GogArchiveImportCheckpoint.IsFresh(_review.CatalogFetchedAt);

                if (_review.RetryAt > DateTimeOffset.UtcNow)
                {
                    _catalogStatus = GogArchiveCatalogStatus.RateLimited;
                    return session;
                }
                if (_review.Paused && (work != GogArchiveImportAction.Continue ||
                    _review.BlockedStatus == 401 && ReferenceEquals(priorGeneration, session.Generation)))
                {
                    _catalogStatus = _review.BlockedStatus switch
                    {
                        403 or 401 => GogArchiveCatalogStatus.AccessDenied,
                        429 => GogArchiveCatalogStatus.RateLimited,
                        _ => GogArchiveCatalogStatus.Partial
                    };
                    return session;
                }

                if (!_importOwnershipLoaded)
                    await ReadImportAccountAsync(session).ConfigureAwait(false);
                if (_review.PickerPaused && work == GogArchiveImportAction.Continue)
                {
                    _review.PickerPaused = false;
                    _review.Paused = false;
                    _review.BlockedStatus = null;
                    _review.RetryAt = null;
                }
                if (work is GogArchiveImportAction.Review or GogArchiveImportAction.Continue)
                {
                    ApplyImportMetadata();
                    if (work == GogArchiveImportAction.Review || _review.Paused || _review.PendingPaths.Length > 0)
                        await ReviewImportAsync(manifest, session, work).ConfigureAwait(false);
                }
            }
            catch (AccountChangedException)
            {
                _catalogStatus = GogArchiveCatalogStatus.AccountChanged;
            }
            catch (Exception ex) when (IsMetadataError(ex))
            {
                var restriction = importHttp?.FirstRestriction;
                _catalogStatus = restriction?.CatalogStatus ?? CatalogStatus(ex, GogArchiveCatalogStatus.Partial);
                if (_review != null)
                {
                    _review.Paused = true;
                    _review.PickerPaused = false;
                    _review.BlockedStatus = (int?)restriction?.Status ??
                        (ex is HttpRequestException { StatusCode: { } status } ? (int)status : null);
                    _review.RetryAt = restriction?.RetryAt;
                }
            }
            finally
            {
                if (session != null && !auth.IsSameCatalogAccount(session))
                    _catalogStatus = GogArchiveCatalogStatus.AccountChanged;
                if (_catalogStatus != GogArchiveCatalogStatus.AccountChanged)
                    ApplyImportMetadata();
            }
            return session;
        }

        private async Task ReadImportAccountAsync(GogAuthService.CatalogSession session)
        {
            var state = _review!;
            Report(GogArchiveScanPhase.Catalog, true);
            var games = await library.GetOwnedGamesAsync(session, ct, RequestStarted, observeResponse: importHttp!.Observe)
                .ConfigureAwait(false);
            var titles = games.Where(game => GogInstallService.IsArchiveProductId(game.StoreGameId))
                .ToDictionary(game => game.StoreGameId, game => game.Title, StringComparer.Ordinal);
            if (state.CatalogFetchedAt == null)
                state.Titles = titles;
            var token = await AccessTokenAsync(session).ConfigureAwait(false);
            RequestStarted();
            var owned = await installer.ReadOwnedProductIdsAsync(token, ct, requireOwnedList: true, metadataOnly: true,
                observeResponse: importHttp.Observe).ConfigureAwait(false);
            foreach (var id in owned)
                titles.TryAdd(id, $"GOG {id}");
            foreach (var id in state.Products.Keys.Where(id => !titles.ContainsKey(id)).ToArray())
                state.Products.Remove(id);
            state.Titles = titles;
            state.CatalogFetchedAt = DateTimeOffset.UtcNow;
            _importOwnershipLoaded = true;
        }

        private async Task ReviewImportAsync(GogArchiveManifestSnapshot manifest, GogAuthService.CatalogSession session,
            GogArchiveImportAction work)
        {
            var state = _review!;
            var rows = BuildImportRows(manifest);
            var continuing = work == GogArchiveImportAction.Continue || state.Paused;
            var targetPaths = continuing && state.PendingPaths.Length > 0
                ? state.PendingPaths.ToHashSet(FileSystemPathIdentity.Comparer)
                : rows.Where(IsOpen)
                    .Select(row => row.Path).ToHashSet(FileSystemPathIdentity.Comparer);
            state.PendingPaths = targetPaths.ToArray();
            var blocked = state.BlockedProduct;
            state.Paused = false;
            state.BlockedStatus = null;
            state.RetryAt = null;
            state.Save(_reviewFile);

            var registered = RegisteredImportScopes(manifest);
            var families = RegisteredFamilyJobs(rows).Select(job => job.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var id in families.OrderByDescending(id => id == blocked).ThenBy(id => id, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                state.BlockedProduct = id;
                await ReviewProductAsync(id, [], session, loadDlcList: true).ConfigureAwait(false);
                PublishImportProgress();
            }
            if (families.Count > 0)
            {
                ApplyImportMetadata();
                rows = BuildImportRows(manifest);
                var openFamilies = RegisteredFamilyJobs(rows).Select(job => job.Key).ToHashSet(StringComparer.Ordinal);
                var assigned = manifest.Assignments.Select(assignment => assignment.ProductId).ToHashSet(StringComparer.Ordinal);
                var untitled = _importCatalog.Products.Where(product => !product.HasKnownTitle && !assigned.Contains(product.Id) &&
                    product.BaseProductId is { } parent && openFamilies.Contains(parent) && families.Contains(parent) &&
                    !_unclearParents.Contains(product.Id)).OrderByDescending(product => product.Id == blocked)
                    .ThenBy(product => product.Id, StringComparer.Ordinal).ToArray();
                foreach (var dlc in untitled)
                {
                    ct.ThrowIfCancellationRequested();
                    state.BlockedProduct = dlc.Id;
                    await ReviewProductAsync(dlc.Id, [], session, expectedParent: dlc.BaseProductId).ConfigureAwait(false);
                    PublishImportProgress();
                }
                if (untitled.Length > 0)
                {
                    ApplyImportMetadata();
                    rows = BuildImportRows(manifest);
                }
            }

            var jobs = rows.Where(row => IsOpen(row) && targetPaths.Contains(row.Path))
                .SelectMany(row =>
                {
                    var path = row.Installer?.Reference.Directory ?? row.Path;
                    return row.ReviewProductId is { } id
                        ? families.Contains(id) ? [] : [(Id: id, Path: path)]
                        : row.Products.Select(product => (product.Id, Path: path));
                })
                .Where(item => state.Titles.ContainsKey(item.Id))
                .ToLookup(item => item.Id, item => item.Path, StringComparer.Ordinal);
            foreach (var job in jobs.OrderByDescending(job => job.Key == blocked).ThenBy(job => job.Key, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                state.BlockedProduct = job.Key;
                var folders = job.Distinct(FileSystemPathIdentity.Comparer).Where(_folders.ContainsKey).Select(path => _folders[path]).ToArray();
                await ReviewProductAsync(job.Key, folders, session).ConfigureAwait(false);
                PublishImportProgress();
            }
            state.BlockedProduct = null;
            state.PendingPaths = [];

            IEnumerable<IGrouping<string, GogArchiveImportRow>> RegisteredFamilyJobs(IEnumerable<GogArchiveImportRow> candidates) => candidates
                .Where(row => IsOpen(row) && targetPaths.Contains(row.Path) && row.ReviewProductId != null &&
                    row.Reason == GogArchiveImportReason.AdditionalInstaller && row.Installer is { } installer &&
                    _folders.TryGetValue(installer.Reference.Directory, out var folder) &&
                    RegisteredImportBase(Ancestors(folder), registered)?.ProductId == row.ReviewProductId)
                .GroupBy(row => row.ReviewProductId!, StringComparer.Ordinal);
        }

        private static bool IsOpen(GogArchiveImportRow row) => (row.Products.Count > 0 || row.ReviewProductId != null) &&
            row.Status is GogArchiveImportStatus.Provisional or GogArchiveImportStatus.Ambiguous or GogArchiveImportStatus.NotAssessed;

        private async Task ReviewProductAsync(string id, IReadOnlyList<Folder> folders, GogAuthService.CatalogSession session,
            bool loadDlcList = false, string? expectedParent = null)
        {
            var state = _review!;
            state.Products.TryGetValue(id, out var product);
            GogInstallService.ArchiveProductMetadata? live = null;
            if (product == null || !GogArchiveImportCheckpoint.IsFresh(product.FetchedAt) ||
                loadDlcList && product is { DlcTitles: null, DlcLookupCompleted: false, Missing: false } ||
                product is { DlcTitles: null, DlcIds.Length: > 0 } && folders.Any(folder => HasUnidentifiedCompanion(folder, id)))
            {
                live = await ReadProductAsync().ConfigureAwait(false);
                product = live == null ? state.Products[id] : Register(live, product);
            }
            if (product.Missing)
                return;
            var parts = RelevantParts(id, product, folders).ToArray();
            if (parts.Length == 0)
                return;
            if (live == null)
            {
                // A saved part contains its name, size and identifiers. Request a fresh link only when a part is still open.
                live = await ReadProductAsync().ConfigureAwait(false);
                if (live == null)
                    return;
                product = Register(live, product);
                parts = RelevantParts(id, product, folders).ToArray();
            }
            foreach (var (group, part) in parts)
            {
                var current = product.Groups[group].Parts[part];
                var remote = live.Groups[group].Parts[part];
                if (string.IsNullOrWhiteSpace(remote.Downlink))
                    continue;
                try
                {
                    if (!_parts.TryGetValue(remote.Downlink, out var resolved))
                    {
                        var token = await AccessTokenAsync(session).ConfigureAwait(false);
                        resolved = await installer.ReadComparisonPartAsync(remote, token, _importChecksums, Started,
                            Started, ct, nameOnly: true, observeResponse: importHttp!.Observe).ConfigureAwait(false);
                        _parts[remote.Downlink] = resolved;
                    }
                    product.Groups[group].Parts[part] = current with { Name = resolved.Name, Resolved = true };
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    product.Groups[group].Parts[part] = current with { Resolved = true };
                }
                PublishImportProgress();
            }

            async Task<GogInstallService.ArchiveProductMetadata?> ReadProductAsync()
            {
                try
                {
                    var token = await AccessTokenAsync(session).ConfigureAwait(false);
                    Started();
                    return await installer.ReadArchiveProductAsync(id, token, ct, metadataOnly: true,
                        observeResponse: importHttp!.Observe).ConfigureAwait(false);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    _catalogStatus = GogArchiveCatalogStatus.Partial;
                    state.Products[id] = new(state.Titles[id], null, [], [], DateTimeOffset.UtcNow, Missing: true);
                    return null;
                }
            }

            GogArchiveImportProduct Register(GogInstallService.ArchiveProductMetadata metadata, GogArchiveImportProduct? previous)
            {
                var next = GogArchiveImportProduct.From(metadata, previous);
                if (loadDlcList && previous != null && GogArchiveImportCheckpoint.IsFresh(previous.FetchedAt))
                    next = next with { DlcIds = next.DlcIds.Union(previous.DlcIds, StringComparer.Ordinal).ToArray() };
                next = next with
                {
                    BaseProductId = next.BaseProductId ?? expectedParent,
                    DlcLookupCompleted = loadDlcList || next.DlcLookupCompleted
                };
                state.Products[id] = next;
                PublishImportProgress();
                return next;
            }

            void Started()
            {
                RequestStarted();
                Report(GogArchiveScanPhase.Catalog);
            }
        }

        private IEnumerable<(int Group, int Part)> RelevantParts(string id, GogArchiveImportProduct product, IReadOnlyList<Folder> folders)
        {
            var selection = new HashSet<(int Group, int Part)>();
            foreach (var folder in folders)
            {
                var candidates = new List<(int Group, int Part, string Name)>();
                var allowRounded = HasPackageHint(folder, id);
                var excludedGroups = _ignoredImportFiles?.Contains(folder.RelativePath) == true
                    ? product.Groups.Select(group => IsIgnoredImport(folder.RelativePath, group.Parts.Select(part => part.Name).OfType<string>())).ToArray()
                    : null;
                foreach (var file in folder.Files.Values.Where(file => LooksLikeInstaller(file.Name) && file.Size > 0))
                {
                    var language = ExplicitLanguage.Match(file.Name);
                    for (var groupIndex = 0; groupIndex < product.Groups.Length; groupIndex++)
                    {
                        var group = product.Groups[groupIndex];
                        if (excludedGroups?[groupIndex] == true ||
                            !CompatiblePlatform(file.Name, group.Platform) ||
                            language.Success && group.Language.Length > 0 &&
                            !string.Equals(group.Language.Split('-', '_')[0], language.Groups["code"].Value, StringComparison.OrdinalIgnoreCase))
                            continue;
                        for (var partIndex = 0; partIndex < group.Parts.Length; partIndex++)
                            if (MatchesImportSize(group.Parts[partIndex].Size, file.Size, allowRounded))
                                candidates.Add((groupIndex, partIndex, file.Name));
                    }
                }
                // A shared size alone is insufficient to fan out across several variants.
                var compatibleGroups = candidates.GroupBy(item => item.Name, FileSystemPathIdentity.Comparer)
                    .Select(group => group.Select(item => item.Group).Distinct().Take(2).ToArray())
                    .Where(groups => groups.Length == 1).Select(groups => groups[0]).ToHashSet();
                foreach (var item in candidates)
                    if (compatibleGroups.Contains(item.Group) && !product.Groups[item.Group].Parts[item.Part].Resolved)
                        selection.Add((item.Group, item.Part));
            }
            return selection.OrderBy(item => item.Group).ThenBy(item => item.Part);

            static bool CompatiblePlatform(string name, GogInstallPlatform platform) =>
                Path.GetExtension(name).ToLowerInvariant() switch
                {
                    ".exe" or ".msi" => platform == GogInstallPlatform.Windows,
                    ".sh" or ".run" => platform == GogInstallPlatform.Linux,
                    _ => true
                };
        }

        private static bool HasPackageHint(Folder folder, string id) => folder.ImportStrongNames.Contains(id) ||
            folder.ImportMarkers.Contains(id) || folder.ImportReceipts.Contains(id);

        private bool HasProviderNameContext(Folder folder, GogArchiveProduct product) =>
            HasPackageHint(folder, product.Id) ||
            Ancestors(folder).FirstOrDefault(candidate => candidate.ImportDirectoryHintExact) is { ImportDirectoryHints.Count: 1 } match &&
            match.ImportDirectoryHints.Contains(product.BaseProductId ?? product.Id);

        private static bool MatchesImportSize(long? advertised, long actual, bool allowRounded) =>
            advertised is > 0 && (advertised == actual || allowRounded && advertised % CatalogSizeUnit == 0 &&
                Math.Abs(advertised.Value - actual) < CatalogSizeUnit);

        private void ApplyImportMetadata()
        {
            if (_review is not { } state)
                return;
            _importCatalog = state.BuildCatalog();
            _unclearParents.Clear();
            _unclearParents.UnionWith(_importCatalog.UnclearParents);
            _products.Clear();
            foreach (var product in _importCatalog.Products)
                _products.Add(product.Id, product);

            foreach (var folder in _folders.Values)
            {
                folder.ImportDirectoryHints.Clear();
                folder.ImportDirectoryHintExact = false;
                folder.ImportNameHints.Clear();
                folder.ImportExactNames.Clear();
                folder.ImportStrongNames.Clear();
                folder.ImportUnmatchedInstallerTitles.Clear();
                folder.ImportFileHints.Clear();
                folder.Candidates.Clear();
            }
            IndexImportHints();

            var byName = _folders.Values.SelectMany(folder => folder.Files.Keys.Select(name => (name, folder)))
                .ToLookup(item => item.name, item => item.folder, FileSystemPathIdentity.Comparer);
            foreach (var (id, metadata) in state.Products.Where(item => _products.ContainsKey(item.Key) &&
                !item.Value.Missing && GogArchiveImportCheckpoint.IsFresh(item.Value.FetchedAt)))
                foreach (var group in metadata.Groups)
                {
                    var parts = group.Parts.Where(part => part.Name != null)
                        .Select(part => new GogArchiveFileMetadata(part.Id, part.Name, part.Size, null)).ToArray();
                    var candidate = new GogArchiveVariant(group.Platform, group.Language, group.Id, group.Version, parts);
                    foreach (var folder in parts.SelectMany(part => byName[part.Name!]).Distinct())
                        if (!IsIgnoredImport(folder.RelativePath, parts.Select(part => part.Name!)) &&
                            parts.Any(part => folder.Files.TryGetValue(part.Name!, out var file) &&
                            MatchesImportSize(part.Size, file.Size, HasProviderNameContext(folder, _products[id]))))
                            folder.Candidates.Add((_products[id], candidate, false));
                }
        }

        private void PublishImportProgress()
        {
            if (_lastCheckpoint.Elapsed >= TimeSpan.FromSeconds(1) && _review != null &&
                ReferenceEquals(_reviewAccount, auth.CatalogAccountGeneration))
            {
                _review.Save(_reviewFile);
                _lastCheckpoint.Restart();
            }
        }

        private void SaveImportResults(IReadOnlyList<GogArchiveImportRow> rows, GogArchiveImportAction work,
            GogAuthService.CatalogSession? session)
        {
            if (_review == null || session == null || !auth.IsSameCatalogAccount(session))
                return;
            _review.Rows = rows.ToArray();
            if (!_review.Paused && work != GogArchiveImportAction.Preview &&
                !rows.Any(IsOpen))
                GogArchiveImportCheckpoint.Delete(_reviewFile);
            else
                _review.Save(_reviewFile);
        }
    }
}
