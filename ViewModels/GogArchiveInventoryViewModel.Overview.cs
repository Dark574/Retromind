using System;
using Retromind.Services.Stores.Itch;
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
    private bool _showLocalArchive;
    private GogArchiveComparison? _lastComparison;
    private string _overviewStatus = string.Empty;
    private string _titleSearch = string.Empty;
    private OverviewFilter? _statusFilter, _localStatusFilter, _platformFilter, _languageFilter;
    private IReadOnlyList<OverviewProductRow> _overviewProducts = [], _visibleProducts = [];
    private ILookup<string, OverviewProductRow> _archiveFamilies = Enumerable.Empty<OverviewProductRow>().ToLookup(row => row.FamilyId);
    private IReadOnlyList<OverviewFilter> _languageOptions = [];
    private OverviewProductRow? _selectedOverviewProduct;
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

    private GogArchiveLocalCheck? LocalArchive => LocalArchiveFor(_overview, _storedChecks, ConfirmedSelectionFor(Root), LatestLocalAttempt);

    private static GogArchiveLocalCheck? LocalArchiveFor(GogArchiveOverview? overview, StoredChecks checks,
        DownloadSettings? selection, GogArchiveLocalCheck? latest) => overview?.CanCompare != true ? null :
        checks.Local is { History.Observation: { } observed } stored && selection != null
            ? new(GogArchiveTarget.Capture(selection), observed.Status, observed.CheckedAt, stored.Findings, overview.Manifest.Assignments.Length)
            : latest is { Status: GogArchiveLocalStatus.Complete or GogArchiveLocalStatus.Partial } report &&
                (report.Overview == null || report.Overview.SameObservedMetadata(overview)) ? report : null;

    public bool HasLocalArchiveCheck => LatestLocalAttempt != null || _storedChecks.Local != null;
    public string LocalArchiveSummary =>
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
        if (report != null && LatestLocalAttempt is { } prior && prior.CheckedAt > report.CheckedAt)
            return;
        if (!ReferenceEquals(report, _lastLocalCheck) && _inventory.CheckStore == null)
            _storedChecks = _storedChecks with { Local = null };
        _lastLocalCheck = report;
        if (successful != null || report?.Status == GogArchiveLocalStatus.Complete)
            _lastSuccessfulLocalCheck = successful ?? report;
        RefreshLocalArchiveCheck();
        RebuildOverview();
        if (show && HasLocalArchiveCheck)
        {
            SelectedArchiveTab = 0;
            ShowLocalArchive = true;
        }
    }

    private void RefreshLocalArchiveCheck()
    {
        OnPropertyChanged(nameof(HasLocalArchiveCheck));
        OnPropertyChanged(nameof(LocalArchiveSummary));
        OnPropertyChanged(nameof(LocalArchiveDetails));
        OnPropertyChanged(nameof(LocalCheckNotice));
        OnPropertyChanged(nameof(ArchiveSummary));
        OnPropertyChanged(nameof(LastSuccessfulLocalCheck));
        OnPropertyChanged(nameof(CanReviewUnassignedArchive));
        RunLocalArchiveCheck?.NotifyCanExecuteChanged();
    }

    public string TitleSearch
    {
        get => _titleSearch;
        set { if (SetProperty(ref _titleSearch, value ?? string.Empty)) FilterOverview(); }
    }

    public IReadOnlyList<OverviewFilter> OverviewStatusOptions { get; } =
        new[] { new OverviewFilter(null, GameArchiveStrings.Get("AllUpdates", "All update statuses")) }
        .Concat(new[] { GogArchiveUpdateStatus.Current, GogArchiveUpdateStatus.UpdateAvailable,
            GogArchiveUpdateStatus.Unchecked }.Select(status => new OverviewFilter(status.ToString(), StatusName(status))))
        .Append(new OverviewFilter(nameof(GogArchiveUpdateStatus.MetadataError), GogArchiveStrings.Get("Updates.FilterFailed", "Check failed")))
        .Append(new OverviewFilter("NotComparable", GogArchiveStrings.Get("Updates.FilterNotComparable", "Not comparable"))).ToArray();
    public IReadOnlyList<OverviewFilter> OverviewLocalOptions { get; } =
        new[] { AllFilter("Manager.AnyLocal", "All local statuses") }
        .Concat(Enum.GetValues<GameArchiveLocalState>().Select(state => new OverviewFilter(state.ToString(), LocalStatusText(state)))).ToArray();
    public IReadOnlyList<OverviewFilter> OverviewPlatformOptions { get; } = new[] { AllFilter("AnyPlatform", "All platforms") }
        .Concat(Enum.GetValues<GogInstallPlatform>().Select(platform => new OverviewFilter(platform.ToString(), platform.ToString())))
        .Append(new OverviewFilter(ItchPlatform.Browser, ItchPlatform.Label(ItchPlatform.Browser)))
        .ToArray();
    public IReadOnlyList<OverviewFilter> OverviewLanguageOptions
    {
        get => _languageOptions;
        private set => SetProperty(ref _languageOptions, value);
    }

    public OverviewFilter? StatusFilter
    {
        get => _statusFilter;
        set => SetArchiveFilter(ref _statusFilter, value);
    }
    public OverviewFilter? LocalStatusFilter
    {
        get => _localStatusFilter;
        set => SetArchiveFilter(ref _localStatusFilter, value);
    }
    public OverviewFilter? PlatformFilter
    {
        get => _platformFilter;
        set => SetArchiveFilter(ref _platformFilter, value);
    }
    public OverviewFilter? LanguageFilter
    {
        get => _languageFilter;
        set => SetArchiveFilter(ref _languageFilter, value);
    }

    private void SetArchiveFilter(ref OverviewFilter? field, OverviewFilter? value,
        [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        var previous = field?.Key;
        if (SetProperty(ref field, value, propertyName) && previous != value?.Key)
            FilterOverview();
    }

    public OverviewProductRow? SelectedOverviewProduct
    {
        get => _selectedOverviewProduct;
        set
        {
            var key = SelectedOverviewGeneration?.Key;
            if (value != null && !_overviewProducts.Contains(value)) return;
            if (!SetProperty(ref _selectedOverviewProduct, value))
                return;
            UpdateInstallerSets(key);
            RefreshLocalProduct();
        }
    }
    public OverviewGenerationRow? SelectedOverviewGeneration
    {
        get => _selectedOverviewGeneration;
        set
        {
            if (value != null && !_selectedInstallerSets.Contains(value))
                return;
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
        var sets = SelectedOverviewProduct is { } product
            ? (SelectedArchiveRow is { IsContext: true } context && ReferenceEquals(context.Product, product)
                ? product.InstallerSets : FilteredInstallerSets(product)) : [];
        if (!_selectedInstallerSets.SequenceEqual(sets))
        {
            SetProperty(ref _selectedInstallerSets, sets, nameof(SelectedInstallerSets));
            OnPropertyChanged(nameof(HasInstallerSets));
        }
        SelectInstallerSet(key);
    }

    private OverviewGenerationRow[] FilteredInstallerSets(OverviewProductRow product)
    {
        var variants = StatusFilter?.Key == null ? null : VisibleOfferVariants(product);
        return product.InstallerSets.Where(row => MatchesInstallerSet(product, row) &&
            (variants == null || variants.Any(variant => variant.Platform == null ||
                row.Platform == variant.Platform.ToString() && row.Language == variant.Language))).ToArray();
    }

    private bool MatchesInstallerSet(OverviewProductRow product, OverviewGenerationRow row) =>
        MatchesInstallerPlatformAndLanguage(row) && MatchesCleanupFilter(product, row);

    private static bool MatchesProductSearch(OverviewProductRow row, string search) =>
        search.Length == 0 || row.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
        row.Family.Contains(search, StringComparison.CurrentCultureIgnoreCase) || row.Id.Contains(search, StringComparison.Ordinal);

    private void SelectInstallerSet(string? key) =>
        SelectedOverviewGeneration = SelectedInstallerSets.FirstOrDefault(row => row.Key == key) ?? DefaultInstallerSet();

    private OverviewGenerationRow? DefaultInstallerSet()
    {
        var variants = SelectedOverviewProduct is { } product ? DisplayedVariants(product) : [];
        return SelectedInstallerSets.FirstOrDefault(row => variants.Any(variant => row.Key == variant.PreferredGeneration))
            ?? SelectedInstallerSets.FirstOrDefault(row => variants.Any(variant =>
                row.Platform == variant.Platform?.ToString() && row.Language == variant.Language))
            ?? SelectedInstallerSets.FirstOrDefault();
    }

    private static OverviewFilter AllFilter(string key, string fallback) => new(null, GogArchiveStrings.Get(key, fallback));

    private bool CanCheckArchive() => !_disposed && !IsTargetLocked && _overview?.CanCompare == true;

    private async Task ReadOverviewAsync(DownloadSettings? settings, string root, CancellationToken ct,
        GogArchiveOverview? observed = null, bool onlyIfIdle = false, ArchiveRemovalPlan? changed = null,
        IReadOnlySet<string>? changedFolders = null)
    {
        var version = ++_overviewReadVersion;
        _overviewReadCancellation?.Cancel();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _overviewReadCancellation = cancellation;
        var token = cancellation.Token;
        try
        {
            var preview = settings == null ? null : await _manifestStore.InventoryAsync(settings, token, observed, _cleanupPreview, changed, changedFolders);
            var stored = await ReadStoredChecksAsync(settings, preview?.Overview, preview?.InstallerPresence ?? GogArchivePresence.Unavailable, token);
            var manifest = preview?.Overview.Manifest ?? new GogArchiveManifestSnapshot(GogArchiveManifestStatus.Unconfirmed);
            OverviewProjection projection;
            GogArchiveComparison? lastComparison;
            while (true)
            {
                if (!Current()) return;
                var revision = _overviewProjectionVersion;
                var previousComparison = _lastComparison;
                var known = _knownUpdates;
                var local = LatestLocalAttempt;
                lastComparison = _overview?.Manifest.ArchiveId != manifest.ArchiveId ||
                    _overview is { } previous && (preview == null || !previous.SameObservedMetadata(preview.Overview, includeDirectoryStamps: false))
                    ? null : previousComparison;
                var comparison = lastComparison is { } result && ReferenceEquals(result.AccountGeneration, _inventory.ComparisonAccountGeneration)
                    ? result : FindKnownArchiveComparison(preview?.Overview, settings);
                var source = CaptureOverviewSource(preview?.Overview, preview, stored, lastComparison, comparison,
                    LocalArchiveFor(preview?.Overview, stored, settings, local), settings);
                var prepareRows = IncludesSource(GameArchiveSource.Gog) && !HasVariantFilters;
                var columns = ArchiveColumns;
                var gameColumns = GameArchiveColumns;
                // Small inventories have a short synchronous projection and
                // avoid the additional worker scheduling cost on opening.
                projection = manifest.Assignments.Length + (lastComparison?.AccountProducts.Count ?? 0) <= 1000
                    ? BuildOverviewProjection(source, columns, gameColumns, prepareRows, token)
                    : await Task.Run(() => BuildOverviewProjection(source, columns, gameColumns, prepareRows, token), token);
                if (!Current()) return;
                if (revision == _overviewProjectionVersion && ReferenceEquals(previousComparison, _lastComparison) &&
                    ReferenceEquals(known, _knownUpdates) && ReferenceEquals(local, LatestLocalAttempt) &&
                    ReferenceEquals(source.AccountGeneration, _inventory.ComparisonAccountGeneration)) break;
                // A provider/check result arrived while the snapshot was built.
                // Re-read that evidence before publishing this still-current inventory.
                stored = await ReadStoredChecksAsync(settings, preview?.Overview, preview?.InstallerPresence ?? GogArchivePresence.Unavailable, token);
            }
            if (_overview?.Manifest.ArchiveId != manifest.ArchiveId)
            {
                _cleanupFeedback = null;
                _manualCleanupOutcome = null;
                _lastAutomaticCleanupFailure = null;
            }
            SetManifest(manifest, resetOverview: false);
            _cleanupPreview = preview;
            _removalIndex = preview == null ? null : Task.Run(() => new GogArchiveManifestStore.RemovalIndex(preview));
            if (manifest.Document?.Removal is { } interrupted)
                SetManualCleanupOutcome(Format("Delete.Pending", "Unfinished removal of {0} · {1}. Select this installer to continue.",
                    interrupted.Receipt?.Assignment.ProductTitle ?? manifest.Assignments.FirstOrDefault(a => a.ProductId == interrupted.Product)?.ProductTitle ?? interrupted.Product,
                    interrupted.Receipt?.VersionLabel ?? interrupted.Binding?.Installer.FileName,
                    interrupted.Progress.Parts.Count(p => p.State == RemovalStep.Removed), interrupted.Progress.Parts.Length));
            _lastComparison = lastComparison;
            _overview = preview?.Overview;
            _storedChecks = stored;
            OnPropertyChanged(nameof(CleanupNotice));
            OnPropertyChanged(nameof(InstallerPresence));
            _archiveOverviewLoaded = true;
            OverviewStatus = _overview?.RequiresRecovery == true
                ? GogArchiveStrings.Get("Manager.PreviousArchiveStatus", "The manifest is missing. Existing package receipts were found.")
                : manifest.Status == GogArchiveManifestStatus.Ready ? string.Empty : Describe(manifest);
            RefreshLocalArchiveCheck();
            if (_disposed || version != _overviewReadVersion || root != Root) return;
            ApplyOverviewProjection(projection);
            RefreshPackageCommands();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !ct.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_overviewReadCancellation, cancellation)) _overviewReadCancellation = null;
        }

        bool Current() => !_disposed && version == _overviewReadVersion && root == Root && !token.IsCancellationRequested &&
            settings == ConfirmedSelectionFor(root) && (!onlyIfIdle || !IsTargetLocked && IsArchiveHome);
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
        _overviewReadVersion++;
        _overviewReadCancellation?.Cancel();
        _overview = null;
        _storedChecks = StoredChecks.Empty;
        _cleanupPreview = null;
        _removalIndex = null;
        ResetRemoval();
        _cleanupFeedback = null;
        _manualCleanupOutcome = null;
        _lastAutomaticCleanupFailure = null;
        OnPropertyChanged(nameof(CleanupNotice));
        OnPropertyChanged(nameof(InstallerPresence));
        _lastComparison = null;
        OverviewStatus = string.Empty;
        RefreshLocalArchiveCheck();
        RebuildOverview();
    }

    private ILookup<string, GogArchiveAdoptionItem> _importVerificationIssues = Array.Empty<GogArchiveAdoptionItem>().ToLookup(item => item.ProductId);

    private sealed record OverviewSource(GogArchiveOverview? Overview, GogArchiveCleanupPreview? Preview,
        StoredChecks Checks, GogArchiveComparison? LastComparison, GogArchiveComparison? Comparison,
        GogArchiveLocalCheck? Local, object AccountGeneration, ILookup<string, GogArchiveAdoptionItem> ImportIssues,
        IReadOnlyList<OverviewProductRow> PreviousProducts, IReadOnlySet<string>? ChangedProducts,
        ILookup<string?, GogArchiveLocalFinding> PreviousFindings);

    private sealed record OverviewProjection(OverviewProductRow[] Products, ILookup<string, OverviewProductRow> Families,
        Dictionary<OverviewProductRow, GameArchiveLocalState> LocalStates, string[] Languages,
        ILookup<string, GogArchiveAdoptionItem> ImportIssues, LocalFindingsProjection? Findings,
        int KnownUpdates, int AffectedProducts, bool HasKnownStatus, bool HasComparedOffers);

    private long _overviewProjectionVersion;
    private long _overviewReadVersion;
    private CancellationTokenSource? _overviewReadCancellation;
    private string[] _gogLanguages = [];

    private OverviewSource CaptureOverviewSource(GogArchiveOverview? overview, GogArchiveCleanupPreview? preview,
        StoredChecks checks, GogArchiveComparison? lastComparison, GogArchiveComparison? comparison,
        GogArchiveLocalCheck? local, DownloadSettings? settings, IReadOnlySet<string>? changedProducts = null) =>
        new(overview, preview, checks, lastComparison, comparison, local, _inventory.ComparisonAccountGeneration,
            changedProducts != null ? _importVerificationIssues : (overview != null && settings != null
                ? _inventory.ReadImportVerificationIssues(settings, overview) : []).ToLookup(item => item.ProductId, StringComparer.Ordinal),
            changedProducts == null ? [] : _overviewProducts, changedProducts, _localByProduct);

    private void RebuildOverview(IReadOnlySet<string>? changedProducts = null)
    {
        var source = CaptureOverviewSource(_overview, _cleanupPreview, _storedChecks, _lastComparison,
            DisplayedComparison, LocalArchive, ConfirmedSelectionFor(Root), changedProducts);
        ApplyOverviewProjection(BuildOverviewProjection(source, ArchiveColumns, GameArchiveColumns,
            IncludesSource(GameArchiveSource.Gog) && !HasVariantFilters, CancellationToken.None));
    }

    // Only the captured metadata and newly constructed, unattached rows are
    // accessed here. Filters, selection and bound collections stay on the UI thread.
    private static OverviewProjection BuildOverviewProjection(OverviewSource source, ImportColumnLayout columns,
        ImportColumnLayout gameColumns, bool prepareRows, CancellationToken ct)
    {
        IReadOnlyDictionary<string, string>? findingOwners = null;
        GogArchiveReceiptIssue[]? unownedIssues = null;
        var assignments = source.Overview?.CanCompare == true ? source.Overview.Manifest.Assignments : [];
        var byId = assignments.ToDictionary(assignment => assignment.ProductId, StringComparer.Ordinal);
        var account = (source.LastComparison?.AccountProducts ?? []).ToDictionary(product => product.Id, StringComparer.Ordinal);
        var receipts = (source.Overview?.Receipts ?? []).ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);
        var cleanup = (source.Preview?.Rows ?? []).ToDictionary(row => row.Previous.GenerationId, StringComparer.Ordinal);
        var comparisons = (source.Comparison?.Variants ?? []).ToLookup(comparison => comparison.ProductId, StringComparer.Ordinal);
        var accountChanged = !ReferenceEquals(source.Checks.AccountGeneration, source.AccountGeneration);
        var issues = source.Overview?.Issues ?? [];
        var singleOwnerByPath = assignments.GroupBy(assignment => assignment.RelativePath, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().ProductId, StringComparer.Ordinal);
        var issuesByProduct = issues.ToLookup(issue => issue.ProductId is { } id && byId.ContainsKey(id) ? id :
            issue.ProductId != null ? null : singleOwnerByPath.GetValueOrDefault(issue.Problem == GogArchiveReceiptProblem.MissingDirectory
                ? issue.RelativePath : RelativeParent(issue.RelativePath)),
            StringComparer.Ordinal);
        if (source.ChangedProducts == null)
        {
            unownedIssues = issuesByProduct[null].ToArray();
            findingOwners = assignments.SelectMany(assignment => assignment.BoundInstallers.Select(reference =>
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

        }
        var importIssues = source.ImportIssues;
        var localCandidates = (source.Local?.Findings ?? []).Where(finding => finding.Assignment != null)
            .ToLookup(finding => finding.Assignment!.ProductId, StringComparer.Ordinal);
        var preceding = source.ChangedProducts != null ? source.PreviousProducts.ToDictionary(row => row.Id, StringComparer.Ordinal) : null;
        var rows = new List<OverviewProductRow>();
        var presenceByProduct = source.Preview?.InstallerPresence ?? GogArchivePresence.Unavailable;
        foreach (var id in byId.Keys.Concat(account.Keys).Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (source.ChangedProducts != null && !source.ChangedProducts.Contains(id) && preceding!.TryGetValue(id, out var existing))
            {
                rows.Add(existing);
                continue;
            }
            var assignment = byId.GetValueOrDefault(id);
            var parent = assignment != null ? assignment.BaseProductId : account[id].BaseProductId;
            var title = Title(id);
            var listed = comparisons[id].ToDictionary(variant => (variant.Platform, variant.Language));
            var stored = source.Checks.Offers[id].ToDictionary(item => (item.Observation.Platform, item.Observation.Language),
                item => accountChanged ? item with { Stale = true, Historical = true } : item);
            var prior = receipts[id].ToLookup(receipt => ((GogInstallPlatform?)receipt.Platform, receipt.Language));
            var presence = presenceByProduct[id].ToArray();
            var missing = GogArchiveOfferBasis.MissingReceiptSets(presence, localCandidates[id]);
            var productComparison = listed.GetValueOrDefault((null, null));
            var storedProduct = stored.GetValueOrDefault((null, null));
            var variants = prior.Select(group => group.Key).Concat(listed.Keys).Concat(stored.Keys)
                .Concat(missing.Select(group => group.Key)).Distinct().Select(key =>
            {
                var matching = stored.GetValueOrDefault(key);
                var cached = storedProduct is { } product && (matching == null || product.Observation.AttemptedAt > matching.Observation.AttemptedAt)
                    ? matching != null && !matching.Historical && matching.Observation.SucceededAt != null
                        ? matching with { Observation = matching.Observation with { AttemptedAt = product.Observation.AttemptedAt,
                            Problem = product.Observation.CheckProblem } }
                        : product
                    : matching;
                var comparison = listed.GetValueOrDefault(key) ?? productComparison;
                if (comparison is { Status: GogArchiveUpdateStatus.UpdateAvailable or GogArchiveUpdateStatus.OfferWithoutReceipt } &&
                    comparison.ObservedOffer is { } offered && cached is { Stale: false, Observation.Status: GogArchiveUpdateStatus.Current } &&
                    cached.Observation.Revision == GogArchiveOfferBasis.Revision(id, offered))
                    comparison = null;
                return new OverviewVariantRow(key.Item1, key.Item2, comparison, prior[key], cached, missing[key].ToArray());
            }).ToList();
            var installers = BuildInstallerSets(id, assignment, variants, cleanup, presence)
                .Where(installer => installer.Receipt is { } receipt
                    ? source.Preview?.RemovedGenerations.Contains(receipt.GenerationId) != true
                    : true)
                .ToArray();
            foreach (var installer in installers)
                if (installer.Receipt is { } receipt)
                    installer.ContentCheck = StoredIntegrityText(receipt, source.Checks);
            var keys = variants.Select(variant => (variant.Platform, variant.Language)).ToHashSet();
            var archivedKeys = prior.Where(group => group.Any(receipt => !receipt.IsFullyRemoved))
                .Select(group => group.Key).Concat(missing.Select(group => group.Key)).ToHashSet();
            foreach (var set in installers.Where(set => !set.HasCompletedRemoval))
                if (Enum.TryParse<GogInstallPlatform>(set.Platform, out var platform))
                {
                    archivedKeys.Add((platform, set.Language));
                    if (keys.Add((platform, set.Language)))
                        variants.Add(new(platform, set.Language, productComparison, [], storedProduct, missing[(platform, set.Language)].ToArray()));
                }
            if (assignment != null)
                variants.RemoveAll(variant => variant.Platform != null && !archivedKeys.Contains((variant.Platform, variant.Language)));
            // Unknown-language historical sets stay in the local installer list, but
            // cannot diminish a confirmed current variant for the same platform.
            variants.RemoveAll(variant => variant.Language == null && variant.Platform != null &&
                !missing.Contains((variant.Platform, variant.Language)) && variants.Any(other => other.Platform == variant.Platform && other.Language != null &&
                    other.Status == GogArchiveUpdateStatus.Current));
            if (variants.Count == 0)
                variants.Add(new(null, null, productComparison, [], storedProduct, missing[(null, null)].ToArray()));
            else if (variants.Any(variant => variant.Platform != null) && !missing.Contains((null, null)) &&
                (productComparison != null || storedProduct != null))
                variants.RemoveAll(variant => variant.Platform == null && variant.Language == null);
            foreach (var installer in installers)
            {
                installer.AutomaticRemovalSuppressed = source.Preview?.Suppressions?.Contains(new(id, new(installer.Source, installer.Name))) == true;
                installer.Presence = installer.Receipt is { } receipt
                    ? presence.FirstOrDefault(set => set.Receipt?.GenerationId == receipt.GenerationId)
                    : presence.FirstOrDefault(set => set.Directory == installer.Reference?.Directory &&
                        set.File == installer.Reference?.FileName);
            }
            rows.Add(new(id, title, assignment?.RelativePath, parent == null ? title : Title(parent), parent ?? id,
                variants.OrderBy(row => row.Platform).ThenBy(row => row.Language, StringComparer.Ordinal).ToArray(), issuesByProduct[id].ToArray(),
                importIssues[id], installers, presence));
        }
        var products = rows.OrderBy(row => row.Family, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.FamilyId, StringComparer.Ordinal).ThenByDescending(row => row.Id == row.FamilyId)
            .ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var families = rows.ToLookup(row => row.FamilyId, StringComparer.Ordinal);
        var findings = source.ChangedProducts == null
            ? BuildLocalFindings(source.Overview, presenceByProduct, source.Local, findingOwners!, unownedIssues!) : null;
        var localByProduct = findings?.ByProduct ?? source.PreviousFindings;
        var states = new Dictionary<OverviewProductRow, GameArchiveLocalState>(products.Length);
        var knownUpdates = 0;
        var affectedProducts = 0;
        var hasKnownStatus = false;
        var hasComparedOffers = false;
        foreach (var product in products)
        {
            ct.ThrowIfCancellationRequested();
            var state = EvaluateLocalState(product, localByProduct[product.Id], source.Checks);
            states.Add(product, state);
            if (product.Registered && state is GameArchiveLocalState.Problem or GameArchiveLocalState.Incomplete) affectedProducts++;
            foreach (var variant in product.Variants)
            {
                if (variant.Status == GogArchiveUpdateStatus.UpdateAvailable) knownUpdates++;
                if (variant.Status != GogArchiveUpdateStatus.Unchecked) hasKnownStatus = true;
                if (variant.Status is GogArchiveUpdateStatus.Current or GogArchiveUpdateStatus.UpdateAvailable or
                    GogArchiveUpdateStatus.NotOffered or GogArchiveUpdateStatus.NotInAccount) hasComparedOffers = true;
            }
            // Prepare the common single-product rows before publishing the
            // snapshot. Family and filtered variants are built with live UI filters.
            if (prepareRows && product.Registered && product.Id == product.FamilyId && families[product.FamilyId].Count() == 1 &&
                product.TableRow == null)
            {
                product.TableRow = new(product, columns, false, false, false, false, product.Variants, state);
                product.TableRow.GameRow(gameColumns);
            }
        }
        var languages = products.SelectMany(row => row.Variants.Select(variant => variant.Language)
            .Concat(row.InstallerSets.Select(set => set.Language))).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return new(products, families, states, languages, source.ImportIssues, findings, knownUpdates, affectedProducts, hasKnownStatus, hasComparedOffers);

        string Title(string id) => byId.GetValueOrDefault(id)?.ProductTitle ?? account.GetValueOrDefault(id)?.Title ?? $"GOG {id}";
    }

    private void ApplyOverviewProjection(OverviewProjection projection)
    {
        _overviewProjectionVersion++;
        var selectedSet = SelectedOverviewGeneration;
        var selectedProduct = SelectedOverviewProduct?.Id;
        _overviewProducts = projection.Products;
        _archiveFamilies = projection.Families;
        _localPresentation = projection.LocalStates;
        _knownArchiveUpdateCount = projection.KnownUpdates;
        _affectedArchiveProductCount = projection.AffectedProducts;
        _hasKnownArchiveStatus = projection.HasKnownStatus;
        _hasComparedArchiveOffers = projection.HasComparedOffers;
        _gogLanguages = projection.Languages;
        _importVerificationIssues = projection.ImportIssues;
        if (projection.Findings is { } findings)
        {
            _localByProduct = findings.ByProduct;
            _unassignedArchiveFindings = findings.Unassigned;
            _archiveProblems = findings.Problems;
            SelectedArchiveFinding = _unassignedArchiveFindings.FirstOrDefault(row => row.Path == SelectedArchiveFinding?.Path) ??
                _unassignedArchiveFindings.FirstOrDefault();
            RebuildArchiveLanguages(deferFilter: true);
        }
        FilterOverview(archiveChanged: true);
        if (selectedSet != null && selectedProduct != null && selectedProduct == SelectedOverviewProduct?.Id)
            SelectReplacementAfterCleanup(selectedSet, selectedProduct);
    }

    private void RebuildArchiveLanguages(bool deferFilter = false)
    {
        var language = LanguageFilter?.Key;
        OverviewLanguageOptions = new[] { AllFilter("AnyLanguage", "All languages") }.Concat(_gogLanguages
            .Concat(_localLanguages).Distinct(StringComparer.Ordinal).Order()
            .Select(value => new OverviewFilter(value, value))).ToArray();
        var next = OverviewLanguageOptions.FirstOrDefault(filter => filter.Key == language) ?? OverviewLanguageOptions[0];
        if (deferFilter) SetProperty(ref _languageFilter, next, nameof(LanguageFilter));
        else LanguageFilter = next;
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
        if (replacement != null && SelectedInstallerSets.FirstOrDefault(row => row.Receipt?.GenerationId == replacement) is { } current)
            SelectedOverviewGeneration = current;
    }

    private bool _hadArchiveFilters, _hadUpdateFilter;

    private void FilterOverview(bool archiveChanged = false)
    {
        if (_hadArchiveFilters && !HasArchiveFilters)
        {
            // The common source filter can hide the GOG presentation while its
            // matching products still describe the previously expanded families.
            if (IncludesSource(GameArchiveSource.Gog))
                _expandedFamilies.UnionWith(ArchiveRows.Where(row => row.HasChildren && row.Indicator == "▾")
                    .Select(row => row.Product.FamilyId));
            else
                _expandedFamilies.UnionWith(OverviewProducts.Where(row => row.Registered && row.Id != row.FamilyId &&
                    (_hadUpdateFilter || !_collapsedFilteredFamilies.Contains(row.FamilyId))).Select(row => row.FamilyId));
        }
        _hadArchiveFilters = HasArchiveFilters;
        _hadUpdateFilter = StatusFilter?.Key == "UpdateAvailable";
        var search = TitleSearch.Trim();
        OverviewProducts = !HasArchiveFilters ? _overviewProducts :
            _overviewProducts.Where(row => MatchesProductSearch(row, search) && MatchesOverviewFilters(row)).ToArray();
        RebuildArchiveTable(archiveChanged);
    }

    private bool MatchesOverviewFilters(OverviewProductRow row)
    {
        if (LocalStatusFilter?.Key is { } local && LocalState(row).ToString() != local)
            return false;
        return VisibleOfferVariants(row).Count != 0;
    }

    private bool HasVariantFilters => StatusFilter?.Key != null || PlatformFilter?.Key != null ||
        LanguageFilter?.Key != null || CleanupFilter?.Key != null;

    internal readonly record struct VariantFilters(string? Status, string? Platform, string? Language, string? Cleanup);

    private VariantFilters CurrentVariantFilters => new(StatusFilter?.Key, PlatformFilter?.Key, LanguageFilter?.Key, CleanupFilter?.Key);

    private IReadOnlyList<OverviewVariantRow> VisibleOfferVariants(OverviewProductRow row)
    {
        if (!HasVariantFilters) return row.Variants;
        var filters = CurrentVariantFilters;
        if (row.FilteredVariants is { } cached && row.VariantFilter == filters) return cached;
        var variants = row.Variants.Where(variant => MatchesVariantFilter(variant) && (CleanupFilter?.Key == null ||
            row.InstallerSets.Any(set => MatchesInstallerSet(row, set) && set.Platform == variant.Platform?.ToString() &&
                set.Language == variant.Language))).ToArray();
        row.VariantFilter = filters;
        return row.FilteredVariants = variants.Length == row.Variants.Count ? row.Variants : variants;
    }

    private bool MatchesInstallerPlatformAndLanguage(OverviewGenerationRow row) =>
        (PlatformFilter?.Key == null || row.Platform == PlatformFilter.Key) &&
        (LanguageFilter?.Key == null || row.Language == LanguageFilter.Key);

    private bool MatchesPlatformAndLanguage(OverviewVariantRow row) =>
        (PlatformFilter?.Key == null || row.Platform?.ToString() == PlatformFilter.Key) &&
        (LanguageFilter?.Key == null || row.Language == LanguageFilter.Key);

    private bool MatchesVariantFilter(OverviewVariantRow row) => MatchesPlatformAndLanguage(row) &&
        (StatusFilter?.Key switch
        {
            null => true,
            nameof(GogArchiveUpdateStatus.MetadataError) => row.HasProviderError,
            "NotComparable" => row.HasNoComparisonBasis,
            var status => row.Status.ToString() == status
        });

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
        internal ArchiveTableRow? TableRow { get; set; }
        internal VariantFilters VariantFilter { get; set; }
        internal IReadOnlyList<OverviewVariantRow>? FilteredVariants { get; set; }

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
            HasProblems = issues.Any(issue => issue.Problem != GogArchiveReceiptProblem.MissingDirectory) ||
                issues.Count != 0 && !presence.Any(set => set.File != null || set.Receipt != null);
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
        internal IReadOnlyList<OverviewGenerationRow> InstallerSets { get; }
        internal IReadOnlyList<GogArchiveInstallerPresence> Presence { get; }
    }

    public sealed class OverviewVariantRow
    {
        internal OverviewVariantRow(GogInstallPlatform? platform, string? language, GogArchiveVariantComparison? comparison,
            IEnumerable<GogArchivePackageReceipt> receipts, StoredOffer? stored = null, IReadOnlyList<string>? missingReceipts = null)
        {
            missingReceipts ??= [];
            Platform = platform;
            Language = language;
            var ordered = receipts.OrderByDescending(receipt => receipt.VerifiedUtc).ToArray();
            Generations = ordered.Select(receipt => new OverviewGenerationRow(receipt)).ToArray();
            var providerChecked = ordered.FirstOrDefault(receipt => !receipt.IsFullyRemoved) is
                { Evidence: GogArchiveReceiptEvidence.Provider, Origin: GogArchiveReceiptOrigin.Adopted or GogArchiveReceiptOrigin.Downloaded } checkedReceipt &&
                checkedReceipt.Cleanup?.HasRemoval != true
                ? checkedReceipt.VerifiedUtc : (DateTimeOffset?)null;
            Status = DisplayOfferStatus(stored != null
                ? stored.Historical || stored.Observation.SucceededAt == null ? GogArchiveUpdateStatus.Unchecked : stored.Observation.Status
                : comparison?.Status ?? GogArchiveUpdateStatus.Unchecked);
            Variant = platform == null ? GogArchiveStrings.Get("OverviewProductOffer", "Product offer") : platform + " · " +
                (language ?? GogArchiveStrings.Get("OverviewUnknown", "Unknown"));
            StatusLabel = StatusName(Status);
            var recordedProblem = stored != null ? stored.Historical ? null : stored.Observation.CheckProblem :
                comparison?.Problem ?? (comparison == null ? null : GogArchiveCheckProblem.Legacy(comparison.Status, ordered.Length != 0));
            var problem = GogArchiveOfferBasis.ApplicableProblem(recordedProblem, missingReceipts.Count != 0);
            HasProviderError = problem?.IsFailure == true;
            HasNoComparisonBasis = missingReceipts.Count != 0 || problem is { IsFailure: false, IsSkipped: false };
            ShortStatus = ShortOffer(Status) with { Attention = ShortOffer(Status).Attention || HasProviderError || HasNoComparisonBasis };
            PreferredGeneration = Status == GogArchiveUpdateStatus.Current
                ? stored != null ? stored.Observation.MatchingGeneration : comparison?.MatchingGeneration : null;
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
            if (stored is { Observation: { } observation })
            {
                if (observation.SucceededAt is { } success)
                    CheckSummary = Format("Manager.LastOfferSuccess", "Last successful comparison {0:g}", success.ToLocalTime());
                if (observation.Version is { Length: > 0 } version)
                    Details += " · " + Format("OverviewOfferVersion", "GOG offers {0}", version);
                if (problem != null && recordedProblem != null && problem == recordedProblem)
                {
                    if (CheckSummary.Length != 0) CheckSummary += " · ";
                    CheckSummary += problem.IsFailure
                        ? Format("Manager.OfferCheckFailed", "Provider check failed {0:g}", observation.AttemptedAt.ToLocalTime())
                        : Format("Manager.OfferCheckAttempt", "Last check {0:g}", observation.AttemptedAt.ToLocalTime());
                }
            }
            else if (comparison is { CheckedAt: { } checkedAt, ObservedOffer: not null })
                CheckSummary = Format("Manager.LastOfferSuccess", "Last successful comparison {0:g}", checkedAt.ToLocalTime());
            else if (comparison == null && providerChecked is { } when)
                Details += " · " + Format("Manager.ProviderEvidenceAt", "Provider evidence recorded {0:g}", when.ToLocalTime());
            if (problem != null)
            {
                if (CheckSummary.Length != 0) CheckSummary += " · ";
                CheckSummary += GogArchiveStrings.DescribeCheckProblem(problem);
            }
            if (missingReceipts.Count != 0)
            {
                if (problem?.Issue != GogArchiveCheckIssue.MissingReceipt)
                    CheckSummary += " · " + GogArchiveStrings.DescribeCheckProblem(new(GogArchiveCheckIssue.MissingReceipt));
                CheckSummary += " · " + string.Join(" / ", missingReceipts);
            }
            if (CheckSummary.Length != 0) Details += " · " + CheckSummary;
            if (problem?.Endpoint is { } endpoint)
                Details += " · " + Format("Manager.OfferCheckEndpoint", "Request: {0}",
                    GogArchiveStrings.Get("Updates.Endpoint." + endpoint, endpoint.ToString()));
            if (problem?.HttpStatus is { } code)
                Details += " · HTTP " + code;
            if (problem != null)
            {
                Details += " · " + Format("Manager.OfferCheckCategory", "Diagnostic code: {0}", problem.Issue);
                if (problem.Field is { } field)
                    Details += " · " + Format("Manager.OfferCheckField", "Metadata field: {0}", GogArchiveStrings.CheckField(field));
                if (problem.ResponseFormat is { } format)
                    Details += " · " + Format("Manager.OfferCheckFormat", "Response format: {0}", GogArchiveStrings.ChecksumFormat(format));
                if (problem.ExpectedBytes is { } expected)
                    Details += " · " + Format("Manager.OfferCheckExpectedBytes", "Expected/limit: {0:N0} bytes", expected);
                if (problem.ObservedBytes is { } observed)
                    Details += " · " + Format("Manager.OfferCheckObservedBytes", "Observed: {0:N0} bytes", observed);
            }
        }

        internal GogInstallPlatform? Platform { get; }
        internal string? Language { get; }
        internal GogArchiveUpdateStatus Status { get; }
        public string Variant { get; }
        internal ShortStatus ShortStatus { get; }
        internal string? PreferredGeneration { get; }
        internal string DisplayVersion { get; }
        internal string VersionDetails { get; }
        internal bool HasProviderError { get; }
        internal bool HasNoComparisonBasis { get; }
        internal string CheckSummary { get; } = string.Empty;
        public string StatusLabel { get; }
        public string TechnicalOffer => Variant + " · " + Details;
        public string Details { get; }
        public IReadOnlyList<OverviewGenerationRow> Generations { get; }
    }

    private static IReadOnlyList<OverviewGenerationRow> BuildInstallerSets(string productId, GogArchiveAssignment? assignment,
        IEnumerable<OverviewVariantRow> variants, Dictionary<string, GogArchiveCleanupRow> cleanup,
        IEnumerable<GogArchiveInstallerPresence> presence)
    {
        var documented = variants.SelectMany(v => v.Generations).ToArray();
        foreach (var row in documented) row.Cleanup = cleanup.GetValueOrDefault(row.Key);
        var files = documented.SelectMany(row => row.Receipt!.Files.Select(file => new GogArchiveInstallerReference(row.Receipt.SourceDirectory, file.RelativePath))).ToHashSet();
        var local = presence.Where(p => p.Receipt == null && p.File != null).ToLookup(p => new GogArchiveInstallerReference(p.Directory, p.File!));
        return documented.Concat((assignment?.BoundInstallers ?? []).Concat(local.Select(group => group.Key)).Distinct()
            .Where(reference => !files.Contains(reference)).Select(reference => new OverviewGenerationRow(reference, productId, assignment?.ProductTitle, local[reference].FirstOrDefault()))).ToArray();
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
            Files = receipt.Files.Select(file => new OverviewInstallerFile(file.RelativePath, file.Size, file.Sha256,
                null,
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

        internal OverviewGenerationRow(GogArchiveInstallerReference reference, string productId, string? title, GogArchiveInstallerPresence? presence)
        {
            Key = productId + "/" + Path.Combine(reference.Directory, reference.FileName);
            ArchiveKey = new(new(GameArchiveSource.Gog, productId), Key);
            Reference = reference;
            Presence = presence;
            Source = reference.Directory;
            Platform = (presence?.Platform ?? (reference.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? GogInstallPlatform.Windows : GogInstallPlatform.Linux)).ToString();
            Language = presence?.Language;
            Version = presence?.Version ?? GogArchiveImportNames.ReadImportName(reference.FileName, title).DisplayVersion ?? UnspecifiedVersion;
            Verification = StatusName(GogArchiveUpdateStatus.NoInstallerProven);
            Files = (presence?.CheckedParts?.AsEnumerable() ?? []).Select(f => new OverviewInstallerFile(f.Key, f.Value?.Size, null, f.Value?.Mode)).ToArray();
            if (Files.Count == 0) Files = [new(reference.FileName, null, null)];
            SizeLabel = Label("SizeUnknown", "Unknown");
        }

        internal GogArchivePackageReceipt? Receipt { get; }
        internal GogArchiveInstallerReference? Reference { get; }
        internal string Key { get; }
        internal GameArchiveSetKey ArchiveKey { get; }
        internal GogArchiveInstallerPresence? Presence { get; set; }
        internal GogArchiveCleanupRow? Cleanup { get; set; }
        internal bool AutomaticRemovalSuppressed { get; set; }
        internal bool HasCompletedRemoval => Receipt?.IsFullyRemoved == true;
        internal bool IsCleanupCandidate => Cleanup?.IsCandidate == true || Cleanup is { CanCheck: true, Replacement: not null, Reason: GogArchiveCleanupReason.RetentionDisabled or GogArchiveCleanupReason.NoCurrentConsent or GogArchiveCleanupReason.AdoptedConsentRequired or GogArchiveCleanupReason.ImportCleanupDisabled };
        internal bool CleanupNeedsAttention => HasCompletedRemoval || Receipt?.RemovalHistory is { RemovedParts.IsEmpty: false } ||
            HasInterruptedCleanup || ProtectionReasons.Any(reason => IsReceiptDifference(reason.Kind)) ||
            Receipt?.Cleanup is { } progress && (progress.Block != GogArchiveCleanupBlock.None ||
                progress.Steps.Any(step => step.State is not (GogArchiveCleanupStepState.Removed or GogArchiveCleanupStepState.Pending))) ||
            Cleanup?.Reason is GogArchiveCleanupReason.InvalidRelationship or GogArchiveCleanupReason.ArchiveChanged or
                GogArchiveCleanupReason.UncertainOutcome or GogArchiveCleanupReason.ReplacementInUse;
        internal bool HasCleanupWorkspace => Receipt?.Cleanup?.Workspace != null;
        public bool HasUncertainCleanup => Cleanup?.Reason == GogArchiveCleanupReason.UncertainOutcome;
        private bool HasInterruptedCleanup => !HasCompletedRemoval && (HasCleanupWorkspace || Receipt?.Cleanup?.Steps.Any(step => step.State == GogArchiveCleanupStepState.Pending) == true);
        private IEnumerable<GogArchivePresenceIssue> ProtectionReasons => Presence?.ReceiptProtection ?? [];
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


            receipt.Cleanup is { } cleanup ? Format("Presentation.CleanupOperation", "Cleanup operation · {0}", cleanup.JobId) : null }
            .Where(line => !string.IsNullOrEmpty(line))) : string.Empty;
        internal bool HasChangedMetadata => ProtectionReasons.Any(reason => reason.Kind is
            GogArchivePresenceIssueKind.ChangedFile or GogArchivePresenceIssueKind.ChangedDirectory);
        public bool InstallerNeedsAttention => ShortInstallerIssue.Length != 0;
        public string ShortInstallerIssue => CleanupInterruption ??
            (HasChangedMetadata ? Label("Changed", "Changed") :
                Presence?.State is GogArchivePresenceState.Missing or GogArchivePresenceState.Incomplete
                    ? Label("Incomplete", "Incomplete") :
                Presence?.State == GogArchivePresenceState.Unassessable ? Label("Problem", "Issue") : string.Empty);
        public string ShortInstallerPresence => ShortInstallerIssue.Length != 0 ? ShortInstallerIssue :
            Presence?.State == GogArchivePresenceState.Complete ? Label("Complete", "Complete") : Label("OfferUnknown", "Unknown");
        public bool HasCleanupDetails => AutomaticRemovalSuppressed || Cleanup?.Replacement != null ||
            Cleanup?.Reason is GogArchiveCleanupReason.UnlinkedReplacement or GogArchiveCleanupReason.UnclearVersionOrder ||
            CleanupNeedsAttention || ProtectionReasons.Any();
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
                     ProtectionReasons.Any(reason => reason.Kind == GogArchivePresenceIssueKind.UnconfirmedMount)))
                    return Label("UnconfirmedCleanupMedium", "The drive has not been confirmed for cleanup.");
                return CleanupNeedsAttention && (Cleanup?.Replacement != null)
                    ? Label("CleanupBlocked", "Review the technical details.") : string.Empty;
            }
        }
        internal string ContextCleanupMessage
        {
            get
            {
                if (AutomaticRemovalSuppressed)
                    return GogArchiveStrings.Get("Cleanup.Reason.OriginalDecisionProtected", "Automatic removal is blocked for this installer.");
                if (HasChangedMetadata)
                    return Label("CleanupChanged", "Installer or folder metadata has changed.");
                if (Cleanup is { Reason: GogArchiveCleanupReason.UnlinkedReplacement or GogArchiveCleanupReason.UnclearVersionOrder } ||
                    Cleanup?.Replacement != null && Cleanup.Reason != GogArchiveCleanupReason.None ||
                    Receipt?.Cleanup is not null && CleanupNeedsAttention)
                    return CleanupSummary ?? BlockedCleanupMessage;
                return BlockedCleanupMessage;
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
                if (kinds.Contains(GogArchivePresenceIssueKind.ChangedFile))
                    lines.Add(GogArchiveStrings.Get("InstallerSet.ChangedFile", "File metadata differs"));
                if (kinds.Contains(GogArchivePresenceIssueKind.ChangedDirectory))
                    lines.Add(GogArchiveStrings.Get("InstallerSet.ChangedDirectory", "Folder identity differs"));
                if ((Presence?.State is not (GogArchivePresenceState.Incomplete or GogArchivePresenceState.Missing)) &&
                    (kinds.Contains(GogArchivePresenceIssueKind.IncompleteSet) || Presence?.MissingParts is { Count: > 0 }))
                    lines.Add(GogArchiveStrings.Get("Presence.Incomplete", "Local installer set incomplete"));
                if (IsCleanupCandidate && !HasUncertainCleanup && !HasInterruptedCleanup)
                    lines.Add(CleanupSummary);
                else if (CleanupNeedsAttention && !HasInterruptedCleanup && !HasUncertainCleanup && !HasCompletedRemoval &&
                    !kinds.Any(IsReceiptDifference))
                    lines.Add(GogArchiveStrings.Get("InstallerSet.ReviewCleanup", "Review cleanup status"));
                return string.Join(" · ", lines.Where(line => !string.IsNullOrEmpty(line)).Distinct());
            }
        }

        public string CleanupDetails => string.Join(Environment.NewLine,
            new[]
            {
                AutomaticRemovalSuppressed ? GogArchiveStrings.Get("Cleanup.Reason.OriginalDecisionProtected", "Automatic removal is blocked for this installer.") : null,
                CleanupInterruption, CleanupSummary
            }
                .Concat(new[] { Receipt?.Cleanup?.Workspace }
                    .OfType<GogCleanupWorkspace>().Select(workspace => Format("Cleanup.PrivateWorkspace",
                        "Remaining files are protected in {0}.", workspace.Progress.Folder)))
                .Concat(DescribeProtection(ProtectionReasons, Name))
                .Where(line => !string.IsNullOrEmpty(line)).Distinct());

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
                if (Cleanup is not { } row || row.Reason == GogArchiveCleanupReason.NoReplacement) return null;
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
                var steps = journal != null ? journal.Steps.AsEnumerable() : [];
                var states = steps.Select(step => (Name: Files[step.Index].Name, Step: step)).ToArray();
                var presence = (Cleanup?.Presence?.AsEnumerable() ?? [])
                    .GroupBy(item => item.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal);
                var removedFiles = (Receipt?.RemovalHistory?.RemovedParts ?? []).Select(index => Files[index].Name);
                var uncertainFiles = Receipt?.RemovalHistory is { UncertainParts.IsDefaultOrEmpty: false } history
                    ? history.UncertainParts.Select(index => Files[index].Name) : [];
                var confirmed = removedFiles.ToArray();
                var uncertain = uncertainFiles.ToArray();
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
