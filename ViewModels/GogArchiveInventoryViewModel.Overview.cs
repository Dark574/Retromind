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
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private GogArchiveOverview? _overview;
    private bool _archiveOverviewLoaded;
    private GogArchiveLocalCheck? _lastLocalCheck;
    private bool _showLocalArchive;
    private GogArchiveComparison? _lastComparison;
    private string _overviewStatus = string.Empty;
    private string _overviewSummary = string.Empty;
    private string _titleSearch = string.Empty;
    private OverviewFilter? _statusFilter, _platformFilter, _languageFilter;
    private IReadOnlyList<OverviewProductRow> _overviewProducts = [], _visibleProducts = [];
    private IReadOnlyList<OverviewFilter> _languageOptions = [];
    private IReadOnlyList<string> _overviewIssues = [];
    private OverviewProductRow? _selectedOverviewProduct;
    private OverviewVariantRow? _selectedOverviewVariant;
    private OverviewGenerationRow? _selectedOverviewGeneration;
    private IReadOnlyList<OverviewGenerationRow> _selectedInstallerSets = [];

    public IAsyncRelayCommand CheckUpdates { get; }
    public IAsyncRelayCommand CheckProductOffer { get; }
    public string OverviewStatus { get => _overviewStatus; private set => SetProperty(ref _overviewStatus, value); }
    public string OverviewSummary { get => _overviewSummary; private set => SetProperty(ref _overviewSummary, value); }
    public IReadOnlyList<OverviewProductRow> OverviewProducts { get => _visibleProducts; private set => SetProperty(ref _visibleProducts, value); }
    public IReadOnlyList<string> OverviewIssues { get => _overviewIssues; private set => SetProperty(ref _overviewIssues, value); }
    public bool HasOverviewIssues => OverviewIssues.Count > 0;
    public IRelayCommand OpenLocalImport { get; }
    public bool ShowLocalArchive
    {
        get => _showLocalArchive;
        set => SetProperty(ref _showLocalArchive, value);
    }

    private GogArchiveLocalCheck? LocalArchive => _lastLocalCheck is { } report &&
        ConfirmedSelectionFor(Root) is { } settings && report.Target == GogArchiveTarget.Capture(settings) ? report : null;

    public bool HasLocalArchiveCheck => LocalArchive != null;
    public string LocalArchiveSummary => LocalArchive is { } report ? GogArchiveStrings.DescribeLocalCheck(report) : string.Empty;
    public bool HasLocalArchiveFindings => LocalArchive?.Findings.Count > 0;
    public bool CanReviewUnassignedArchive => LocalArchive?.Findings.Any(finding => finding.NeedsAssignment) == true;
    public bool CanVerifyLocalArchive => LocalArchive?.Findings.Any(finding =>
        finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate && !finding.NeedsAssignment) == true;
    public IReadOnlyList<string> LocalArchiveFindings => LocalArchive?.Findings.Select(finding =>
        GogArchiveStrings.LocalFinding(finding.Kind) + " · " +
        (finding.Assignment?.ProductTitle is { } title ? title + " · " : string.Empty) + finding.Path).ToArray() ?? [];

    internal void SetLocalArchiveCheck(GogArchiveLocalCheck? report, bool show = false)
    {
        _lastLocalCheck = report;
        RefreshLocalArchiveCheck();
        FilterOverview();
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
        OnPropertyChanged(nameof(HasLocalArchiveFindings));
        OnPropertyChanged(nameof(CanReviewUnassignedArchive));
        OnPropertyChanged(nameof(CanVerifyLocalArchive));
        OnPropertyChanged(nameof(LocalArchiveFindings));
    }

    public string TitleSearch
    {
        get => _titleSearch;
        set { if (SetProperty(ref _titleSearch, value ?? string.Empty)) FilterOverview(); }
    }

    public IReadOnlyList<OverviewFilter> OverviewStatusOptions { get; } = new[] { AllFilter("AnyStatus", "All statuses"),
        new OverviewFilter("Attention", GogArchiveStrings.Attention) }
        .Concat(Enum.GetValues<GogArchiveUpdateStatus>().Select(status => new OverviewFilter(status.ToString(), StatusName(status)))).ToArray();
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
            CheckProductOffer.NotifyCanExecuteChanged();
            RefreshLocalProduct();
        }
    }
    public OverviewVariantRow? SelectedOverviewVariant
    {
        get => _selectedOverviewVariant;
        set
        {
            if (SetProperty(ref _selectedOverviewVariant, value))
            {
                SelectedOverviewGeneration = DefaultInstallerSet();
                RefreshArchiveDownloadCommands();
            }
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
        }
    }

    public IReadOnlyList<OverviewGenerationRow> SelectedInstallerSets => _selectedInstallerSets;

    private void UpdateInstallerSets(string? key)
    {
        var sets = SelectedOverviewProduct is { } product
            ? product.InstallerSets.Where(row => MatchesInstallerSet(product, row, TitleSearch.Trim())).ToArray() : [];
        if (!_selectedInstallerSets.SequenceEqual(sets))
            SetProperty(ref _selectedInstallerSets, sets, nameof(SelectedInstallerSets));
        SelectInstallerSet(key);
    }

    private bool MatchesInstallerSet(OverviewProductRow product, OverviewGenerationRow row, string search) =>
        MatchesOriginalMode(row) && (!IsApprovalMode || MatchesProductSearch(product, search) || MatchesInstallerSearch(row, search)) &&
        (!IsApprovalMode && CleanupFilter?.Key == null || MatchesCleanupFilter(row) && MatchesInstallerPlatformAndLanguage(row));

    private static bool MatchesProductSearch(OverviewProductRow row, string search) =>
        search.Length == 0 || row.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
        row.Family.Contains(search, StringComparison.CurrentCultureIgnoreCase) || row.Id.Contains(search, StringComparison.Ordinal);

    private static bool MatchesInstallerSearch(OverviewGenerationRow row, string search) =>
        row.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
        row.Source.Contains(search, StringComparison.CurrentCultureIgnoreCase);

    private void SelectInstallerSet(string? key) =>
        SelectedOverviewGeneration = SelectedInstallerSets.FirstOrDefault(row => row.Key == key) ?? DefaultInstallerSet();

    private OverviewGenerationRow? DefaultInstallerSet() =>
        SelectedInstallerSets.FirstOrDefault(row => row.Receipt is { } receipt &&
            receipt.Platform == SelectedOverviewVariant?.Platform && receipt.Language == SelectedOverviewVariant?.Language)
        ?? SelectedInstallerSets.FirstOrDefault();

    private static OverviewFilter AllFilter(string key, string fallback) => new(null, GogArchiveStrings.Get(key, fallback));

    private bool CanCheckArchive() => !_disposed && !IsWorking && !IsManifestBusy && _overview?.CanCompare == true;

    private async Task ReadOverviewAsync(DownloadSettings? settings, string root, CancellationToken ct)
    {
        var preview = settings == null ? null : await _manifestStore.PreviewReviewedCleanupAsync(settings, ct);
        if (_disposed || root != Root || ct.IsCancellationRequested || settings != ConfirmedSelectionFor(root))
            return;
        var manifest = preview?.Overview.Manifest ?? new GogArchiveManifestSnapshot(GogArchiveManifestStatus.Unconfirmed);
        if (_overview?.Manifest.ArchiveId != manifest.ArchiveId)
        {
            _lastComparison = null;
            _cleanupFeedback = null;
            _lastAutomaticCleanupFailure = null;
            _originalApprovals.Clear();
            _loadedOriginalVariants.Clear();
            if (_overview?.Manifest.ArchiveId != null) ResetApprovalMode();
        }
        SetManifest(manifest, resetOverview: false);
        _cleanupPreview = preview;
        _overview = preview?.Overview;
        OnPropertyChanged(nameof(CleanupNotice));
        _archiveOverviewLoaded = true;
        OverviewStatus = _overview?.RequiresRecovery == true
            ? GogArchiveStrings.Get("Manager.PreviousArchiveStatus", "The manifest is missing. Existing package receipts were found.")
            : manifest.Status == GogArchiveManifestStatus.Ready ? string.Empty : Describe(manifest);
        RefreshLocalArchiveCheck();
        RebuildOverview();
        ShowPendingOriginalApprovalOffer(settings);
        RefreshPackageCommands();
    }

    private async Task CheckArchiveAsync(string? extraProductId, CancellationToken ct, bool onlySelected = false)
    {
        if (!CanCheckArchive() || _overview is not { } overview || ConfirmedSelectionFor(Root) is not { } settings)
            return;
        var root = Root;
        var previousComparison = onlySelected ? _lastComparison ?? CurrentArchiveUpdates : null;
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
            var result = await _inventory.CompareArchiveAsync(_manifestStore, settings, overview, extraProductId, progress, ct,
                onlySelected: onlySelected);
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
                    Variants = previousComparison.Variants.Where(item => item.ProductId != extraProductId)
                        .Concat(result.Variants).ToArray()
                };
            }
            _lastComparison = sameAccount && result.Status is GogArchiveComparisonStatus.Complete or GogArchiveComparisonStatus.Partial
                ? result : previousComparison;
            RebuildOverview();
            OverviewStatus = ComparisonName(sameAccount ? result.Status : GogArchiveComparisonStatus.AccountChanged);
            if (result.RetryAt is { } retry && sameAccount)
                OverviewStatus += " · " + Format("ComparisonRetryAfter", "Retry after {0:g}", retry.ToLocalTime());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_disposed && root == Root)
            {
                if (!onlySelected)
                    _lastComparison = null;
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
        _loadedOriginalVariants.Clear();
        if (_knownUpdates is { } known &&
            !ReferenceEquals(known.Comparison.AccountGeneration, _inventory.ComparisonAccountGeneration))
            _knownUpdates = null;
        if (_lastComparison is { } result && !ReferenceEquals(result.AccountGeneration, _inventory.ComparisonAccountGeneration))
        {
            _lastComparison = null;
            OverviewStatus = ComparisonName(GogArchiveComparisonStatus.AccountChanged);
        }
        RebuildOverview();
    });

    private void ResetOverview()
    {
        _overview = null;
        _cleanupPreview = null;
        _cleanupFeedback = null;
        _originalApprovals.Clear();
        _loadedOriginalVariants.Clear();
        ResetApprovalMode();
        _lastAutomaticCleanupFailure = null;
        OnPropertyChanged(nameof(CleanupNotice));
        _lastComparison = null;
        OverviewStatus = string.Empty;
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
        var manuals = (_cleanupPreview?.ManualRows ?? []).ToLookup(row => row.Assignment.ProductId, StringComparer.Ordinal);
        var originals = (_cleanupPreview?.OriginalSets ?? []).ToLookup(row => row.Key.ProductId, StringComparer.Ordinal);
        var history = (_cleanupPreview?.Originals ?? []).Where(row => row.Key != null)
            .ToLookup(row => row.Key!.ProductId, StringComparer.Ordinal);
        var comparisons = ((_lastComparison ?? CurrentArchiveUpdates)?.Variants ?? []).ToLookup(comparison => comparison.ProductId, StringComparer.Ordinal);
        var issues = _overview?.Issues ?? [];
        var issuesByPath = issues.Where(item => item.ProductId == null).ToLookup(item =>
            item.Problem == GogArchiveReceiptProblem.MissingDirectory ? item.RelativePath : Path.GetDirectoryName(item.RelativePath) is
                { Length: > 0 } directory ? directory : ".", StringComparer.Ordinal);
        var issuesByProduct = issues.Where(item => item.ProductId != null).ToLookup(item => item.ProductId!, StringComparer.Ordinal);
        var importIssues = (_overview is { } overview && ConfirmedSelectionFor(Root) is { } settings
            ? _inventory.ReadImportVerificationIssues(settings, overview) : []).ToLookup(item => item.ProductId, StringComparer.Ordinal);
        var rows = new List<OverviewProductRow>();
        foreach (var id in byId.Keys.Concat(account.Keys).Concat(originals.Select(group => group.Key)).Distinct(StringComparer.Ordinal))
        {
            var assignment = byId.GetValueOrDefault(id);
            var unbound = originals[id].FirstOrDefault();
            var parent = assignment != null ? assignment.BaseProductId : account.GetValueOrDefault(id)?.BaseProductId ?? unbound?.BaseProductId;
            var title = Title(id);
            var listed = comparisons[id].ToDictionary(variant => (variant.Platform, variant.Language));
            var prior = receipts[id].ToLookup(receipt => ((GogInstallPlatform?)receipt.Platform, receipt.Language));
            var variants = prior.Select(group => group.Key).Concat(listed.Keys).Distinct().Select(key =>
                new OverviewVariantRow(key.Item1, key.Item2, listed.GetValueOrDefault(key), prior[key], RefreshArchiveDownloadCommands)).ToList();
            if (variants.Count == 0)
                variants.Add(new(null, null, new(id, null, null, assignment == null ? GogArchiveUpdateStatus.NotRegistered :
                    GogArchiveUpdateStatus.NoInstallerProven), []));
            var installers = BuildInstallerSets(id, assignment, variants, cleanup, manuals[id], originals[id], history[id])
                .Where(installer => installer.Receipt is { } receipt
                    ? _cleanupPreview?.RemovedGenerations.Contains(receipt.GenerationId) != true
                    : installer.Reference is not { } reference || _cleanupPreview?.RemovedOriginals.Contains(new(id, reference)) != true)
                .ToArray();
            foreach (var installer in installers)
                installer.Approval = !installer.HasCompletedRemoval && installer.Original is { } original
                    ? _originalApprovals.GetValueOrDefault(original.Key) : null;
            var problems = issuesByProduct[id].Concat(assignment == null ? [] : issuesByPath[assignment.RelativePath]).ToArray();
            rows.Add(new(id, title, assignment?.RelativePath, parent == null ? title : Title(parent), parent ?? id,
                variants.OrderBy(row => row.Platform).ThenBy(row => row.Language, StringComparer.Ordinal).ToArray(), problems,
                importIssues[id], installers));
        }
        _overviewProducts = rows.OrderBy(row => row.Family, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.FamilyId, StringComparer.Ordinal).ThenByDescending(row => row.Id == row.FamilyId)
            .ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var language = LanguageFilter?.Key;
        OverviewLanguageOptions = new[] { AllFilter("AnyLanguage", "All languages") }.Concat(rows
            .SelectMany(row => row.Variants.Select(variant => variant.Language).Concat(row.InstallerSets.Select(set => set.Language)))
            .OfType<string>().Distinct(StringComparer.Ordinal).Order()
            .Select(value => new OverviewFilter(value, value))).ToArray();
        LanguageFilter = OverviewLanguageOptions.FirstOrDefault(filter => filter.Key == language) ?? OverviewLanguageOptions[0];
        OverviewIssues = issues.Select(DescribeIssue).ToArray();
        OnPropertyChanged(nameof(HasOverviewIssues));
        OverviewSummary = _overview?.CanCompare == true ? Format("OverviewSummary",
            "{0} registered products · {1} updateable variants · {2} historical or unclear entries · {3} metadata problems",
            byId.Count, rows.Sum(row => row.Variants.Count(variant => variant.Status == GogArchiveUpdateStatus.UpdateAvailable)),
            rows.Where(row => row.Registered).Sum(row => row.Variants.Count(variant => variant.Status is GogArchiveUpdateStatus.Historical
                or GogArchiveUpdateStatus.NoInstallerProven or GogArchiveUpdateStatus.Unverifiable or GogArchiveUpdateStatus.PossibleChange
                or GogArchiveUpdateStatus.Ambiguous or GogArchiveUpdateStatus.OfferWithoutReceipt)), issues.Count) : string.Empty;
        FilterOverview();
        if (selectedSet != null && selectedProduct != null && selectedProduct == SelectedOverviewProduct?.Id)
            SelectReplacementAfterCleanup(selectedSet, selectedProduct);

        string Title(string id) => byId.GetValueOrDefault(id)?.ProductTitle ?? account.GetValueOrDefault(id)?.Title ??
            originals[id].FirstOrDefault()?.Title ?? $"GOG {id}";
    }

    private void SelectReplacementAfterCleanup(OverviewGenerationRow previous, string productId)
    {
        if (_cleanupPreview is not { } preview) return;
        string? replacement = null;
        if (previous.Receipt is { } receipt && preview.RemovedGenerations.Contains(receipt.GenerationId))
            replacement = preview.Overview.Receipts.FirstOrDefault(row => row.GenerationId == receipt.GenerationId)?.Cleanup?.Replacement;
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
        OverviewProducts = _overviewProducts.Where(row => (MatchesProductSearch(row, search) ||
            IsApprovalMode && row.InstallerSets.Any(set => MatchesInstallerSearch(set, search))) &&
            MatchesOverviewFilters(row, search)).ToArray();
        FilteredOriginals = IsApprovalMode
            ? OverviewProducts.SelectMany(product => product.InstallerSets.Where(row => MatchesInstallerSet(product, row, search)))
                .Select(row => row.Approval).OfType<OriginalApprovalRow>().ToArray() : [];
        RefreshArchiveDownloadCommands();
        SelectedOverviewProduct = OverviewProducts.FirstOrDefault(row => row.Id == selected) ?? OverviewProducts.FirstOrDefault();
        if (SelectedOverviewProduct?.Variants.FirstOrDefault(MatchesVariantFilter) is { } match &&
            (SelectedOverviewVariant == null || !MatchesVariantFilter(SelectedOverviewVariant)))
            SelectedOverviewVariant = match;
        RebuildArchiveTable();
        UpdateInstallerSets(SelectedOverviewGeneration?.Key);
        RefreshOriginalApprovalCommands();
    }

    private bool MatchesOverviewFilters(OverviewProductRow row, string search)
    {
        if (IsApprovalMode || CleanupFilter?.Key != null)
            return row.InstallerSets.Any(set => MatchesInstallerSet(row, set, search)) &&
                (StatusFilter?.Key == null || row.Variants.Any(variant => variant.Status.ToString() == StatusFilter.Key) ||
                    StatusFilter.Key == "Attention" && HasAttention(row) ||
                    StatusFilter.Key == nameof(GogArchiveUpdateStatus.MetadataError) && row.HasProblems);
        return row.Variants.Any(MatchesVariantFilter) || row.Variants.Any(MatchesPlatformAndLanguage) &&
            (StatusFilter?.Key == "Attention" && HasAttention(row) ||
                StatusFilter?.Key == nameof(GogArchiveUpdateStatus.MetadataError) && row.HasProblems);
    }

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
        internal OverviewProductRow(string id, string title, string? folder, string family, string familyId,
            IReadOnlyList<OverviewVariantRow> variants, IReadOnlyList<GogArchiveReceiptIssue> issues,
            IEnumerable<GogArchiveAdoptionItem> importIssues, IReadOnlyList<OverviewGenerationRow> installerSets)
        {
            Id = id;
            Title = title;
            Registered = folder != null;
            Folder = folder ?? StatusName(GogArchiveUpdateStatus.NotRegistered);
            Family = family;
            FamilyId = familyId;
            Variants = variants;
            InstallerSets = installerSets;
            HasProblems = issues.Count > 0;
            Summary = string.Join(" · ", variants.Select(row => row.StatusLabel).Concat(HasProblems ?
                [StatusName(GogArchiveUpdateStatus.MetadataError)] : []).Distinct());
            Problems = string.Join(Environment.NewLine, issues.Select(DescribeIssue));
            VerificationFindings = string.Join(Environment.NewLine + Environment.NewLine,
                importIssues.Select(item => item.Source + " · " + DescribeAdoptionResult(item)).Distinct());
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
        public bool Registered { get; }
        public IReadOnlyList<OverviewVariantRow> Variants { get; }
        internal IReadOnlyList<OverviewGenerationRow> InstallerSets { get; }
    }

    public sealed class OverviewVariantRow : ViewModelBase
    {
        private readonly Action? _markChanged;
        private bool _marked;

        internal GogArchiveUpdatePlan? Plan { get; }
        public bool CanQueue => Plan?.Offer.GroupId is { Length: > 0 };
        public bool CanMarkUpdate => CanQueue && Plan?.Kind == GogArchivePlanKind.ReplaceDifferentPackage;
        public bool Marked
        {
            get => _marked;
            set
            {
                if (SetProperty(ref _marked, value && CanMarkUpdate))
                    _markChanged?.Invoke();
            }
        }

        internal OverviewVariantRow(GogInstallPlatform? platform, string? language, GogArchiveVariantComparison? comparison,
            IEnumerable<GogArchivePackageReceipt> receipts, Action? markChanged = null)
        {
            _markChanged = markChanged;
            Plan = comparison?.Plan;
            Platform = platform;
            Language = language;
            var ordered = receipts.OrderByDescending(receipt => receipt.VerifiedUtc).ToArray();
            Generations = ordered.Select(receipt => new OverviewGenerationRow(receipt)).ToArray();
            var providerChecked = ordered.FirstOrDefault(receipt => !receipt.IsFullyRemoved) is
                { Evidence: GogArchiveReceiptEvidence.Provider, Origin: GogArchiveReceiptOrigin.Adopted or GogArchiveReceiptOrigin.Downloaded } checkedReceipt &&
                checkedReceipt.Cleanup?.HasRemoval != true
                ? checkedReceipt.VerifiedUtc : (DateTimeOffset?)null;
            Status = comparison?.Status ?? (providerChecked.HasValue ? GogArchiveUpdateStatus.Current :
                language == null ? GogArchiveUpdateStatus.Historical : GogArchiveUpdateStatus.Unchecked);
            Variant = platform == null ? GogArchiveStrings.Get("OverviewProductOffer", "Product offer") : platform + " · " +
                (language ?? GogArchiveStrings.Get("OverviewUnknown", "Unknown"));
            StatusLabel = StatusName(Status);
            Details = StatusLabel;
            if (comparison?.CurrentVersion is { Length: > 0 } current)
                Details += " · " + Format("OverviewOfferVersion", "GOG offers {0}", current);
            if (comparison == null && providerChecked is { } when)
                Details += " · " + Format("OverviewProviderChecked", "Checked against GOG on {0:g}", when.ToLocalTime());
        }

        internal GogInstallPlatform? Platform { get; }
        internal string? Language { get; }
        internal GogArchiveUpdateStatus Status { get; }
        public string Variant { get; }
        public string StatusLabel { get; }
        public string Details { get; }
        public IReadOnlyList<OverviewGenerationRow> Generations { get; }
    }

    private static IReadOnlyList<OverviewGenerationRow> BuildInstallerSets(string productId, GogArchiveAssignment? assignment,
        IEnumerable<OverviewVariantRow> variants, Dictionary<string, GogArchiveCleanupRow> cleanup,
        IEnumerable<GogArchiveManualCleanupRow> manualRows, IEnumerable<GogOriginalSet> originals,
        IEnumerable<GogOriginalCleanupStatus> history)
    {
        var documented = variants.SelectMany(v => v.Generations).ToArray();
        var manualByGeneration = manualRows.Where(r => r.Previous != null).ToLookup(r => r.Previous!.GenerationId);
        var generationIds = documented.Select(row => row.Receipt!.GenerationId).ToHashSet(StringComparer.Ordinal);
        var originalByGeneration = originals.ToLookup(r =>
            (r.Generation ?? r.Decision?.Generation) is { } id && generationIds.Contains(id) ? id : null);
        var historyByGeneration = history.ToLookup(r => r.Generation);
        foreach (var row in documented)
        {
            var id = row.Receipt!.GenerationId;
            row.Cleanup = cleanup.GetValueOrDefault(id);
            row.Manual = manualByGeneration[id].FirstOrDefault();
            row.Original = originalByGeneration[id].FirstOrDefault();
            row.History = historyByGeneration[id].ToArray();
        }
        var documentedFiles = documented.SelectMany(row => row.Receipt!.Files.Select(file =>
            new GogArchiveInstallerReference(row.Receipt.SourceDirectory, file.RelativePath))).ToHashSet();
        var unrecorded = manualRows.Where(row => row.Previous == null).ToLookup(row => row.Installer);
        var local = originalByGeneration[null].ToLookup(row => row.Key.Installer);
        var journals = historyByGeneration[null].ToLookup(row => row.Key!.Installer);
        return documented.Concat((assignment?.BoundInstallers ?? []).Concat(local.Select(group => group.Key))
            .Concat(journals.Select(group => group.Key)).Distinct().Where(reference => !documentedFiles.Contains(reference))
            .Select(reference => new OverviewGenerationRow(reference, productId, assignment?.ProductTitle,
                local[reference].FirstOrDefault(), unrecorded[reference].FirstOrDefault(), journals[reference].ToArray()))).ToArray();
    }

    public sealed class OverviewGenerationRow
    {
        internal OverviewGenerationRow(GogArchivePackageReceipt receipt)
        {
            Receipt = receipt;
            Key = receipt.GenerationId;
            Source = receipt.SourceDirectory;
            Platform = receipt.Platform.ToString();
            Language = receipt.Language;
            Version = GetDisplayVersion(receipt);
            Files = receipt.Files.Select(file => new OverviewInstallerFile(file.RelativePath, file.Size, file.Sha256)).ToArray();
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
            GogArchiveManualCleanupRow? manual, IReadOnlyList<GogOriginalCleanupStatus> history)
        {
            Key = productId + "/" + Path.Combine(reference.Directory, reference.FileName);
            Reference = reference;
            Original = original;
            Manual = manual;
            History = history;
            Source = reference.Directory;
            Platform = (original?.Platform ?? (reference.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? GogInstallPlatform.Windows : GogInstallPlatform.Linux)).ToString();
            Language = original?.ProvenVariant?.Language ?? original?.Decision?.Variant?.Language;
            Version = original?.Version ?? manual?.Version ??
                GogArchiveImportNames.ReadImportName(reference.FileName, title).DisplayVersion ?? UnspecifiedVersion;
            Verification = StatusName(GogArchiveUpdateStatus.NoInstallerProven);
            var files = original?.Parts.Select(file => new OverviewInstallerFile(file.Name, file.Stamp.Size, file.Sha256)) ??
                manual?.Files.Select(file => new OverviewInstallerFile(file.Name, file.Stamp.Size, null));
            Files = files?.ToArray() ?? [];
            if (Files.Count == 0)
                Files = history.SelectMany(row => row.Files ?? []).Append(reference.FileName).Distinct(StringComparer.Ordinal)
                    .Select(name => new OverviewInstallerFile(name, null, null)).ToArray();
            if (Files.Count > 1 && Files.All(file => file.Bytes.HasValue))
                TotalSize = Format("OverviewTotalSize", "Total size · {0}", FormatInstallerSize(Files.Sum(file => (decimal)file.Bytes!.Value)));
        }

        internal GogArchivePackageReceipt? Receipt { get; }
        internal GogArchiveInstallerReference? Reference { get; }
        internal string Key { get; }
        internal GogOriginalSet? Original { get; set; }
        public OriginalApprovalRow? Approval { get; internal set; }
        internal GogArchiveCleanupRow? Cleanup { get; set; }
        internal GogArchiveManualCleanupRow? Manual { get; set; }
        internal IReadOnlyList<GogOriginalCleanupStatus> History { get; set; } = [];
        internal bool HasCompletedRemoval => Receipt?.IsFullyRemoved == true || History.Any(row => row.State == "Cleaned");
        internal bool IsCleanupCandidate => Manual != null || Cleanup?.IsCandidate == true || CanApproveRemoval(Cleanup) ||
            History.Any(row => row.State == "Pending" && row.RetryRevision.HasValue);
        internal bool CleanupNeedsAttention => HasCompletedRemoval || CanApproveRemoval(Cleanup) || History.Any(row => row.State == "Protected") ||
            Cleanup?.Previous.Cleanup is { } progress && (progress.Block != GogArchiveCleanupBlock.None ||
                progress.Steps.Any(step => step.State is not (GogArchiveCleanupStepState.Removed or GogArchiveCleanupStepState.Pending))) ||
            Cleanup?.Reason is GogArchiveCleanupReason.InvalidRelationship or GogArchiveCleanupReason.ArchiveChanged;
        public string Name => Files.FirstOrDefault(file => !file.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))?.Name ?? Files[0].Name;
        public string Source { get; }
        public string Platform { get; }
        public string? Language { get; }
        public string Variant => string.Join(" · ", new[] { Version, Platform, Language }.Where(value => !string.IsNullOrEmpty(value)));
        public string ApprovalStatus => Approval?.Status ?? string.Empty;
        public string CleanupSummary
        {
            get
            {
                if (HasCompletedRemoval) return GogArchiveStrings.Get("Cleanup.RemovedFilesPresent", "Review file path after cleanup");
                if (Manual != null && History.All(row => row.State == "Waiting"))
                    return GogArchiveStrings.Get("Cleanup.ManualCandidate", "Review for manual removal");
                if (History.Count > 0) return string.Join(Environment.NewLine, History.Select(row =>
                    GogArchiveStrings.Get("Original.Cleanup." + row.State, row.State) +
                    (row.Reason == null ? string.Empty : " · " + GogArchiveStrings.Get(row.Reason, row.Reason))).Distinct());
                if (Manual != null) return GogArchiveStrings.Get("Cleanup.ManualCandidate", "Review for manual removal");
                if (Cleanup is not { } row) return string.Empty;
                if (row.Previous.Cleanup is { Block: not GogArchiveCleanupBlock.None } progress)
                    return GogArchiveStrings.Get("Cleanup.Block." + progress.Block, progress.Block.ToString());
                var message = GogArchiveStrings.Get("Cleanup.Status." + row.Status, row.Status.ToString());
                return row.Reason == GogArchiveCleanupReason.None ? message :
                    message + " · " + GogArchiveStrings.Get("Cleanup.Reason." + row.Reason, row.Reason.ToString());
            }
        }
        public IReadOnlyList<string> CleanupSteps
        {
            get
            {
                var journal = Cleanup?.Previous.Cleanup;
                var steps = journal != null ? journal.Steps.AsEnumerable() : History.SelectMany(row => row.Progress?.Steps ?? []);
                return steps.Select(step => (step.OriginalFile ?? Files[step.Index].Name) + " · " +
                    GogArchiveStrings.Get("Cleanup.Step." + step.State, step.State.ToString()) +
                    (step.Failure == GogArchiveCleanupFailure.None ? string.Empty : " · " +
                        GogArchiveStrings.Get("Cleanup.Failure." + step.Failure, step.Failure.ToString()))).Distinct().ToArray();
            }
        }
        public bool HasCleanupSteps => CleanupSteps.Count != 0;
        public string Version { get; }
        public string Verification { get; }
        public string Management { get; } = string.Empty;
        public IReadOnlyList<OverviewInstallerFile> Files { get; }
        public string? TotalSize { get; }
    }

    public sealed record OverviewInstallerFile(string Name, long? Bytes, string? Sha256)
    {
        public string Size => Bytes is { } size ? FormatInstallerSize(size) : string.Empty;
    }

    private static readonly string[] InstallerSizeUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];

    private static string FormatInstallerSize(decimal bytes, bool includeExactBytes = true)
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
