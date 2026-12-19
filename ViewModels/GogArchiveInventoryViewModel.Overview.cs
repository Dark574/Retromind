using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private GogArchiveOverview? _overview;
    internal GogArchivePresence InstallerPresence => _cleanupPreview?.InstallerPresence ?? GogArchivePresence.Unavailable;
    private bool _archiveOverviewLoaded;
    private GogArchiveLocalCheck? _lastLocalCheck;
    private GogArchiveLocalCheck? _lastSuccessfulLocalCheck;
    private bool _localCheckInvalidated;
    private bool _localCheckStale;
    private HashSet<string> _historicallyCheckedProducts = [];
    private bool _showLocalArchive;
    private GogArchiveComparison? _lastComparison;
    private string _overviewStatus = string.Empty;
    private string _titleSearch = string.Empty;
    private OverviewFilter? _statusFilter, _localStatusFilter, _platformFilter, _languageFilter;
    private IReadOnlyList<OverviewProductRow> _overviewProducts = [], _visibleProducts = [];
    private ILookup<string, OverviewProductRow> _archiveFamilies = Enumerable.Empty<OverviewProductRow>().ToLookup(row => row.FamilyId);
    private IReadOnlyList<OverviewFilter> _languageOptions = [];
    private OverviewProductRow? _selectedOverviewProduct;
    private OverviewVariantRow? _selectedOverviewVariant;
    private OverviewGenerationRow? _selectedOverviewGeneration;
    private IReadOnlyList<OverviewGenerationRow> _selectedInstallerSets = [];

    public string OverviewStatus { get => _overviewStatus; private set => SetProperty(ref _overviewStatus, value); }
    public IReadOnlyList<OverviewProductRow> OverviewProducts { get => _visibleProducts; private set => SetProperty(ref _visibleProducts, value); }
    public IRelayCommand OpenLocalImport { get; }
    public bool ShowLocalArchive
    {
        get => _showLocalArchive;
        set => SetProperty(ref _showLocalArchive, value);
    }

    private GogArchiveLocalCheck? LatestLocalAttempt => _lastLocalCheck is { } report &&
        ConfirmedSelectionFor(Root) is { } settings && report.Target == GogArchiveTarget.Capture(settings) ? report : null;

    private GogArchiveLocalCheck? LocalArchive => _storedChecks.Local is { Historical: false, History.Observation: { } observed } stored &&
        _overview?.CanCompare == true && ConfirmedSelectionFor(Root) is { } selection
            ? new(GogArchiveTarget.Capture(selection), observed.Status, observed.CheckedAt, stored.Findings, observed.Products.Length)
            : !_localCheckStale && LatestLocalAttempt is { Status: GogArchiveLocalStatus.Complete or GogArchiveLocalStatus.Partial } report
                ? report : null;

    public bool HasLocalArchiveCheck => LatestLocalAttempt != null || _storedChecks.Local != null;
    public string LocalArchiveSummary => _localCheckStale
        ? GogArchiveStrings.Get("Manager.LocalStale", "Local check is out of date. Run it again.")
        : _storedChecks.Local?.Historical == true && LatestLocalAttempt?.Status != GogArchiveLocalStatus.Running
        ? GogArchiveStrings.Get("Manager.LocalHistorical", "Previous local check · current validity unconfirmed")
        : _storedChecks.Local?.HasStaleDirectories == true && LatestLocalAttempt?.Status != GogArchiveLocalStatus.Running
        ? GogArchiveStrings.Get("Manager.LocalPartlyStale", "Some local results are out of date.") :
        LatestLocalAttempt == null && _storedChecks.Local?.History is { Observation.RefreshedAt: not null, CompletedAt: null }
        ? GogArchiveStrings.Get("Manager.LocalScopedResults", "Local results for checked folders") :
        (LatestLocalAttempt?.Status ?? _storedChecks.Local?.History.Status) switch
        {
            GogArchiveLocalStatus.Complete => GogArchiveStrings.Get("Manager.LocalComplete", "Local archive check complete"),
            GogArchiveLocalStatus.Partial => GogArchiveStrings.Get("Manager.LocalPartial", "Local archive check partial"),
            { } status => GogArchiveStrings.DescribeLocalCheck(LatestLocalAttempt ??
                new(new(null, null), status, _storedChecks.Local!.History.AttemptedAt, [])),
            _ => _inventory.CheckStore == null
                ? GogArchiveStrings.Get("Manager.LocalNotChecked", "Local archive not yet checked")
                : GogArchiveStrings.Get("Manager.LocalNotStored", "No local result saved in this profile")
        };
    public string LocalArchiveDetails => LocalArchive is { } report ? GogArchiveStrings.DescribeLocalCheck(report) : LocalArchiveSummary;
    public string LastSuccessfulLocalCheck => _storedChecks.Local?.History.CompletedAt is { } stored
        ? Format("Manager.LastLocalCheck", "Last complete check {0:g}", stored.ToLocalTime())
        : _lastSuccessfulLocalCheck is { } report &&
        ConfirmedSelectionFor(Root) is { } settings && report.Target == GogArchiveTarget.Capture(settings) &&
        (_overview?.Manifest.DirectoryIdentity is not { } identity || report.Overview?.Manifest.DirectoryIdentity == identity)
            ? Format("Manager.LastLocalCheck", "Last complete check {0:g}", report.CheckedAt.ToLocalTime()) : string.Empty;
    public bool CanReviewUnassignedArchive => SelectedArchiveFinding?.Finding is { Kind: GogArchiveLocalFindingKind.InstallerCandidate };

    internal void SetLocalArchiveCheck(GogArchiveLocalCheck? report, bool show = false, GogArchiveLocalCheck? successful = null)
    {
        if (!ReferenceEquals(report, _lastLocalCheck))
            _localCheckInvalidated = false;
        _lastLocalCheck = report;
        if (successful != null || report?.Status == GogArchiveLocalStatus.Complete)
            _lastSuccessfulLocalCheck = successful ?? report;
        RefreshLocalArchiveCheck();
        RebuildLocalFindings();
        FilterOverview();
        if (show && HasLocalArchiveCheck)
        {
            SelectedArchiveTab = 0;
            ShowLocalArchive = true;
        }
    }

    private void RefreshLocalArchiveCheck()
    {
        _localPresentation.Clear();
        _historicallyCheckedProducts = _storedChecks.Local is { Historical: true, History.Observation: { } historical }
            ? historical.Products.ToHashSet(StringComparer.Ordinal) : [];
        _localCheckStale = _storedChecks.Local == null &&
            LatestLocalAttempt is { Status: GogArchiveLocalStatus.Complete or GogArchiveLocalStatus.Partial } report &&
            (_localCheckInvalidated || report.Overview is { } observed && _archiveOverviewLoaded &&
                (_overview == null || !observed.SameObservedMetadata(_overview)));
        OnPropertyChanged(nameof(HasLocalArchiveCheck));
        OnPropertyChanged(nameof(LocalArchiveSummary));
        OnPropertyChanged(nameof(LocalArchiveDetails));
        OnPropertyChanged(nameof(LocalCheckNotice));
        OnPropertyChanged(nameof(ArchiveSummary));
        OnPropertyChanged(nameof(LastSuccessfulLocalCheck));
        OnPropertyChanged(nameof(CanReviewUnassignedArchive));
        RunLocalArchiveCheck?.NotifyCanExecuteChanged();
    }

    private void InvalidateLocalArchiveCheck()
    {
        if (_inventory.CheckStore != null || LocalArchive == null)
            return;
        _localCheckInvalidated = true;
        RefreshLocalArchiveCheck();
        RebuildLocalFindings();
        FilterOverview();
    }

    public string TitleSearch
    {
        get => _titleSearch;
        set { if (SetProperty(ref _titleSearch, value ?? string.Empty)) FilterOverview(); }
    }

    public IReadOnlyList<OverviewFilter> OverviewStatusOptions { get; } =
        new[] { new OverviewFilter(null, GameArchiveStrings.Get("AllUpdates", "All update statuses")) }
        .Concat(Enum.GetValues<GogArchiveUpdateStatus>().Where(status => status is not
            (GogArchiveUpdateStatus.NoInstallerProven or GogArchiveUpdateStatus.NotRegistered))
            .Select(status => new OverviewFilter(status.ToString(), StatusName(status)))).ToArray();
    public IReadOnlyList<OverviewFilter> OverviewLocalOptions { get; } =
        [AllFilter("Manager.AnyLocal", "All local statuses"),
            new("Attention", GogArchiveStrings.Attention),
            new("Clear", GogArchiveStrings.Get("Manager.LocalClear", "No local findings")),
            new("Stale", GogArchiveStrings.Get("Manager.LocalResultStale", "Local result out of date")),
            new("Historical", GogArchiveStrings.Get("Manager.LocalHistorical", "Previous local check · current validity unconfirmed")),
            new("Unknown", GameArchiveStrings.Get("Unchecked", "Unchecked")),
            new("NotConnected", GameArchiveStrings.Get("NotConnected", "Not connected"))];
    public IReadOnlyList<OverviewFilter> OverviewPlatformOptions { get; } = new[] { AllFilter("AnyPlatform", "All platforms") }
        .Concat(Enum.GetValues<GogInstallPlatform>().Select(platform => new OverviewFilter(platform.ToString(), platform.ToString())))
        .ToArray();
    public IReadOnlyList<OverviewFilter> OverviewLanguageOptions
    {
        get => _languageOptions;
        private set => SetProperty(ref _languageOptions, value);
    }

    public OverviewFilter? StatusFilter
    {
        get => _statusFilter;
        set { if (SetProperty(ref _statusFilter, value)) FilterOverview(); }
    }
    public OverviewFilter? LocalStatusFilter
    {
        get => _localStatusFilter;
        set { if (SetProperty(ref _localStatusFilter, value)) FilterOverview(); }
    }
    public OverviewFilter? PlatformFilter
    {
        get => _platformFilter;
        set { if (SetProperty(ref _platformFilter, value)) FilterOverview(); }
    }
    public OverviewFilter? LanguageFilter
    {
        get => _languageFilter;
        set { if (SetProperty(ref _languageFilter, value)) FilterOverview(); }
    }

    public OverviewProductRow? SelectedOverviewProduct
    {
        get => _selectedOverviewProduct;
        set
        {
            var variant = SelectedOverviewVariant;
            var key = SelectedOverviewGeneration?.Key;
            if (!SetProperty(ref _selectedOverviewProduct, value))
                return;
            UpdateInstallerSets(key);
            SelectedOverviewVariant = value?.Variants.FirstOrDefault(v => variant != null &&
                v.Platform == variant.Platform && v.Language == variant.Language && MatchesVariantFilter(v)) ??
                value?.Variants.FirstOrDefault(MatchesVariantFilter) ?? value?.Variants.FirstOrDefault();
            SelectInstallerSet(key);
            RefreshLocalProduct();
        }
    }
    public OverviewVariantRow? SelectedOverviewVariant
    {
        get => _selectedOverviewVariant;
        set
        {
            if (SetProperty(ref _selectedOverviewVariant, value))
                SelectedOverviewGeneration = DefaultInstallerSet();
        }
    }
    public OverviewGenerationRow? SelectedOverviewGeneration
    {
        get => _selectedOverviewGeneration;
        set
        {
            if (!SetProperty(ref _selectedOverviewGeneration, value))
                return;
            CheckInstallerIntegrity.NotifyCanExecuteChanged();
            RefreshIntegrityPresentation();
            RefreshCleanupCommands();
            RefreshSelectedInstallerDisplay();
        }
    }

    public IReadOnlyList<OverviewGenerationRow> SelectedInstallerSets => _selectedInstallerSets;

    private void UpdateInstallerSets(string? key)
    {
        var sets = SelectedOverviewProduct?.InstallerSets.Where(MatchesInstallerSet).ToArray() ?? [];
        if (!_selectedInstallerSets.SequenceEqual(sets))
        {
            SetProperty(ref _selectedInstallerSets, sets, nameof(SelectedInstallerSets));
            OnPropertyChanged(nameof(HasInstallerSets));
        }
        SelectInstallerSet(key);
    }

    private bool MatchesInstallerSet(OverviewGenerationRow row) =>
        CleanupFilter?.Key == null || MatchesCleanupFilter(row) && MatchesInstallerPlatformAndLanguage(row);

    private static bool MatchesProductSearch(OverviewProductRow row, string search) =>
        search.Length == 0 || row.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
        row.Family.Contains(search, StringComparison.CurrentCultureIgnoreCase) || row.Id.Contains(search, StringComparison.Ordinal);

    private void SelectInstallerSet(string? key) =>
        SelectedOverviewGeneration = SelectedInstallerSets.FirstOrDefault(row => row.Key == key) ?? DefaultInstallerSet();

    private OverviewGenerationRow? DefaultInstallerSet() =>
        SelectedInstallerSets.FirstOrDefault(row => row.Receipt != null && row.Key == SelectedOverviewVariant?.PreferredGeneration)
        ?? SelectedInstallerSets.FirstOrDefault(row => row.Receipt is { } receipt &&
            receipt.Platform == SelectedOverviewVariant?.Platform && receipt.Language == SelectedOverviewVariant?.Language)
        ?? SelectedInstallerSets.FirstOrDefault();

    private static OverviewFilter AllFilter(string key, string fallback) => new(null, GogArchiveStrings.Get(key, fallback));

    private bool CanCheckArchive() => !_disposed && !IsTargetLocked && _overview?.CanCompare == true;

    private async Task ReadOverviewAsync(DownloadSettings? settings, string root, CancellationToken ct,
        GogArchiveOverview? observed = null, bool onlyIfIdle = false, ArchiveRemovalPlan? changed = null)
    {
        var preview = settings == null ? null : await _manifestStore.InventoryAsync(settings, ct, observed, _cleanupPreview, changed);
        var stored = await ReadStoredChecksAsync(settings, preview?.Overview, preview?.InstallerPresence ?? GogArchivePresence.Unavailable, ct);
        if (_disposed || root != Root || ct.IsCancellationRequested || settings != ConfirmedSelectionFor(root) ||
            onlyIfIdle && (IsTargetLocked || !IsArchiveHome))
            return;
        var manifest = preview?.Overview.Manifest ?? new GogArchiveManifestSnapshot(GogArchiveManifestStatus.Unconfirmed);
        if (_overview?.Manifest.ArchiveId != manifest.ArchiveId)
        {
            _lastComparison = null;
            _cleanupFeedback = null;
            _manualCleanupOutcome = null;
            _lastAutomaticCleanupFailure = null;
            _originalApprovals.Clear();
        }
        SetManifest(manifest, resetOverview: false);
        _cleanupPreview = preview;
        _removalIndex = preview == null ? null : Task.Run(() => new GogArchiveManifestStore.RemovalIndex(preview));
        if (manifest.Document?.Removal is { } interrupted)
            SetManualCleanupOutcome(Format("Delete.Pending", "Unfinished removal of {0} · {1}. Select this installer to continue.",
                interrupted.Receipt?.Assignment.ProductTitle ?? manifest.Assignments.FirstOrDefault(a => a.ProductId == interrupted.Product)?.ProductTitle ?? interrupted.Product,
                interrupted.Receipt?.VersionLabel ?? interrupted.Binding?.Installer.FileName,
                interrupted.Progress.Parts.Count(p => p.State == RemovalStep.Removed), interrupted.Progress.Parts.Length));
        if (_overview is { } previous && (preview == null || !previous.SameObservedMetadata(preview.Overview, includeDirectoryStamps: false)))
            _lastComparison = null;
        _overview = preview?.Overview;
        _storedChecks = stored;
        OnPropertyChanged(nameof(CleanupNotice));
        OnPropertyChanged(nameof(InstallerPresence));
        _archiveOverviewLoaded = true;
        OverviewStatus = _overview?.RequiresRecovery == true
            ? GogArchiveStrings.Get("Manager.PreviousArchiveStatus", "The manifest is missing. Existing package receipts were found.")
            : manifest.Status == GogArchiveManifestStatus.Ready ? string.Empty : Describe(manifest);
        RefreshLocalArchiveCheck();
        _localCheckInvalidated |= _localCheckStale;
        RebuildOverview();
        RefreshPackageCommands();
    }

    private async Task CheckArchiveProductAsync(string productId, CancellationToken ct)
    {
        if (!CanCheckArchive() || _overview is not { } overview || ConfirmedSelectionFor(Root) is not { } settings)
            return;
        var root = Root;
        var previousComparison = _lastComparison ?? CurrentArchiveUpdates;
        IsPackageBusy = true;
        OverviewStatus = GogArchiveStrings.Get("ComparisonStarting", "Loading GOG metadata…");
        var progress = new Progress<GogArchiveComparisonProgress>(value =>
        {
            if (!_disposed && root == Root && IsPackageBusy && !ct.IsCancellationRequested && ReferenceEquals(_overview, overview))
                OverviewStatus = Format("ComparisonProgress", "{0} / {1} products · {2} GOG requests",
                    value.ProductsCompared, value.ProductsToCompare, value.Requests);
        });
        try
        {
            var result = await _inventory.CompareArchiveAsync(_manifestStore, settings, overview, productId, progress, ct,
                onlySelected: true);
            if (_disposed || root != Root || !ReferenceEquals(_overview, overview))
                return;
            if (result.Status == GogArchiveComparisonStatus.ArchiveChanged || !Equals(settings, ConfirmedSelectionFor(root)))
            {
                await ReadOverviewAsync(ConfirmedSelectionFor(root), root, ct);
                if (!_disposed && root == Root)
                    OverviewStatus = ComparisonName(GogArchiveComparisonStatus.ArchiveChanged) + " · " + ManifestStatus;
                return;
            }
            ct.ThrowIfCancellationRequested();
            var sameAccount = ReferenceEquals(result.AccountGeneration, _inventory.ComparisonAccountGeneration);
            if (!sameAccount || !ReferenceEquals(previousComparison?.AccountGeneration, result.AccountGeneration))
                previousComparison = null;
            if (previousComparison != null)
            {
                result = result with
                {
                    Variants = previousComparison.Variants.Where(item => item.ProductId != productId)
                        .Concat(result.Variants).ToArray()
                };
            }
            _lastComparison = sameAccount && result.Status is GogArchiveComparisonStatus.Complete or GogArchiveComparisonStatus.Partial
                ? result : previousComparison;
            RebuildOverview();
            OverviewStatus = ComparisonName(sameAccount ? result.Status : GogArchiveComparisonStatus.AccountChanged);
            if (result.RetryAt is { } retry && sameAccount)
                OverviewStatus += " · " + Format("ComparisonRetryAfter", "Retry after {0:g}", retry.ToLocalTime());
            await ReloadStoredChecksAsync(settings, overview, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_disposed && root == Root)
            {
                RebuildOverview();
                OverviewStatus = GogArchiveStrings.Get("ComparisonCancelled", "Installer update check cancelled.");
            }
        }
        finally { IsPackageBusy = false; }
    }

    private void OnCatalogAccountChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed)
            return;
        InvalidateImportPreview();
        if (_knownUpdates is { } known &&
            !ReferenceEquals(known.Comparison.AccountGeneration, _inventory.ComparisonAccountGeneration))
            _knownUpdates = null;
        if (_lastComparison is { } result && !ReferenceEquals(result.AccountGeneration, _inventory.ComparisonAccountGeneration))
        {
            _lastComparison = null;
            OverviewStatus = ComparisonName(GogArchiveComparisonStatus.AccountChanged);
        }
        RebuildOverview();
        if (_overview is { } overview && ConfirmedSelectionFor(Root) is { } settings)
            _ = ReloadStoredChecksAsync(settings, overview, CancellationToken.None);
    });

    private void ResetOverview()
    {
        _overview = null;
        _storedChecks = StoredChecks.Empty;
        _cleanupPreview = null;
        _removalIndex = null;
        ResetRemoval();
        _cleanupFeedback = null;
        _manualCleanupOutcome = null;
        _originalApprovals.Clear();
        _lastAutomaticCleanupFailure = null;
        OnPropertyChanged(nameof(CleanupNotice));
        OnPropertyChanged(nameof(InstallerPresence));
        _lastComparison = null;
        OverviewStatus = string.Empty;
        RefreshLocalArchiveCheck();
        RebuildOverview();
    }

    private void RebuildOverview()
    {
        var selectedSet = SelectedOverviewGeneration;
        var selectedProduct = SelectedOverviewProduct?.Id;
        RebuildOriginalApprovals(_cleanupPreview);
        var assignments = _overview?.CanCompare == true ? _overview.Manifest.Assignments : [];
        var byId = assignments.ToDictionary(assignment => assignment.ProductId, StringComparer.Ordinal);
        var account = (_lastComparison?.AccountProducts ?? []).ToDictionary(product => product.Id, StringComparer.Ordinal);
        var receipts = (_overview?.Receipts ?? []).ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);
        var cleanup = (_cleanupPreview?.Rows ?? []).ToDictionary(row => row.Previous.GenerationId, StringComparer.Ordinal);
        var originals = (_cleanupPreview?.OriginalSets ?? []).ToLookup(row => row.Key.ProductId, StringComparer.Ordinal);
        var history = (_cleanupPreview?.Originals ?? []).Where(row => row.Key != null)
            .ToLookup(row => row.Key!.ProductId, StringComparer.Ordinal);
        var comparisons = (DisplayedComparison?.Variants ?? []).ToLookup(comparison => comparison.ProductId, StringComparer.Ordinal);
        var accountChanged = !ReferenceEquals(_storedChecks.AccountGeneration, _inventory.ComparisonAccountGeneration);
        var issues = _overview?.Issues ?? [];
        var singleOwnerByPath = assignments.GroupBy(assignment => assignment.RelativePath, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().ProductId, StringComparer.Ordinal);
        var issuesByProduct = issues.ToLookup(issue => issue.ProductId is { } id && byId.ContainsKey(id) ? id :
            issue.ProductId != null ? null : singleOwnerByPath.GetValueOrDefault(issue.Problem == GogArchiveReceiptProblem.MissingDirectory
                ? issue.RelativePath : RelativeParent(issue.RelativePath)),
            StringComparer.Ordinal);
        _unownedReceiptIssues = issuesByProduct[null].ToArray();
        _knownFindingOwners = assignments.SelectMany(assignment => assignment.BoundInstallers.Select(reference =>
                (Path: Path.Combine(reference.Directory, reference.FileName), Id: assignment.ProductId)))
            .Concat(receipts.SelectMany(group => group.SelectMany(receipt => receipt.ActiveParts().Select(part =>
                (Path: Path.Combine(receipt.SourceDirectory, part.RelativePath), Id: group.Key)))))
            .Concat(issuesByProduct.Where(group => group.Key != null)
                .SelectMany(group => group.Select(issue => (Path: issue.RelativePath, Id: group.Key!))))
            .Select(owner => (Path: owner.Path.StartsWith("./", StringComparison.Ordinal) ? owner.Path[2..] : owner.Path, owner.Id))
            .Distinct()
            .GroupBy(owner => owner.Path, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Id, StringComparer.Ordinal);
        var importIssues = (_overview is { } overview && ConfirmedSelectionFor(Root) is { } settings
            ? _inventory.ReadImportVerificationIssues(settings, overview) : []).ToLookup(item => item.ProductId, StringComparer.Ordinal);
        var rows = new List<OverviewProductRow>();
        foreach (var id in byId.Keys.Concat(account.Keys).Distinct(StringComparer.Ordinal))
        {
            var assignment = byId.GetValueOrDefault(id);
            var parent = assignment != null ? assignment.BaseProductId : account[id].BaseProductId;
            var title = Title(id);
            var listed = comparisons[id].ToDictionary(variant => (variant.Platform, variant.Language));
            var stored = _storedChecks.Offers[id].ToDictionary(item => (item.Observation.Platform, item.Observation.Language),
                item => accountChanged ? item with { Stale = true, Historical = true } : item);
            var prior = receipts[id].ToLookup(receipt => ((GogInstallPlatform?)receipt.Platform, receipt.Language));
            var productComparison = listed.GetValueOrDefault((null, null));
            var storedProduct = stored.GetValueOrDefault((null, null));
            var variants = prior.Select(group => group.Key).Concat(listed.Keys).Concat(stored.Keys).Distinct().Select(key =>
            {
                var matching = stored.GetValueOrDefault(key);
                var cached = storedProduct is { } product && (matching == null || product.Observation.AttemptedAt > matching.Observation.AttemptedAt)
                    ? product with { Observation = product.Observation.CarryPreviousSuccess(matching?.Observation) }
                    : matching;
                var comparison = listed.GetValueOrDefault(key) ?? productComparison;
                if (comparison is { Status: GogArchiveUpdateStatus.UpdateAvailable or GogArchiveUpdateStatus.OfferWithoutReceipt } &&
                    comparison.ObservedOffer is { } offered && cached is { Stale: false, Observation.Status: GogArchiveUpdateStatus.Current } &&
                    cached.Observation.Revision == GogArchiveOfferBasis.Revision(id, offered))
                    comparison = null;
                return new OverviewVariantRow(key.Item1, key.Item2, comparison, prior[key], cached);
            }).ToList();
            var installers = BuildInstallerSets(id, assignment, variants, cleanup, originals[id], history[id])
                .Where(installer => installer.Receipt is { } receipt
                    ? _cleanupPreview?.RemovedGenerations.Contains(receipt.GenerationId) != true
                    : installer.Reference is not { } reference || _cleanupPreview?.RemovedOriginals.Contains(new(id, reference)) != true)
                .ToArray();
            foreach (var installer in installers)
                if (installer.Receipt is { } receipt)
                    installer.ContentCheck = StoredIntegrityText(receipt);
            var keys = variants.Select(variant => (variant.Platform, variant.Language)).ToHashSet();
            var archivedKeys = prior.Where(group => group.Any(receipt => !receipt.IsFullyRemoved))
                .Select(group => group.Key).ToHashSet();
            foreach (var set in installers.Where(set => !set.HasCompletedRemoval))
                if (Enum.TryParse<GogInstallPlatform>(set.Platform, out var platform))
                {
                    archivedKeys.Add((platform, set.Language));
                    if (keys.Add((platform, set.Language)))
                        variants.Add(new(platform, set.Language, productComparison, []));
                }
            if (assignment != null)
                variants.RemoveAll(variant => variant.Platform != null && !archivedKeys.Contains((variant.Platform, variant.Language)));
            if (variants.Count == 0)
                variants.Add(new(null, null, productComparison, [], storedProduct));
            else if (variants.Any(variant => variant.Platform != null) && (productComparison != null || storedProduct != null))
                variants.RemoveAll(variant => variant.Platform == null && variant.Language == null);
            var presence = InstallerPresence[id].ToArray();
            foreach (var installer in installers)
            {
                installer.Approval = !installer.HasCompletedRemoval && installer.Original is { } original
                    ? _originalApprovals.GetValueOrDefault(original.Key) : null;
                installer.Presence = installer.Receipt is { } receipt
                    ? presence.FirstOrDefault(set => set.Receipt?.GenerationId == receipt.GenerationId)
                    : presence.FirstOrDefault(set => set.Directory == installer.Reference?.Directory &&
                        set.File == installer.Reference?.FileName);
            }
            rows.Add(new(id, title, assignment?.RelativePath, parent == null ? title : Title(parent), parent ?? id,
                variants.OrderBy(row => row.Platform).ThenBy(row => row.Language, StringComparer.Ordinal).ToArray(), issuesByProduct[id].ToArray(),
                importIssues[id], installers, presence));
        }
        _overviewProducts = rows.OrderBy(row => row.Family, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.FamilyId, StringComparer.Ordinal).ThenByDescending(row => row.Id == row.FamilyId)
            .ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        _archiveFamilies = rows.ToLookup(row => row.FamilyId, StringComparer.Ordinal);
        RebuildLocalFindings();
        RebuildArchiveLanguages();
        FilterOverview();
        if (selectedSet != null && selectedProduct != null && selectedProduct == SelectedOverviewProduct?.Id)
            SelectReplacementAfterCleanup(selectedSet, selectedProduct);

        string Title(string id) => byId.GetValueOrDefault(id)?.ProductTitle ?? account.GetValueOrDefault(id)?.Title ?? $"GOG {id}";
    }

    private void RebuildArchiveLanguages()
    {
        var language = LanguageFilter?.Key;
        OverviewLanguageOptions = new[] { AllFilter("AnyLanguage", "All languages") }.Concat(_overviewProducts
            .SelectMany(row => row.Variants.Select(variant => variant.Language).Concat(row.InstallerSets.Select(set => set.Language)))
            .Concat(_localProducts.Values.SelectMany(row => row.Packages.Select(package => package.RawLanguage)))
            .OfType<string>().Distinct(StringComparer.Ordinal).Order()
            .Select(value => new OverviewFilter(value, value))).ToArray();
        LanguageFilter = OverviewLanguageOptions.FirstOrDefault(filter => filter.Key == language) ?? OverviewLanguageOptions[0];
    }

    private void SelectReplacementAfterCleanup(OverviewGenerationRow previous, string productId)
    {
        if (_cleanupPreview is not { } preview) return;
        string? replacement = null;
        if (previous.Receipt is { } receipt && preview.RemovedGenerations.Contains(receipt.GenerationId))
        {
            var retired = preview.Overview.Receipts.FirstOrDefault(row => row.GenerationId == receipt.GenerationId);
            replacement = retired?.Cleanup?.Replacement ?? retired?.RemovalHistory?.Replacement;
        }
        else if (previous.Reference is { } reference && preview.RemovedOriginals.Contains(new(productId, reference)))
            replacement = preview.Originals.FirstOrDefault(row =>
                row.State == "Cleaned" && row.Key == new GogOriginalKey(productId, reference))?.Progress?.Replacement;
        if (replacement != null && SelectedInstallerSets.FirstOrDefault(row => row.Receipt?.GenerationId == replacement) is { } current)
        {
            SelectedOverviewVariant = SelectedOverviewProduct?.Variants.FirstOrDefault(variant => variant.Generations.Contains(current));
            SelectedOverviewGeneration = current;
        }
    }

    private void FilterOverview()
    {
        var selected = SelectedOverviewProduct?.Id;
        var search = TitleSearch.Trim();
        OverviewProducts = _overviewProducts.Where(row => MatchesProductSearch(row, search) && MatchesOverviewFilters(row)).ToArray();
        SelectedOverviewProduct = OverviewProducts.FirstOrDefault(row => row.Id == selected) ?? OverviewProducts.FirstOrDefault();
        if (SelectedOverviewProduct?.Variants.FirstOrDefault(MatchesVariantFilter) is { } match &&
            (SelectedOverviewVariant == null || !MatchesVariantFilter(SelectedOverviewVariant)))
            SelectedOverviewVariant = match;
        RebuildArchiveTable();
        UpdateInstallerSets(SelectedOverviewGeneration?.Key);
        RefreshOriginalApprovalCommands();
    }

    private bool MatchesOverviewFilters(OverviewProductRow row)
    {
        if (LocalStatusFilter?.Key is { } local && LocalState(row) != local)
            return false;
        return VisibleOfferVariants(row).Any();
    }

    private bool HasVariantFilters => StatusFilter?.Key != null || PlatformFilter?.Key != null ||
        LanguageFilter?.Key != null || CleanupFilter?.Key != null;

    private IEnumerable<OverviewVariantRow> VisibleOfferVariants(OverviewProductRow row) =>
        !HasVariantFilters ? row.Variants : row.Variants.Where(variant => MatchesVariantFilter(variant) && (CleanupFilter?.Key == null ||
            row.InstallerSets.Any(set => MatchesInstallerSet(set) && set.Platform == variant.Platform?.ToString() &&
                set.Language == variant.Language)));

    private bool MatchesInstallerPlatformAndLanguage(OverviewGenerationRow row) =>
        (PlatformFilter?.Key == null || row.Platform == PlatformFilter.Key) &&
        (LanguageFilter?.Key == null || row.Language == LanguageFilter.Key);

    private bool MatchesPlatformAndLanguage(OverviewVariantRow row) =>
        (PlatformFilter?.Key == null || row.Platform?.ToString() == PlatformFilter.Key) &&
        (LanguageFilter?.Key == null || row.Language == LanguageFilter.Key);

    private bool MatchesVariantFilter(OverviewVariantRow row) => MatchesPlatformAndLanguage(row) &&
        (StatusFilter?.Key == null || row.Status.ToString() == StatusFilter.Key);

    private static string ComparisonName(GogArchiveComparisonStatus status) =>
        GogArchiveStrings.Get("Comparison." + status, status.ToString());
    private static string StatusName(GogArchiveUpdateStatus status) => GogArchiveStrings.Get("Update." + status, status.ToString());
    private static string UnspecifiedVersion => GogArchiveStrings.Get("OverviewUnknownVersion", "Not specified");
    private static string DescribeIssue(GogArchiveReceiptIssue issue)
    {
        var path = Path.GetFileName(issue.RelativePath).StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(issue.RelativePath) : issue.RelativePath;
        var problem = GogArchiveStrings.Get("ReceiptProblem." + issue.Problem, issue.Problem.ToString());
        return string.IsNullOrEmpty(path) ? problem : problem + " · " + path;
    }

    public sealed record OverviewFilter(string? Key, string Label);

    public sealed class OverviewProductRow
    {
        private string? _archiveSize;
        private OfferColumns? _offerColumns;

        internal OfferColumns ColumnsFor(IReadOnlyList<OverviewVariantRow> variants) =>
            ReferenceEquals(variants, Variants) ? _offerColumns ??= OfferColumns.From(variants) : OfferColumns.From(variants);

        internal OverviewProductRow(string id, string title, string? folder, string family, string familyId,
            IReadOnlyList<OverviewVariantRow> variants, IReadOnlyList<GogArchiveReceiptIssue> issues,
            IEnumerable<GogArchiveAdoptionItem> importIssues, IReadOnlyList<OverviewGenerationRow> installerSets,
            IReadOnlyList<GogArchiveInstallerPresence> presence)
        {
            Id = id;
            Title = title;
            Registered = folder != null;
            Folder = folder ?? StatusName(GogArchiveUpdateStatus.NotRegistered);
            Family = family;
            FamilyId = familyId;
            Variants = variants;
            Presence = presence;
            var current = variants.Select(variant => variant.PreferredGeneration).OfType<string>().ToHashSet(StringComparer.Ordinal);
            InstallerSets = installerSets.GroupBy(set => (set.Platform, set.Language)).SelectMany(OrderVersionGroup)
                .OrderByDescending(set => current.Contains(set.Key))
                .ThenBy(set => set.Cleanup?.Replacement != null).ToArray();
            HasProblems = issues.Count > 0;
            HasPendingPublication = issues.Any(issue => issue.Problem == GogArchiveReceiptProblem.PublicationPending);
            Summary = string.Join(" · ", variants.Select(row => row.StatusLabel).Distinct());
            Problems = string.Join(Environment.NewLine, issues.Select(DescribeIssue));
            VerificationFindings = string.Join(Environment.NewLine + Environment.NewLine,
                importIssues.Select(item => (item.LocalInstaller is { } installer
                    ? installer.Directory == "." ? installer.FileName : Path.Combine(installer.Directory, installer.FileName)
                    : Path.Combine(item.Source, string.Join(" · ", item.LocalFiles))) + " · " + DescribeAdoptionResult(item)));
        }

        internal string Family { get; }
        internal string FamilyId { get; }
        public string Id { get; }
        public string Title { get; }
        public string Folder { get; }
        public string Summary { get; }
        public string Problems { get; }
        public string VerificationFindings { get; }
        public bool HasVerificationFindings => VerificationFindings.Length != 0;
        public bool HasProblems { get; }
        internal bool HasPendingPublication { get; }
        internal string ArchiveSize => _archiveSize ??= DescribeArchiveSize(InstallerSets, HasProblems);
        public bool Registered { get; }
        public IReadOnlyList<OverviewVariantRow> Variants { get; }
        public bool HasMultipleOffers => Variants.Count > 1;
        public bool HasMultipleArchiveVariants => Registered && HasMultipleOffers;
        internal IReadOnlyList<OverviewGenerationRow> InstallerSets { get; }
        internal IReadOnlyList<GogArchiveInstallerPresence> Presence { get; }
    }

    public sealed class OverviewVariantRow
    {
        internal OverviewVariantRow(GogInstallPlatform? platform, string? language, GogArchiveVariantComparison? comparison,
            IEnumerable<GogArchivePackageReceipt> receipts, StoredOffer? stored = null)
        {
            Platform = platform;
            Language = language;
            var ordered = receipts.OrderByDescending(receipt => receipt.VerifiedUtc).ToArray();
            Generations = ordered.Select(receipt => new OverviewGenerationRow(receipt)).ToArray();
            var providerChecked = ordered.FirstOrDefault(receipt => !receipt.IsFullyRemoved) is
                { Evidence: GogArchiveReceiptEvidence.Provider, Origin: GogArchiveReceiptOrigin.Adopted or GogArchiveReceiptOrigin.Downloaded } checkedReceipt &&
                checkedReceipt.Cleanup?.HasRemoval != true
                ? checkedReceipt.VerifiedUtc : (DateTimeOffset?)null;
            Status = comparison?.Status ?? (stored is { Stale: false } ? stored.Observation.Status :
                stored != null ? GogArchiveUpdateStatus.Stale : GogArchiveUpdateStatus.Unchecked);
            Variant = platform == null ? GogArchiveStrings.Get("OverviewProductOffer", "Product offer") : platform + " · " +
                (language ?? GogArchiveStrings.Get("OverviewUnknown", "Unknown"));
            var historical = comparison == null && stored?.Historical == true;
            StatusLabel = historical ? Label("HistoricalCheck", "Historical") : StatusName(Status);
            ShortStatus = historical ? new(StatusLabel) : ShortOffer(Status);
            PreferredGeneration = Status == GogArchiveUpdateStatus.Current
                ? comparison?.MatchingGeneration ?? (stored is { Stale: false } ? stored.Observation.MatchingGeneration : null) : null;
            var available = Generations.Where(row => !row.HasCompletedRemoval).ToArray();
            var versions = available.Select(row => row.Version).Distinct().ToArray();
            VersionDetails = versions.Length == 0 ? UnspecifiedVersion : string.Join(" / ", versions);
            var active = PreferredGeneration == null ? null : Generations.FirstOrDefault(row => row.Key == PreferredGeneration);
            DisplayVersion = active?.Version ?? (versions.Length switch
            {
                0 => UnspecifiedVersion,
                1 => versions[0],
                _ => available.All(row => DottedVersion(row) != null)
                    ? OrderVersionGroup(available).First().Version : Label("MultipleVersions", "Multiple")
            });
            Details = StatusLabel;
            if (comparison?.CurrentVersion is { Length: > 0 } current)
                Details += " · " + Format("OverviewOfferVersion", "GOG offers {0}", current);
            if (stored is { Observation: { } observation } &&
                (comparison == null || !stored.Stale && comparison.Status == observation.Status))
            {
                var name = stored.Stale ? StatusLabel + " · " +
                    Format("Manager.PreviousOffer", "Previous result: {0}", StatusName(observation.Status)) : StatusName(observation.Status);
                Details = Format("Manager.CheckedAt", "{0} · checked {1:g}", name, observation.AttemptedAt.ToLocalTime());
                if (observation.Version is { Length: > 0 } version)
                    Details += " · " + Format("OverviewOfferVersion", "GOG offers {0}", version);
                if (observation.SucceededAt is { } success && success != observation.AttemptedAt)
                {
                    Details += " · " + Format("Manager.LastOfferSuccess", "Last successful comparison {0:g}", success.ToLocalTime());
                    if (observation.LastSuccessfulStatus is { } outcome)
                        Details += " · " + StatusName(outcome);
                    if (observation.LastSuccessfulVersion is { Length: > 0 } previousVersion)
                        Details += " · " + Format("OverviewOfferVersion", "GOG offers {0}", previousVersion);
                }
            }
            else if (comparison == null && providerChecked is { } when)
                Details += " · " + Format("Manager.ProviderEvidenceAt", "Provider evidence recorded {0:g}", when.ToLocalTime());
        }

        internal GogInstallPlatform? Platform { get; }
        internal string? Language { get; }
        internal GogArchiveUpdateStatus Status { get; }
        public string Variant { get; }
        internal ShortStatus ShortStatus { get; }
        internal string? PreferredGeneration { get; }
        internal string DisplayVersion { get; }
        internal string VersionDetails { get; }
        public string StatusLabel { get; }
        public string OfferLabel => Variant + " · " + ShortStatus.Text;
        public string TechnicalOffer => Variant + " · " + Details;
        public string Details { get; }
        public IReadOnlyList<OverviewGenerationRow> Generations { get; }
    }

    private static IReadOnlyList<OverviewGenerationRow> BuildInstallerSets(string productId, GogArchiveAssignment? assignment,
        IEnumerable<OverviewVariantRow> variants, Dictionary<string, GogArchiveCleanupRow> cleanup,
        IEnumerable<GogOriginalSet> originals,
        IEnumerable<GogOriginalCleanupStatus> history)
    {
        var documented = variants.SelectMany(v => v.Generations).ToArray();
        var generationIds = documented.Select(row => row.Receipt!.GenerationId).ToHashSet(StringComparer.Ordinal);
        var originalByGeneration = originals.ToLookup(r =>
            (r.Generation ?? r.Decision?.Generation) is { } id && generationIds.Contains(id) ? id : null);
        var historyByGeneration = history.ToLookup(r => r.Generation);
        foreach (var row in documented)
        {
            var id = row.Receipt!.GenerationId;
            row.Cleanup = cleanup.GetValueOrDefault(id);
            row.Original = originalByGeneration[id].FirstOrDefault();
            row.History = historyByGeneration[id].ToArray();
        }
        var documentedFiles = documented.SelectMany(row => row.Receipt!.Files.Select(file =>
            new GogArchiveInstallerReference(row.Receipt.SourceDirectory, file.RelativePath))).ToHashSet();
        // Retired or withdrawn decisions without a live binding are still visible
        // to the original-approval view, but are not an active installer row.
        var local = originalByGeneration[null].Where(row =>
            row.Protection?.Kind != GogOriginalProtection.MissingBinding || assignment?.BoundInstallers.Contains(row.Key.Installer) == true)
            .ToLookup(row => row.Key.Installer);
        var journals = historyByGeneration[null].ToLookup(row => row.Key!.Installer);
        return documented.Concat((assignment?.BoundInstallers ?? []).Concat(local.Select(group => group.Key))
            .Concat(journals.Select(group => group.Key)).Distinct().Where(reference => !documentedFiles.Contains(reference))
            .Select(reference => new OverviewGenerationRow(reference, productId, assignment?.ProductTitle,
                local[reference].FirstOrDefault(), journals[reference].ToArray()))).ToArray();
    }

    public sealed class OverviewGenerationRow
    {
        public string ContentCheck { get; internal set; } = string.Empty;
        internal OverviewGenerationRow(GogArchivePackageReceipt receipt)
        {
            Receipt = receipt;
            Key = receipt.GenerationId;
            ArchiveKey = new(new(GameArchiveSource.Gog, receipt.Assignment.ProductId), Key);
            Source = receipt.SourceDirectory;
            Platform = receipt.Platform.ToString();
            Language = receipt.Language;
            Version = GetDisplayVersion(receipt);
            var observedModes = receipt.ModeObservation?.Parts.ToDictionary(part => part.RelativePath, part => part.Mode, StringComparer.Ordinal);
            Files = receipt.Files.Select(file => new OverviewInstallerFile(file.RelativePath, file.Size, file.Sha256,
                observedModes != null && observedModes.TryGetValue(file.RelativePath, out var mode) ? mode : null,
                file.ProviderMd5, file.RecordedFileIdentity.HasMode ? file.FileIdentity.Mode : null)).ToArray();
            SizeLabel = FormatInstallerSize(receipt.Files.Sum(file => (decimal)file.Size), includeExactBytes: false);
            if (Files.Count > 1)
                TotalSize = Format("OverviewTotalSize", "Total size · {0}", FormatInstallerSize(receipt.Files.Sum(file => (decimal)file.Size)));
            Verification = Format("OverviewVerified", "Verified {0:g}", receipt.VerifiedUtc.ToLocalTime());
            Management = GogArchiveStrings.Get("ReceiptSource." + receipt.Evidence, receipt.Evidence.ToString()) + " · " +
                GogArchiveStrings.Get("Management." + receipt.Management, receipt.Management.ToString());
        }

        internal static string GetDisplayVersion(GogArchivePackageReceipt receipt)
        {
            if (!string.IsNullOrWhiteSpace(receipt.VersionLabel))
                return receipt.VersionLabel;

            var versions = receipt.Files.Select(file => file.RelativePath)
                .Where(name => GogArchiveInventory.LooksLikeInstaller(name) && !name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                .Select(name => GogArchiveImportNames.ReadImportName(name, receipt.Assignment.ProductTitle).DisplayVersion)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return versions is [{ } version]
                ? Format("OverviewInstallerVersion", "{0} (Installer)", version) : UnspecifiedVersion;
        }

        internal OverviewGenerationRow(GogArchiveInstallerReference reference, string productId, string? title, GogOriginalSet? original,
            IReadOnlyList<GogOriginalCleanupStatus> history)
        {
            Key = productId + "/" + Path.Combine(reference.Directory, reference.FileName);
            ArchiveKey = new(new(GameArchiveSource.Gog, productId), Key);
            Reference = reference;
            Original = original;
            History = history;
            Source = reference.Directory;
            Platform = (original?.Platform ?? (reference.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? GogInstallPlatform.Windows : GogInstallPlatform.Linux)).ToString();
            Language = original?.ProvenVariant?.Language ?? original?.Decision?.Variant?.Language;
            Version = original?.Version ??
                GogArchiveImportNames.ReadImportName(reference.FileName, title).DisplayVersion ?? UnspecifiedVersion;
            Verification = StatusName(GogArchiveUpdateStatus.NoInstallerProven);
            var files = original?.Parts.Select(file => new OverviewInstallerFile(file.Name, file.Stamp.Size, file.Sha256,
                ObservedMode: file.Stamp.Mode));
            Files = files?.ToArray() ?? [];
            if (Files.Count == 0)
                Files = history.SelectMany(row => row.Files ?? []).Append(reference.FileName).Distinct(StringComparer.Ordinal)
                    .Select(name => new OverviewInstallerFile(name, null, null)).ToArray();
            if (Files.All(file => file.Bytes.HasValue))
            {
                var size = Files.Sum(file => (decimal)file.Bytes!.Value);
                SizeLabel = FormatInstallerSize(size, includeExactBytes: false);
                if (Files.Count > 1)
                    TotalSize = Format("OverviewTotalSize", "Total size · {0}", FormatInstallerSize(size));
            }
            else
                SizeLabel = Label("SizeUnknown", "Unknown");
        }

        internal GogArchivePackageReceipt? Receipt { get; }
        internal GogArchiveInstallerReference? Reference { get; }
        internal string Key { get; }
        internal GameArchiveSetKey ArchiveKey { get; }
        internal GogOriginalSet? Original { get; set; }
        internal OriginalApprovalRow? Approval { get; set; }
        internal GogArchiveInstallerPresence? Presence { get; set; }
        internal GogArchiveCleanupRow? Cleanup { get; set; }
        internal IReadOnlyList<GogOriginalCleanupStatus> History { get; set; } = [];
        internal bool HasCompletedRemoval => Receipt?.IsFullyRemoved == true || History.Any(row => row.State == "Cleaned");
        private bool HasManualRemoval => Cleanup?.RemovalReplacement != null;
        private bool HasManualApproval => Receipt?.Cleanup is { OriginalApproved: true } or { ReviewedOriginal: true };
        private bool HasFailedManualRemoval => HasManualApproval && Receipt?.Cleanup is { } journal &&
            (journal.Block != GogArchiveCleanupBlock.None || journal.Steps.Any(step => step.State is
                GogArchiveCleanupStepState.Changed or GogArchiveCleanupStepState.Missing or
                GogArchiveCleanupStepState.Shared or GogArchiveCleanupStepState.Failed));
        internal bool IsCleanupCandidate => HasManualRemoval || Cleanup?.IsCandidate == true || HasPendingOriginalApproval(Cleanup) ||
            History.Any(row => row.State == "Pending" && row.RetryRevision.HasValue);
        internal bool CleanupNeedsAttention => HasCompletedRemoval || Receipt?.RemovalHistory is { RemovedParts.IsEmpty: false } ||
            HasPendingOriginalApproval(Cleanup) || HasInterruptedCleanup || ProtectionReasons.Any(reason => IsReceiptDifference(reason.Kind)) ||
            History.Any(row => row.State == "Protected") ||
            Cleanup?.Previous.Cleanup is { } progress && (progress.Block != GogArchiveCleanupBlock.None ||
                progress.Steps.Any(step => step.State is not (GogArchiveCleanupStepState.Removed or GogArchiveCleanupStepState.Pending))) ||
            Cleanup?.Reason is GogArchiveCleanupReason.InvalidRelationship or GogArchiveCleanupReason.ArchiveChanged or
                GogArchiveCleanupReason.UncertainOutcome or GogArchiveCleanupReason.ReplacementInUse;
        internal bool HasCleanupWorkspace => Receipt?.Cleanup?.Workspace != null || History.Any(row => row.Progress?.Workspace != null);
        public bool HasUncertainCleanup => Cleanup?.Reason == GogArchiveCleanupReason.UncertainOutcome ||
            History.Any(row => row.Reason == "Cleanup.Step.Uncertain" ||
                row.Progress?.Steps.Any(step => step.State == GogArchiveCleanupStepState.Uncertain) == true);
        private bool HasInterruptedCleanup => !HasCompletedRemoval &&
            (HasPendingStep(Cleanup?.Previous.Cleanup) || History.Any(row => row.State != "Cleaned" && HasPendingStep(row.Progress)));
        private static bool HasPendingStep(GogArchiveCleanupProgress? journal) =>
            journal?.Workspace != null || journal?.Steps.Any(step => step.State == GogArchiveCleanupStepState.Pending) == true;
        private IEnumerable<GogOriginalProtectionReason> ProtectionReasons =>
            (Original?.ProtectionReasons ?? []).Concat(Presence?.ReceiptProtection ?? []);
        public string Name => Files.FirstOrDefault(file => !file.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))?.Name ?? Files[0].Name;
        public string Source { get; }
        public string Platform { get; }
        public string? Language { get; }
        public string SizeLabel { get; }
        public string LanguageLabel => Language?.ToUpperInvariant() ?? "—";
        public string ReceiptIdentity => Receipt is { } receipt ? string.Join(Environment.NewLine,
            new[] { Format("Presentation.ReceiptSchema", "Package receipt · version {0}", receipt.SchemaVersion),
            Format("Presentation.Generation", "Generation · {0}", receipt.GenerationId),
            Format("Presentation.Package", "Package revision · {0}", receipt.PackageRevision),
            Format("Presentation.Payload", "Payload revision · {0}", receipt.PayloadRevision),
            Format("Presentation.Origin", "Origin · {0}", GogArchiveStrings.Get("Presentation.Origin." + receipt.Origin, "Unknown")),
            receipt.InstallCleanup is { } installation ? Format("Presentation.InstallOperation", "Installation operation · {0}", installation.Operation) : null,
            receipt.InstallCleanup?.SupersededBy is { } successor ? Format("Presentation.SeparateInstallation", "Separate installation · {0}", successor) : null,
            receipt.Cleanup is { } cleanup ? Format("Presentation.CleanupOperation", "Cleanup operation · {0}", cleanup.JobId) : null }
            .Where(line => !string.IsNullOrEmpty(line))) : string.Empty;
        internal bool HasChangedMetadata => ProtectionReasons.Any(reason => reason.Kind is
            GogOriginalProtection.ChangedFile or GogOriginalProtection.ChangedDirectory);
        public bool InstallerNeedsAttention => ShortInstallerIssue.Length != 0;
        public string ShortInstallerIssue => CleanupInterruption ??
            (HasChangedMetadata ? Label("Changed", "Changed") :
                Presence?.State is GogArchivePresenceState.Missing or GogArchivePresenceState.Incomplete
                    ? Label("Incomplete", "Incomplete") :
                Presence?.State == GogArchivePresenceState.Unassessable ? Label("Problem", "Issue") : string.Empty);
        public string ShortInstallerPresence => ShortInstallerIssue.Length != 0 ? ShortInstallerIssue :
            Presence?.State == GogArchivePresenceState.Complete ? Label("Complete", "Complete") : Label("OfferUnknown", "Unknown");
        public bool HasCleanupDetails => Approval != null || History.Count != 0 || Cleanup?.Replacement != null ||
            CleanupNeedsAttention || ProtectionReasons.Any() || Receipt?.InstallCleanup != null;
        internal string BlockedCleanupMessage
        {
            get
            {
                if (Cleanup is { Status: GogArchiveCleanupStatus.MissingReplacement })
                    return Label("MissingReplacement", "The replacement installer is incomplete.");
                if (HasChangedMetadata)
                    return Label("CleanupChanged", "Installer or folder metadata has changed.");
                if (Cleanup?.Replacement != null &&
                    (Cleanup?.Status == GogArchiveCleanupStatus.VolumeUnavailable ||
                     ProtectionReasons.Any(reason => reason.Kind == GogOriginalProtection.UnconfirmedMount)))
                    return Label("UnconfirmedCleanupMedium", "The drive has not been confirmed for cleanup.");
                return CleanupNeedsAttention && (Cleanup?.Replacement != null || History.Count > 0 || Original?.Protected == true)
                    ? Label("CleanupBlocked", "Review the cleanup details.") : string.Empty;
            }
        }
        public string Variant => string.Join(" · ", new[] { Version, Platform, Language }.Where(value => !string.IsNullOrEmpty(value)));
        public string InstallerStatus
        {
            get
            {
                var status = Presence?.State switch
                {
                    GogArchivePresenceState.Complete => GogArchiveStrings.Get("InstallerSet.Complete", "Complete"),
                    GogArchivePresenceState.Missing => GogArchiveStrings.Get("Presence.Missing", "No local installer found"),
                    GogArchivePresenceState.Incomplete => GogArchiveStrings.Get("Presence.Incomplete", "Local installer set incomplete"),
                    GogArchivePresenceState.Unknown => GogArchiveStrings.Get("Presence.Unknown", "Local files found · completeness unknown"),
                    GogArchivePresenceState.Unassessable => GogArchiveStrings.Get("Presence.Unassessable", "Local files could not be assessed"),
                    _ => null
                };
                var kinds = ProtectionReasons.Select(reason => reason.Kind).ToHashSet();
                var lines = new List<string?> { status };
                if (HasUncertainCleanup || HasCompletedRemoval || HasInterruptedCleanup)
                    lines.Add(CleanupInterruption);
                if (kinds.Contains(GogOriginalProtection.ChangedFile))
                    lines.Add(GogArchiveStrings.Get("InstallerSet.ChangedFile", "File metadata differs"));
                if (kinds.Contains(GogOriginalProtection.ChangedDirectory))
                    lines.Add(GogArchiveStrings.Get("InstallerSet.ChangedDirectory", "Folder identity differs"));
                if ((Presence?.State is not (GogArchivePresenceState.Incomplete or GogArchivePresenceState.Missing)) &&
                    (kinds.Contains(GogOriginalProtection.IncompleteSet) || Presence?.MissingParts is { Count: > 0 }))
                    lines.Add(GogArchiveStrings.Get("Presence.Incomplete", "Local installer set incomplete"));
                if (HasFailedManualRemoval || IsCleanupCandidate && !HasUncertainCleanup && !HasInterruptedCleanup)
                    lines.Add(CleanupSummary);
                else if (CleanupNeedsAttention && !HasInterruptedCleanup && !HasUncertainCleanup && !HasCompletedRemoval &&
                    !kinds.Any(IsReceiptDifference))
                    lines.Add(GogArchiveStrings.Get("InstallerSet.ReviewCleanup", "Review cleanup status"));
                else if (Approval?.Set.ApprovalStatus == GogOriginalApprovalStatus.ReconfirmationRequired && !Approval.Set.Protected)
                    lines.Add(GogArchiveStrings.OriginalReconfirmationRequired);
                else if (Original?.Protected == true && lines.Count == 1)
                    lines.Add(GogArchiveStrings.OriginalProtected);
                return string.Join(" · ", lines.Where(line => !string.IsNullOrEmpty(line)).Distinct());
            }
        }

        public string CleanupDetails => string.Join(Environment.NewLine,
            new[]
            {
                Receipt?.InstallCleanup is { Abandoned: true, SupersededBy: not null }
                    ? GogArchiveStrings.Get("Cleanup.SeparateCompletion", "A later separate installation settled the earlier operation. Its deletion permission is retired.")
                    : Receipt?.InstallCleanup is { Abandoned: true }
                        ? GogArchiveStrings.Get("Cleanup.AbandonedInstallation", "The earlier installation intent was retired without confirming its execution.")
                        : Receipt?.InstallCleanup is { IsOpen: true }
                            ? GogArchiveStrings.Get("Cleanup.Reason.AwaitingInstallation", "Awaiting installation")
                            : Receipt?.InstallCleanup is { Completed: true }
                                ? GogArchiveStrings.Get("Cleanup.ConfirmedInstallation", "The installation was durably confirmed.") : null,
                HasManualApproval ? GogArchiveStrings.Get("Cleanup.ManualApproval", "Manual removal was confirmed.") : null,
                HasManualApproval && Approval?.Set.ApprovalStatus == GogOriginalApprovalStatus.Missing ? null : Approval?.DecisionStatus,
                CleanupInterruption, CleanupSummary
            }
                .Concat(new[] { Receipt?.Cleanup?.Workspace }.Concat(History.Select(row => row.Progress?.Workspace))
                    .OfType<GogCleanupWorkspace>().Select(workspace => Format("Cleanup.PrivateWorkspace",
                        "Remaining files are protected in {0}.", workspace.Progress.Folder)))
                .Concat(DescribeProtection(ProtectionReasons, Name))
                .Where(line => !string.IsNullOrEmpty(line)).Distinct());

        public string ReceiptModeDetails => string.Join(Environment.NewLine, new[]
        {
            Receipt?.ModeObservation is { } observation
                ? Format("ModeObservation.Verified", "File permissions observed on {0:g} after a SHA-256 check during an archive update.",
                    observation.ObservedUtc.ToLocalTime()) : null,
            Receipt != null && GogArchiveManifestStore.LastModeObservationIssue(Receipt) is { } issue
                ? GogArchiveStrings.Get("ModeObservation." + issue, "The optional check of the predecessor receipt did not finish.") : null
        }.Where(line => line != null));

        internal string? CleanupInterruption => HasUncertainCleanup
            ? GogArchiveStrings.Get("Cleanup.Reason.UncertainOutcome", "Removal result uncertain. Further removal is blocked.")
            : HasCompletedRemoval ? GogArchiveStrings.Get("Cleanup.RemovedFilesPresent", "Review file path after cleanup")
            : HasInterruptedCleanup ? GogArchiveStrings.Get("InstallerSet.InterruptedCleanup", "Cleanup interrupted. Review the removal history.")
            : null;

        private string? CleanupSummary
        {
            get
            {
                if (HasUncertainCleanup || HasCompletedRemoval)
                    return null;
                if (HasFailedManualRemoval)
                    return ManualSafetyCheckFailed;
                if (Receipt?.Cleanup is { Block: not GogArchiveCleanupBlock.None } blocked)
                    return GogArchiveStrings.Get("Cleanup.Block." + blocked.Block, blocked.Block.ToString());
                if (Receipt?.Cleanup?.Steps.FirstOrDefault(step => step.State is GogArchiveCleanupStepState.Changed or
                    GogArchiveCleanupStepState.Missing or GogArchiveCleanupStepState.Failed or GogArchiveCleanupStepState.Shared) is { } failed)
                    return GogArchiveStrings.Get("Cleanup.Step." + failed.State, failed.State.ToString()) +
                        (failed.Failure == GogArchiveCleanupFailure.None ? string.Empty : " · " +
                            GogArchiveStrings.Get("Cleanup.Failure." + failed.Failure, failed.Failure.ToString()));
                if (Receipt?.Cleanup?.Workspace?.Progress is { Phase: RemovalPhase.Prepared or RemovalPhase.Deleting } &&
                    Cleanup?.Reason == GogArchiveCleanupReason.None)
                    return GogArchiveStrings.Get("Cleanup.PreparedWorkspace", "Installer files are prepared. Resume cleanup.");
                if (HasManualRemoval && History.All(row => row.State == "Waiting"))
                    return GogArchiveStrings.Get("Cleanup.ManualCandidate", "Review for manual removal");
                if (History.Count > 0) return string.Join(Environment.NewLine, History.Select(row =>
                    GogArchiveStrings.Get("Original.Cleanup." + row.State, row.State) +
                    (row.Reason == null ? string.Empty : " · " + GogArchiveStrings.Get(row.Reason, row.Reason))).Distinct());
                if (HasManualRemoval) return GogArchiveStrings.Get("Cleanup.ManualCandidate", "Review for manual removal");
                if (Cleanup is not { } row) return null;
                if (row.Previous.Cleanup is { Block: not GogArchiveCleanupBlock.None } progress)
                    return GogArchiveStrings.Get("Cleanup.Block." + progress.Block, progress.Block.ToString());
                var message = GogArchiveStrings.Get("Cleanup.Status." + row.Status, row.Status.ToString());
                if (row.Reason == GogArchiveCleanupReason.None)
                    return message;
                var reason = GogArchiveStrings.Get("Cleanup.Reason." + row.Reason, row.Reason.ToString());
                return row.Status == GogArchiveCleanupStatus.Protected ? reason : message + " · " + reason;
            }
        }
        public IReadOnlyList<string> CleanupSteps
        {
            get
            {
                var journal = Cleanup?.Previous.Cleanup;
                var steps = journal != null ? journal.Steps.AsEnumerable() : History.SelectMany(row => row.Progress?.Steps ?? []);
                var states = steps.Select(step => (Name: step.OriginalFile ?? Files[step.Index].Name, Step: step)).ToArray();
                var presence = (Cleanup?.Presence?.AsEnumerable() ?? []).Concat(History.SelectMany(row => row.Presence?.AsEnumerable() ?? []))
                    .GroupBy(item => item.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal);
                var removedFiles = (Receipt?.RemovalHistory?.RemovedParts ?? []).Select(index => Files[index].Name)
                    .Concat(History.SelectMany(row => row.RecordedRemovedFiles ?? []));
                var uncertainFiles = Receipt?.RemovalHistory is { UncertainParts.IsDefaultOrEmpty: false } history
                    ? history.UncertainParts.Select(index => Files[index].Name) : [];
                var confirmed = removedFiles.ToArray();
                var uncertain = uncertainFiles.Concat(History.SelectMany(row => row.RecordedUncertainFiles ?? [])).ToArray();
                return states.Select(item => item.Name + " · " +
                    GogArchiveStrings.Get("Cleanup.Step." + item.Step.State, item.Step.State.ToString()) +
                    (item.Step.Failure == GogArchiveCleanupFailure.None ? string.Empty : " · " +
                        GogArchiveStrings.Get("Cleanup.Failure." + item.Step.Failure, item.Step.Failure.ToString())) +
                    PresenceLabel(item.Name))
                    .Concat(presence.Keys.Except(states.Select(item => item.Name).Concat(confirmed).Concat(uncertain), StringComparer.Ordinal)
                        .Select(name => name + " · " + GogArchiveStrings.Get("Cleanup.Step.NotStarted", "Removal not started") + PresenceLabel(name)))
                    .Concat(confirmed.Select(name => name + " · " + GogArchiveStrings.Get("Cleanup.Step.Removed", "Removed")))
                    .Concat(uncertain
                        .Select(name => name + " · " + GogArchiveStrings.Get("Cleanup.Step.Uncertain", "Removal result uncertain") + PresenceLabel(name)))
                    .Distinct().ToArray();

                string PresenceLabel(string name) => presence.TryGetValue(name, out var current)
                    ? " · " + GogArchiveStrings.Get("Cleanup.Presence." + current, current.ToString()) : string.Empty;
            }
        }
        public bool HasCleanupSteps => CleanupSteps.Count != 0;
        public string Version { get; }
        public string Verification { get; }
        public string Management { get; } = string.Empty;
        public IReadOnlyList<OverviewInstallerFile> Files { get; }
        public string? TotalSize { get; }
    }

    public sealed record OverviewInstallerFile(string Name, long? Bytes, string? Sha256, UnixFileMode? ObservedMode = null,
        string? ProviderMd5 = null, UnixFileMode? RecordedMode = null)
    {
        public string Size => Bytes is { } size ? FormatInstallerSize(size) : string.Empty;
        public string RecordedPermissions => RecordedMode is { } mode
            ? Format("Presentation.RecordedPermissions", "Recorded permissions · {0}", Convert.ToString((int)mode, 8).PadLeft(4, '0'))
            : string.Empty;
        public string ObservedPermissions => ObservedMode is { } mode
            ? Format("ModeObservation.Permissions", "Observed permissions · {0}", Convert.ToString((int)mode, 8).PadLeft(4, '0'))
            : string.Empty;
    }

    private static readonly string[] InstallerSizeUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];

    internal static string FormatInstallerSize(decimal bytes, bool includeExactBytes = true)
    {
        var size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < InstallerSizeUnits.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        if (unit == 0)
            return bytes.ToString("N0", CultureInfo.CurrentCulture) + " B";
        return includeExactBytes ? Format("OverviewFileSize", "{0:0.##} {1} ({2:N0} B)", size, InstallerSizeUnits[unit], bytes) :
            string.Format(CultureInfo.CurrentCulture, "{0:0.##} {1}", size, InstallerSizeUnits[unit]);
    }
}
