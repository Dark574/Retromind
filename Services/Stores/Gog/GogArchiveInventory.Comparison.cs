using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.Stores.Gog.Auth;

namespace Retromind.Services.Stores.Gog;

public sealed partial class GogArchiveInventory
{
    private readonly SemaphoreSlim _comparisonGate = new(1, 1);
    private DateTimeOffset? _archiveRetryAt;

    internal object ComparisonAccountGeneration => auth.CatalogAccountGeneration;
    internal event Action? OffersRecorded;

    internal event Action<GogObservedOffer> OfferObserved
    {
        add => installer.OfferObserved += value;
        remove => installer.OfferObserved -= value;
    }

    internal string? ArchiveAccount(object generation) => installer.ArchiveAccount(generation);

    internal event Action CatalogAccountChanged
    {
        add => auth.CatalogAccountChanged += value;
        remove => auth.CatalogAccountChanged -= value;
    }

    internal Task<GogArchiveComparison> CompareArchiveAsync(GogArchiveManifestStore store, DownloadSettings settings,
        GogArchiveOverview overview, string? extraProductId = null, IProgress<GogArchiveComparisonProgress>? progress = null,
        CancellationToken ct = default, bool onlySelected = false, IReadOnlyList<GogArchiveProduct>? knownCatalog = null,
        bool includeCurrentDownload = false, IReadOnlySet<string>? updateScope = null,
        Func<GogArchiveComparison, Task>? productCompared = null,
        (GogInstallPlatform Platform, string Language)? selectedFamily = null)
    {
        var account = auth.CatalogAccountIdentity;
        return Task.Run(RunAsync, ct);

        async Task<GogArchiveComparison> RunAsync()
        {
            await _comparisonGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var basis = new GogArchiveOfferBasis(overview);
                var comparison = new ComparisonRun(auth, library, installer, overview, account, progress, ct);
                var recorded = new HashSet<string>(StringComparer.Ordinal);
                void RecordOffers(GogArchiveCheckBinding binding, string id, IEnumerable<GogArchiveVariantComparison> rows)
                {
                    var target = GogArchiveTarget.Capture(settings);
                    var observations = basis.Create(rows, DateTimeOffset.UtcNow).ToArray();
                    CheckStore!.RecordCleanupOffers(target, binding, observations, overview.Receipts);
                    CheckStore.RecordOffers(target, binding, id, observations);
                }
                void SaveUnrecorded(GogArchiveComparison partial, IEnumerable<GogArchiveVariantComparison> rows)
                {
                    if (CheckStore != null && overview.CheckBinding is { } binding && ArchiveAccount(partial.AccountGeneration) is { } id)
                        RecordOffers(binding, id, rows.Where(row => !recorded.Contains(row.ProductId)));
                }
                async Task ProductCompared(GogArchiveComparison product)
                {
                    if (CheckStore != null && overview.CheckBinding is { } binding && ArchiveAccount(product.AccountGeneration) is { } id)
                        RecordOffers(binding, id, product.Variants);
                    recorded.UnionWith(product.Variants.Select(row => row.ProductId));
                    if (productCompared != null) await productCompared(product).ConfigureAwait(false);
                }
                if (!overview.CanCompare || !store.IsCurrentOverview(settings, overview, ct))
                    return comparison.Finish(GogArchiveComparisonStatus.ArchiveChanged);
                if (_archiveRetryAt is { } retry && retry > DateTimeOffset.UtcNow)
                    return comparison.Finish(GogArchiveComparisonStatus.RateLimited, retry,
                        problem: new(GogArchiveCheckIssue.RateLimited));
                GogArchiveComparison result;
                try { result = await comparison.RunAsync(extraProductId, onlySelected, knownCatalog, includeCurrentDownload, updateScope,
                    productCompared != null ? ProductCompared : null, selectedFamily).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    if (productCompared != null)
                        SaveUnrecorded(comparison.Finish(GogArchiveComparisonStatus.Partial), comparison.Results);
                    throw;
                }
                catch (GogArchiveRateLimit limited)
                {
                    _archiveRetryAt = limited.RetryAt;
                    result = comparison.Finish(GogArchiveComparisonStatus.RateLimited, limited.RetryAt,
                        problem: comparison.DescribeFailure(limited));
                }
                catch (ComparisonAccountChangedException)
                {
                    return comparison.Finish(GogArchiveComparisonStatus.AccountChanged);
                }
                catch (Exception ex) when (IsComparisonMetadataError(ex, ct))
                {
                    result = comparison.Finish(IsAccessDenied(ex)
                        ? GogArchiveComparisonStatus.AccessDenied : GogArchiveComparisonStatus.Unavailable,
                        problem: comparison.DescribeFailure(ex));
                }
                ct.ThrowIfCancellationRequested();
                if (productCompared != null && result.ObservedVariants is { Count: > 0 } observed)
                {
                    // Report the interrupted product once, along with any completed variants.
                    // A catalogue-wide failure with no attempted product has no product result.
                    foreach (var group in observed.Where(row => !recorded.Contains(row.ProductId)).GroupBy(row => row.ProductId))
                        await ProductCompared(result with { Variants = group.ToArray() }).ConfigureAwait(false);
                }
                if (productCompared == null && !store.IsCurrentOverview(settings, overview, ct))
                    return comparison.Finish(GogArchiveComparisonStatus.ArchiveChanged);
                if (productCompared == null && CheckStore != null && overview.CheckBinding is { } binding &&
                    ArchiveAccount(result.AccountGeneration) is { } accountId)
                {
                    RecordOffers(binding, accountId, result.ObservedVariants ?? result.Variants);
                    OffersRecorded?.Invoke();
                }
                return ReferenceEquals(result.AccountGeneration, auth.CatalogAccountGeneration)
                    ? result : comparison.Finish(GogArchiveComparisonStatus.AccountChanged);
            }
            finally { _comparisonGate.Release(); }
        }
    }

    private static bool IsAccessDenied(Exception error) => error is HttpRequestException
        { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };

    private static bool IsComparisonMetadataError(Exception error, CancellationToken ct) => !ct.IsCancellationRequested &&
        error is HttpRequestException or JsonException or IOException or InvalidDataException or InvalidOperationException or TimeoutException or OperationCanceledException;

    private sealed class ComparisonAccountChangedException : Exception;

    private sealed class ComparisonRun(GogAuthService auth, GogLibraryService library, GogInstallService installer,
        GogArchiveOverview overview, (object Generation, bool HasToken) account,
        IProgress<GogArchiveComparisonProgress>? progress, CancellationToken ct)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Dictionary<string, GogInstallService.ArchiveProductMetadata?> _products = new(StringComparer.Ordinal);
        private readonly Dictionary<string, GogArchiveCheckProblem> _productProblems = new(StringComparer.Ordinal);
        private readonly Dictionary<string, GogArchiveFileMetadata> _parts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, GogArchiveChecksumResult> _checksums = new(StringComparer.Ordinal);
        private readonly List<GogArchiveVariantComparison> _results = [];
        private int _libraryRequests, _ownershipRequests, _productRequests, _downlinks, _checksumRequests;
        private int _processed, _total;
        private string? _currentProductTitle;
        private string? _currentProductId;
        private (GogInstallPlatform Platform, string Language)? _currentVariant;
        private GogArchiveApiEndpoint? _currentEndpoint;
        private long _lastReport;
        private bool _partial;
        private object _generation = account.Generation;

        internal async Task<GogArchiveComparison> RunAsync(string? extraProductId, bool onlySelected,
            IReadOnlyList<GogArchiveProduct>? knownCatalog, bool includeCurrentDownload, IReadOnlySet<string>? updateScope,
            Func<GogArchiveComparison, Task>? productCompared, (GogInstallPlatform Platform, string Language)? selectedFamily)
        {
            CheckAccount();
            if (await auth.GetCatalogSessionAsync(ct).ConfigureAwait(false) is not { } session)
                return Finish(GogArchiveComparisonStatus.SignInRequired, problem: new(GogArchiveCheckIssue.SignInRequired));
            if (!account.HasToken)
                _generation = session.Generation; // A saved login may establish the first session in this process.
            CheckAccount();

            Dictionary<string, string> titles;
            HashSet<string> owned;
            if (onlySelected && knownCatalog != null)
            {
                titles = knownCatalog.Where(product => product.HasKnownTitle)
                    .ToDictionary(product => product.Id, product => product.Title, StringComparer.Ordinal);
                owned = knownCatalog.Select(product => product.Id).ToHashSet(StringComparer.Ordinal);
            }
            else
            {
                _currentEndpoint = GogArchiveApiEndpoint.Library;
                var games = await library.GetOwnedGamesAsync(session, ct, () => { _libraryRequests++; Report(); }, refresh: true)
                    .ConfigureAwait(false);
                var token = await TokenAsync().ConfigureAwait(false);
                _ownershipRequests++;
                _currentEndpoint = GogArchiveApiEndpoint.Ownership;
                Report();
                owned = await installer.ReadOwnedProductIdsAsync(token, ct,
                    requireOwnedList: true, metadataOnly: true).ConfigureAwait(false);
                titles = games.Where(game => GogInstallService.IsArchiveProductId(game.StoreGameId))
                    .ToDictionary(game => game.StoreGameId, game => game.Title, StringComparer.Ordinal);
                owned.UnionWith(titles.Keys);
            }

            var assigned = overview.Manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
            var inspected = onlySelected ? new HashSet<string>(StringComparer.Ordinal) : assigned.Keys.ToHashSet(StringComparer.Ordinal);
            if (extraProductId != null && owned.Contains(extraProductId))
                inspected.Add(extraProductId);
            if (updateScope != null) inspected.IntersectWith(updateScope);
            var publishing = overview.Issues.Where(issue => issue.Pending != null)
                .Select(issue => issue.Pending!.Assignment.ProductId).ToHashSet(StringComparer.Ordinal);
            _total = inspected.Count;
            Report(force: true);

            var known = (knownCatalog ?? []).ToDictionary(product => product.Id, StringComparer.Ordinal);
            var parentIds = onlySelected ? inspected.Select(id => known.GetValueOrDefault(id)?.BaseProductId ??
                assigned.GetValueOrDefault(id)?.BaseProductId) : assigned.Values.Select(entry => entry.BaseProductId);
            foreach (var id in (productCompared == null ? inspected.Concat(parentIds.OfType<string>()) : Array.Empty<string>())
                .Distinct(StringComparer.Ordinal).Where(id => owned.Contains(id) && !publishing.Contains(id)).Order(StringComparer.Ordinal))
                if (await ProductAsync(id, TitleFor(id)).ConfigureAwait(false) is { } data && !string.IsNullOrWhiteSpace(data.Title))
                    titles[id] = data.Title;

            foreach (var parent in _products.Values.Where(data => data?.BaseProductId != null)
                .Select(data => data!.BaseProductId!).Where(owned.Contains).Distinct(StringComparer.Ordinal).ToArray())
                if (await ProductAsync(parent, TitleFor(parent)).ConfigureAwait(false) is { } data && !string.IsNullOrWhiteSpace(data.Title))
                    titles[parent] = data.Title;

            if (onlySelected && extraProductId != null && _products.GetValueOrDefault(extraProductId) is { } selected)
            {
                if (selectedFamily != null)
                {
                    inspected.UnionWith(selected.DlcIds.Where(owned.Contains));
                    _total = inspected.Count;
                }
                foreach (var child in selected.DlcIds.Where(owned.Contains).Order(StringComparer.Ordinal))
                {
                    if (selected.DlcTitles?.GetValueOrDefault(child) is { } title &&
                        GogArchiveProduct.IsKnownTitle(child, title))
                        titles[child] = title;
                    if ((selectedFamily != null || !titles.ContainsKey(child)) && !publishing.Contains(child) &&
                        await ProductAsync(child, TitleFor(child)).ConfigureAwait(false) is { } detail)
                        titles[child] = detail.Title;
                }
            }

            var parents = _products.Where(entry => entry.Value != null)
                .SelectMany(entry => entry.Value!.DlcIds.Select(child => (Child: child, Parent: entry.Key))
                    .Concat(entry.Value.BaseProductId is { } parent ? [(entry.Key, parent)] : []))
                .ToLookup(pair => pair.Child, pair => pair.Parent, StringComparer.Ordinal);
            var receipts = overview.Receipts.ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);

            foreach (var id in inspected.Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var start = _results.Count;
                _currentProductId = id;
                _currentProductTitle = TitleFor(id);
                Report();
                var assignment = assigned.GetValueOrDefault(id);
                var history = receipts[id].ToArray();
                var missingBasis = productCompared != null && !history.Any(receipt =>
                    receipt.Evidence == GogArchiveReceiptEvidence.Provider && !receipt.HasRemoval);
                if (productCompared != null && owned.Contains(id) && !publishing.Contains(id) && !missingBasis)
                {
                    try
                    {
                        if (assignment?.BaseProductId is { } family && owned.Contains(family) && !publishing.Contains(family))
                            await ProductAsync(family, TitleFor(family)).ConfigureAwait(false);
                        await ProductAsync(id, TitleFor(id)).ConfigureAwait(false);
                    }
                    finally
                    {
                        _currentProductId = id;
                        _currentProductTitle = TitleFor(id);
                    }
                }
                var candidates = productCompared == null ? parents[id].Distinct(StringComparer.Ordinal).ToArray() :
                    new[] { _products.GetValueOrDefault(id)?.BaseProductId,
                        assignment?.BaseProductId is { } declared && _products.GetValueOrDefault(declared)?.DlcIds.Contains(id) == true ? declared : null }
                        .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
                if (publishing.Contains(id))
                {
                    _partial = true;
                    ReportWithoutOffer(id, history, GogArchiveUpdateStatus.Unverifiable, new(GogArchiveCheckIssue.PublicationPending));
                }
                else if (missingBasis)
                    ReportWithoutOffer(id, history, GogArchiveUpdateStatus.NoInstallerProven, new(GogArchiveCheckIssue.MissingReceipt));
                else if (!owned.Contains(id))
                    ReportWithoutOffer(id, history, GogArchiveUpdateStatus.NotInAccount, new(GogArchiveCheckIssue.NotOwned));
                else if (_products.GetValueOrDefault(id) is not { } metadata || !metadata.HasInstallerList)
                {
                    _partial = true;
                    ReportWithoutOffer(id, history, GogArchiveUpdateStatus.Unverifiable,
                        _productProblems.GetValueOrDefault(id) ?? new(GogArchiveCheckIssue.IncompleteMetadata, GogArchiveApiEndpoint.Product));
                }
                else if (candidates.Length > 1 || assignment != null && candidates.Length == 1 &&
                    assignment.BaseProductId != candidates[0])
                    ReportWithoutOffer(id, history, GogArchiveUpdateStatus.MetadataError,
                        new(GogArchiveCheckIssue.UnconfirmedRelationship, GogArchiveApiEndpoint.Product));
                else if (assignment?.BaseProductId != null && candidates.Length == 0)
                    ReportWithoutOffer(id, history, GogArchiveUpdateStatus.Unverifiable,
                        _productProblems.GetValueOrDefault(assignment.BaseProductId) ?? new(GogArchiveCheckIssue.UnconfirmedRelationship));
                else
                    await CompareProductAsync(id, assignment, candidates.SingleOrDefault(), metadata, history,
                        extraProductId == id || selectedFamily != null, includeCurrentDownload, archivedOnly: productCompared != null,
                        selectedFamily).ConfigureAwait(false);
                _partial |= _results.Skip(start).Any(row => row.Problem?.IsFailure == true);
                _processed++;
                _currentProductId = null;
                _currentVariant = null;
                _currentEndpoint = null;
                if (productCompared != null)
                {
                    var parent = candidates.Length == 1 ? candidates[0] : assignment?.BaseProductId;
                    GogArchiveProduct[] productsForResult = parent == null ? [new(id, TitleFor(id), null)] :
                        [new(id, TitleFor(id), parent), new(parent, TitleFor(parent), null)];
                    await productCompared(Finish(GogArchiveComparisonStatus.Complete, products: productsForResult,
                        variants: _results.Skip(start).ToArray())).ConfigureAwait(false);
                }
            }

            var products = owned.Select(id => new GogArchiveProduct(id, titles.GetValueOrDefault(id) ?? $"GOG {id}",
                parents[id].Distinct(StringComparer.Ordinal).Take(2).ToArray() switch
                {
                    [var parent] => parent,
                    [] => known.GetValueOrDefault(id)?.BaseProductId,
                    _ => null
                })).ToArray();
            _currentProductTitle = null;
            return Finish(_partial ? GogArchiveComparisonStatus.Partial : GogArchiveComparisonStatus.Complete,
                products: products, variants: _results.ToArray());

            string TitleFor(string id) => titles.GetValueOrDefault(id) ?? assigned.GetValueOrDefault(id)?.ProductTitle ?? $"GOG {id}";
        }

        private async Task CompareProductAsync(string id, GogArchiveAssignment? assignment, string? parent,
            GogInstallService.ArchiveProductMetadata data, IReadOnlyList<GogArchivePackageReceipt> receipts,
            bool explicitOffer, bool includeCurrentDownload, bool archivedOnly,
            (GogInstallPlatform Platform, string Language)? selectedFamily)
        {
            var exact = receipts.Where(receipt => receipt.Evidence == GogArchiveReceiptEvidence.Provider &&
                !receipt.HasRemoval).ToLookup(
                receipt => (receipt.Platform, Language: receipt.Language!));
            var current = data.Groups.Where(group => group.Language.Length > 0).ToLookup(group => (group.Platform, group.Language));
            var historicalPlatforms = receipts.Where(receipt => receipt.Evidence == GogArchiveReceiptEvidence.Historical)
                .Select(receipt => receipt.Platform).ToHashSet();
            var keys = exact.Select(group => group.Key).Concat(current.Select(group => group.Key)
                .Where(key => explicitOffer || !exact.Any() || historicalPlatforms.Contains(key.Platform))).Distinct().ToArray();
            if (selectedFamily is { } requested)
            {
                var language = current.Contains((requested.Platform, requested.Language)) ? requested.Language : "neutral";
                keys = keys.Where(key => key.Platform == requested.Platform && key.Language == language).ToArray();
            }
            if (archivedOnly)
                keys = keys.Where(key => receipts.Any(receipt => !receipt.HasRemoval &&
                    receipt.Platform == key.Platform && receipt.Language == key.Language)).ToArray();
            if (keys.Length == 0)
            {
                _results.Add(new(id, null, null, data.HasCompleteVariantList
                    ? GogArchiveUpdateStatus.NotOffered : GogArchiveUpdateStatus.Unverifiable)
                    { Problem = new(data.HasCompleteVariantList ? GogArchiveCheckIssue.NoMatchingOffer :
                        GogArchiveCheckIssue.IncompleteMetadata, GogArchiveApiEndpoint.Product) });
                return;
            }

            foreach (var key in keys)
            {
                _currentVariant = key;
                var prior = exact[key].ToArray();
                var groups = current[key].ToArray();
                if (groups.Length != 1)
                {
                    _results.Add(new(id, key.Platform, key.Language, groups.Length > 1 ? GogArchiveUpdateStatus.Ambiguous :
                        data.HasCompleteVariantList ? GogArchiveUpdateStatus.NotOffered : GogArchiveUpdateStatus.Unverifiable)
                        { Problem = new(groups.Length > 1 ? GogArchiveCheckIssue.AmbiguousVariant : data.HasCompleteVariantList ?
                            GogArchiveCheckIssue.NoMatchingOffer : GogArchiveCheckIssue.IncompleteMetadata, GogArchiveApiEndpoint.Product) });
                    continue;
                }

                var group = groups[0];
                // A missing language on a competing group cannot be treated as a different language.
                if (!group.HasConsistentFileList || data.HasUnknownPlatform || !data.HasCompleteVariantList &&
                    data.Groups.Any(candidate => candidate.Platform == group.Platform && candidate.Language.Length == 0))
                {
                    _results.Add(new(id, key.Platform, key.Language, GogArchiveUpdateStatus.Unverifiable, group.Version)
                    { Problem = group.FileListProblem ?? new(GogArchiveCheckIssue.IncompleteMetadata, GogArchiveApiEndpoint.Product) });
                    continue;
                }

                await installer.UpdateOfferGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var fileList = GogInstallService.UpdateFileListKey(group.Parts);
                    var cached = fileList != null && !string.IsNullOrEmpty(group.Id) &&
                        installer.FindUpdateOffer(id, key.Platform, key.Language, group.Id, group.Version, recent: true, fromArchive: false)
                            is { } known && known.FileList == fileList ? known : null;
                    var parts = new List<GogArchiveFileMetadata>(group.Parts.Length);
                    if (cached != null)
                        parts.AddRange(cached.Offer.Files.Select(part => new GogArchiveFileMetadata(null, part.Name, part.Size, part.Md5)));
                    else
                        foreach (var part in group.Parts)
                            parts.Add(await PartAsync(part).ConfigureAwait(false));
                    var historical = receipts.Where(receipt => receipt.Evidence == GogArchiveReceiptEvidence.Historical &&
                        receipt.Platform == group.Platform).Select(receipt => receipt.GenerationId);
                    var result = CompareParts(id, assignment, parent, group, prior, parts, historical, includeCurrentDownload,
                        includeCurrentDownload && selectedFamily == null);
                    if (result.ObservedOffer is { } offer)
                    {
                        var at = cached?.CheckedAt ?? DateTimeOffset.UtcNow;
                        result = result with { CheckedAt = at };
                        if (cached == null)
                            installer.PublishUpdateOffer(new(_generation, new(id, data.Title, parent), offer, at, FromArchive: true,
                                UnambiguousLanguageOffer: data.HasCompleteVariantList,
                                OnlyPlatformOffer: data.HasCompleteVariantList && data.Groups.Count(candidate => candidate.Platform == group.Platform) == 1,
                                FileList: fileList));
                    }
                    _results.Add(result);
                }
                finally { installer.UpdateOfferGate.Release(); }
            }
            _currentVariant = null;
        }

        private GogArchiveVariantComparison CompareParts(string id, GogArchiveAssignment? assignment, string? parent,
            GogInstallService.ArchiveGroup group, GogArchivePackageReceipt[] prior, List<GogArchiveFileMetadata> parts,
            IEnumerable<string> historical, bool includeCurrentDownload, bool includeRestrictedDownload)
        {
            GogArchiveVariantComparison Result(GogArchiveUpdateStatus status, GogArchiveUpdatePlan? plan = null) =>
                new(id, group.Platform, group.Language, status, group.Version, plan);

            var namesComplete = parts.All(part => part.Name != null) &&
                parts.Select(part => part.Name).Distinct(StringComparer.Ordinal).Count() == parts.Count;
            var complete = namesComplete && parts.All(part => part.Size is > 0 && IsMd5(part.Md5));
            if (!complete)
            {
                var changed = prior.Length > 0 && prior.All(receipt => NamesOrDigestDiffer(receipt, parts, namesComplete));
                GogArchiveUpdatePlan? restricted = null;
                if (includeRestrictedDownload && namesComplete && !string.IsNullOrEmpty(group.Id) &&
                    parts.Zip(group.Parts).All(pair => pair.First is { Size: > 0 } && IsMd5(pair.First.Md5) ||
                        pair.First.Md5 == null && pair.First.Problem?.AllowsRestrictedDownload == true && (pair.First.Size ?? pair.Second.Size) is > 0))
                {
                    var offer = new GogArchiveOffer(group.Platform, group.Language, group.Id, group.Version,
                        parts.Zip(group.Parts).Select(pair => new GogArchiveOfferPart(pair.First.Name!,
                            pair.First.Size ?? pair.Second.Size!.Value, pair.First.Md5?.ToUpperInvariant()))
                            .OrderBy(part => part.Name, StringComparer.Ordinal).ToImmutableArray());
                    restricted = new(overview.Manifest.ArchiveId!, id, parent, assignment?.RelativePath, offer, [],
                        GogArchivePlanKind.RestrictedArchiveOffer);
                }
                return Result(changed ? GogArchiveUpdateStatus.PossibleChange : GogArchiveUpdateStatus.Unverifiable, restricted) with
                { Problem = parts.Select(part => part.Problem).FirstOrDefault(problem => problem != null) ??
                    new(GogArchiveCheckIssue.IncompleteMetadata, GogArchiveApiEndpoint.Checksum) };
            }

            if (prior.Where(receipt => Matches(receipt, parts)).OrderByDescending(receipt => receipt.VerifiedUtc)
                    .FirstOrDefault() is { } matching)
                return Result(GogArchiveUpdateStatus.Current, includeCurrentDownload
                    ? new(overview.Manifest.ArchiveId!, id, parent, assignment?.RelativePath,
                        BuildOffer(), [], GogArchivePlanKind.ArchiveCurrentOffer) : null)
                    with { ObservedOffer = BuildOffer(), MatchingGeneration = matching.GenerationId };

            // Group IDs can change with an offer. One historical lineage is safe to compare to one current group.
            // Multiple observed IDs require the current ID or a complete byte match to anchor the lineage.
            if (prior.Select(receipt => receipt.GroupId).OfType<string>().Distinct(StringComparer.Ordinal).Take(2).Count() > 1)
            {
                prior = prior.Where(receipt => receipt.GroupId == group.Id && group.Id != null).ToArray();
                if (prior.Length == 0)
                    return Result(GogArchiveUpdateStatus.Ambiguous) with { Problem = new(GogArchiveCheckIssue.AmbiguousVariant) };
            }

            var conflictingSize = (from receipt in prior
                from part in parts
                from file in receipt.Files
                where file.RelativePath == part.Name && SameDigest(file.ProviderMd5, part.Md5) && file.Size != part.Size
                select new { Expected = file.Size, Observed = part.Size }).FirstOrDefault();
            if (conflictingSize != null)
                return Result(GogArchiveUpdateStatus.Unverifiable) with
                {
                    Problem = new(GogArchiveCheckIssue.ConflictingEvidence, GogArchiveApiEndpoint.Checksum,
                        Field: GogArchiveCheckField.TotalSize, ExpectedBytes: conflictingSize.Expected, ObservedBytes: conflictingSize.Observed)
                };

            var plan = new GogArchiveUpdatePlan(overview.Manifest.ArchiveId!, id, parent, assignment?.RelativePath,
                BuildOffer(), (prior.Length == 0 ? historical : prior.Select(receipt => receipt.GenerationId)).ToImmutableArray(), prior.Length == 0
                    ? GogArchivePlanKind.ArchiveCurrentOffer : GogArchivePlanKind.ReplaceDifferentPackage,
                prior is [var predecessor] ? GogArchivePredecessor.From(predecessor) : null);
            return Result(prior.Length == 0 ? GogArchiveUpdateStatus.OfferWithoutReceipt : GogArchiveUpdateStatus.UpdateAvailable, plan)
                with { ObservedOffer = plan.Offer, Problem = prior.Length == 0 ? new(GogArchiveCheckIssue.MissingReceipt) : null };

            GogArchiveOffer BuildOffer() => new(group.Platform, group.Language, group.Id, group.Version,
                parts.Select(part => new GogArchiveOfferPart(part.Name!, part.Size!.Value, part.Md5!.ToUpperInvariant()))
                    .OrderBy(part => part.Name, StringComparer.Ordinal).ToImmutableArray());
        }

        private static bool Matches(GogArchivePackageReceipt receipt, List<GogArchiveFileMetadata> parts) =>
            receipt.Files.Length == parts.Count && parts.All(part => receipt.Files.Any(file =>
                file.RelativePath == part.Name && file.Size == part.Size && SameDigest(file.ProviderMd5, part.Md5)));

        private static bool NamesOrDigestDiffer(GogArchivePackageReceipt receipt, List<GogArchiveFileMetadata> parts,
            bool namesComplete) => namesComplete && (receipt.Files.Length != parts.Count ||
                parts.Any(part => receipt.Files.All(file => file.RelativePath != part.Name))) ||
            parts.Any(part => IsMd5(part.Md5) && receipt.Files.Any(file => file.RelativePath == part.Name &&
                !SameDigest(file.ProviderMd5, part.Md5)));

        private static bool IsMd5(string? value) => value is { Length: 32 } && value.All(Uri.IsHexDigit);
        private static bool SameDigest(string? first, string? second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

        private void ReportWithoutOffer(string id, GogArchivePackageReceipt[] receipts, GogArchiveUpdateStatus status, GogArchiveCheckProblem problem)
        {
            var variants = receipts.Where(receipt => receipt.Evidence == GogArchiveReceiptEvidence.Provider)
                .Select(receipt => ((GogInstallPlatform?)receipt.Platform, receipt.Language)).Distinct().ToArray();
            foreach (var (platform, language) in variants.Length == 0 ? [(null, null)] : variants)
                _results.Add(new(id, platform, language, status) { Problem = problem });
        }

        private async Task<GogInstallService.ArchiveProductMetadata?> ProductAsync(string id, string title)
        {
            if (_products.TryGetValue(id, out var cached))
                return cached;
            GogInstallService.ArchiveProductMetadata? result = null;
            try
            {
                _currentEndpoint = GogArchiveApiEndpoint.Product;
                var token = await TokenAsync().ConfigureAwait(false);
                var firstProduct = _productRequests == 0;
                _currentProductId = id;
                _currentProductTitle = title;
                _productRequests++;
                Report(force: firstProduct);
                result = await installer.ReadArchiveProductAsync(id, token, ct, metadataOnly: true).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsComparisonMetadataError(ex, ct) && !IsAccessDenied(ex) && ex is not GogArchiveRateLimit)
            { _partial = true; _productProblems[id] = DescribeFailure(ex); }
            _products.Add(id, result);
            _currentProductId = null;
            return result;
        }

        private async Task<GogArchiveFileMetadata> PartAsync(GogInstallService.ArchivePart part)
        {
            if (part.Downlink is not { Length: > 0 } key)
                return new(null, null, null, null) { Problem = new(GogArchiveCheckIssue.MissingInstallerLink, GogArchiveApiEndpoint.Downlink) };
            if (!_parts.TryGetValue(key, out var result))
            {
                try
                {
                    _currentEndpoint = GogArchiveApiEndpoint.Downlink;
                    result = await installer.ReadComparisonPartAsync(part, await TokenAsync().ConfigureAwait(false), _checksums,
                        () => { _downlinks++; Report(); }, () => { _currentEndpoint = GogArchiveApiEndpoint.Checksum; _checksumRequests++; Report(); }, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsComparisonMetadataError(ex, ct) && !IsAccessDenied(ex) && ex is not GogArchiveRateLimit)
                {
                    _partial = true;
                    result = new(null, null, null, null) { Problem = DescribeFailure(ex) };
                }
                _parts.Add(key, result);
            }
            return result;
        }

        private async Task<GogAuthService.CatalogSession?> SessionAsync()
        {
            CheckAccount();
            var session = await auth.GetCatalogSessionAsync(ct).ConfigureAwait(false);
            CheckAccount();
            return session;
        }

        private void CheckAccount()
        {
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_generation, auth.CatalogAccountGeneration))
                throw new ComparisonAccountChangedException();
        }

        private async Task<string> TokenAsync() => (await SessionAsync().ConfigureAwait(false))?.AccessToken ??
            throw new HttpRequestException("The GOG catalog session expired.", null, HttpStatusCode.Unauthorized);

        private void Report(bool force = false)
        {
            if (progress == null || !force && _clock.ElapsedMilliseconds - _lastReport < 120)
                return;
            _lastReport = _clock.ElapsedMilliseconds;
            progress.Report(new(_processed, _total, _libraryRequests + _ownershipRequests + _productRequests + _downlinks + _checksumRequests,
                _currentProductTitle));
        }

        internal IReadOnlyList<GogArchiveVariantComparison> Results => _results;
        internal GogArchiveCheckProblem DescribeFailure(Exception error) => GogArchiveCheckProblem.FromException(error, _currentEndpoint);

        internal GogArchiveComparison Finish(GogArchiveComparisonStatus status, DateTimeOffset? retry = null,
            IReadOnlyList<GogArchiveProduct>? products = null, IReadOnlyList<GogArchiveVariantComparison>? variants = null,
            GogArchiveCheckProblem? problem = null)
        {
            if (!ct.IsCancellationRequested)
                Report(force: true);
            GogArchiveVariantComparison[]? incomplete = null;
            if (status is GogArchiveComparisonStatus.RateLimited or GogArchiveComparisonStatus.Unavailable or
                GogArchiveComparisonStatus.AccessDenied)
            {
                if (_currentProductId is { } id && problem != null)
                {
                    // Attribute a failed product request to its existing variants, so their
                    // previous successful observations can be retained during the write.
                    if (_currentVariant is { } variant)
                        incomplete = [.. _results, new(id, variant.Platform, variant.Language, GogArchiveUpdateStatus.Unverifiable)
                            { Problem = problem }];
                    else
                    {
                        ReportWithoutOffer(id, overview.Receipts.Where(receipt => receipt.Assignment.ProductId == id).ToArray(),
                            GogArchiveUpdateStatus.Unverifiable, problem);
                        incomplete = _results.ToArray();
                    }
                }
                else incomplete = _results.ToArray();
            }
            return new GogArchiveComparison(status, _generation, products ?? [], variants ?? [],
                new(_libraryRequests, _ownershipRequests, _productRequests, _downlinks, _checksumRequests, _clock.Elapsed), retry)
            {
                ObservedVariants = incomplete,
                Problem = problem
            };
        }
    }
}
