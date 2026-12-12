using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private readonly HashSet<string> _expandedFamilies = new(StringComparer.Ordinal);
    private IReadOnlyList<ArchiveTableRow> _archiveRows = [];
    private ArchiveTableRow? _selectedArchiveRow;
    private bool _updatingArchiveRows;
    private GogArchiveOfferSnapshot? _knownUpdates;

    private readonly HashSet<GogOriginalKey> _newOriginals = [];
    private string? _originalArchiveId;

    internal void RememberOriginalAssignments(string? archiveId, IEnumerable<GogArchiveImportChoice> choices)
    {
        if (_originalArchiveId != archiveId) _newOriginals.Clear();
        _originalArchiveId = archiveId;
        foreach (var choice in choices)
        {
            if (choice.Installer == null) continue;
            if (choice.PreviousProductId is { } previous && (choice.Remove || previous != choice.Assignment.ProductId))
                _newOriginals.Remove(new(previous, choice.Installer.Reference));
            if (!choice.Remove && choice.PreviousProductId != choice.Assignment.ProductId)
                _newOriginals.Add(new(choice.Assignment.ProductId, choice.Installer.Reference));
        }
    }

    internal bool HasOriginalOffer => _newOriginals.Count > 0 &&
        _originalArchiveId is { } id && ConfirmedSelectionFor(Root) is { } settings &&
        GogArchiveVolume.TryReadConfirmedIdentity(settings, out var token, out _) && token == id && settings.CleanupConsentFor(id) != null;

    internal async Task<bool> FinishOriginalImportAsync()
    {
        if (!HasOriginalOffer)
        {
            _newOriginals.Clear();
            return false;
        }
        var scope = _newOriginals.ToHashSet();
        _newOriginals.Clear();
        if (LoadAssignments.IsRunning && LoadAssignments.ExecutionTask is { } pending) await pending;
        else if (LoadAssignments.CanExecute(null)) await LoadAssignments.ExecuteAsync(null);
        return !_disposed && EnterOriginalApprovalMode(PendingOriginals(scope));
    }

    public IRelayCommand BackToArchive { get; private set; } = null!;
    public IRelayCommand OpenRecovery { get; private set; } = null!;
    public IRelayCommand DownloadInstaller { get; private set; } = null!;
    public IRelayCommand<ArchiveTableRow> DownloadProductInstaller { get; private set; } = null!;
    public IAsyncRelayCommand<ArchiveTableRow> CompareProductInstallers { get; private set; } = null!;
    public IRelayCommand ToggleDlcGroup { get; private set; } = null!;
    public ImportColumnLayout ArchiveColumns { get; } = new() { Status = new(1.6, GridUnitType.Star) };
    public bool IsArchiveHome => SelectedArchiveTab == 0;
    private int _selectedArchiveTab;
    public int SelectedArchiveTab
    {
        get => _selectedArchiveTab;
        set { if (SetProperty(ref _selectedArchiveTab, value)) RefreshArchiveNavigation(); }
    }
    public bool IsImportPage => SelectedArchiveTab == 2;
    public bool IsRecoveryPage => SelectedArchiveTab == 5;
    public bool IsProviderVerificationPage => SelectedArchiveTab == 6;
    public bool ShowInitialArchiveLoading => IsArchiveHome && !_archiveOverviewLoaded;
    public bool ShowArchiveStatus => _archiveOverviewLoaded && !ShowArchiveTable;
    public bool ShowArchiveTable => _overview?.Manifest.Status == GogArchiveManifestStatus.Ready;
    public string ArchiveStatusTitle => _overview is { Manifest.Status: GogArchiveManifestStatus.Missing, RequiresRecovery: false }
        ? GogArchiveStrings.SetupTitle : DownloadStrings.Archive;
    public bool CanReloadUnavailableArchive => _overview?.Manifest.Status is GogArchiveManifestStatus.VolumeMissing or
        GogArchiveManifestStatus.VolumeDifferent or GogArchiveManifestStatus.Unavailable;
    public int RegisteredArchiveProducts => _overview?.Manifest.Status == GogArchiveManifestStatus.Ready
        ? _overview.Manifest.Assignments.Length : 0;
    public int KnownArchiveUpdates => CurrentArchiveUpdates?.Variants.Count(row => row.Status == GogArchiveUpdateStatus.UpdateAvailable) ?? 0;
    public int ArchiveAttentionCount => _overviewProducts.Count(row => row.Registered && HasAttention(row)) +
        UnassignedArchiveFindings.Count;
    public string ArchiveTotals
    {
        get
        {
            var products = RegisteredArchiveProducts;
            return products == 1
                ? Format("Manager.TotalsSingular", "{0} product · {1} installer updates · {2} need attention",
                    products, KnownArchiveUpdates, ArchiveAttentionCount)
                : Format("Manager.Totals", "{0} products · {1} installer updates · {2} need attention",
                    products, KnownArchiveUpdates, ArchiveAttentionCount);
        }
    }
    public string ArchiveCleanupPolicy => _settings().GogRetention == GogInstallerRetention.RemoveSuperseded
        ? GogArchiveStrings.CleanupRemove : GogArchiveStrings.CleanupKeep;
    public string ArchiveSetupError => _overview?.Manifest is
        { Status: not (GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing or GogArchiveManifestStatus.Unconfirmed) } manifest
        ? Describe(manifest) : string.Empty;
    public string ArchiveSetupNotice => _overview?.RequiresRecovery == true
        ? GogArchiveStrings.Get("Manager.PreviousArchive", "Package receipts exist without a manifest. Restore the archive metadata to continue.")
        : _overview?.Manifest.Status switch
        {
            GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing =>
                GogArchiveStrings.Get("Manager.Setup", "Import installers already on disk or download installers from your GOG account."),
            GogArchiveManifestStatus.VolumeMissing or GogArchiveManifestStatus.VolumeDifferent =>
                GogArchiveStrings.Get("Manager.Reconnect", "Connect the confirmed archive drive. The overview will be available after reloading."),
            GogArchiveManifestStatus.Unavailable =>
                GogArchiveStrings.Get("Manager.RetryAccess", "Check that the archive folder is accessible and reload the overview."),
            GogArchiveManifestStatus.Recoverable or GogArchiveManifestStatus.Damaged or GogArchiveManifestStatus.Conflict or
                GogArchiveManifestStatus.ArchiveMismatch or GogArchiveManifestStatus.UnsupportedVersion =>
                GogArchiveStrings.Get("Manager.RecoverFirst", "Review the archive metadata and the available recovery options."),
            _ => GogArchiveStrings.Get("Manager.Configure", "Configure and confirm the archive folder in Download settings.")
        };

    public IReadOnlyList<ArchiveTableRow> ArchiveRows
    {
        get => _archiveRows;
        private set => SetProperty(ref _archiveRows, value);
    }

    public ArchiveTableRow? SelectedArchiveRow
    {
        get => _selectedArchiveRow;
        set
        {
            if (_updatingArchiveRows || !SetProperty(ref _selectedArchiveRow, value))
                return;
            SelectedOverviewProduct = value?.Product;
            RefreshLocalProduct();
        }
    }

    public string SelectedLocalStatus => SelectedOverviewProduct is not { } row ? string.Empty :
        LocalArchive is { } report ? (FindingsFor(row).Any() ? GogArchiveStrings.Attention :
            report.Status == GogArchiveLocalStatus.Complete
                ? GogArchiveStrings.Get("Manager.NoLocalFinding", "No finding for this product in the last local check.")
                : GogArchiveStrings.Get("Manager.LocalUncertain", "The last local check did not establish the status for this product."))
            : GogArchiveStrings.Get("Manager.NoLocalCheck", "Run the library check to see local findings.");
    public IReadOnlyList<ArchiveFindingRow> SelectedLocalFindings => SelectedOverviewProduct is { } row
        ? FindingsFor(row).Select(DescribeFinding).ToArray() : [];
    public IReadOnlyList<ArchiveFindingRow> UnassignedArchiveFindings => LocalArchive?.Findings
        .Where(finding => finding.Kind is GogArchiveLocalFindingKind.UnassignedDirectory or GogArchiveLocalFindingKind.Unreadable ||
            finding.NeedsAssignment && finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate)
        .Select(DescribeFinding).ToArray() ?? [];
    public bool HasUnassignedArchiveFindings => UnassignedArchiveFindings.Count != 0;
    public bool SelectedNeedsImport => SelectedOverviewProduct is { } row && FindingsFor(row).Any(finding => finding.NeedsAssignment);
    public bool SelectedCanVerify => SelectedOverviewProduct is { } row && FindingsFor(row).Any(finding => !finding.NeedsAssignment &&
        finding.Kind is GogArchiveLocalFindingKind.InstallerCandidate or GogArchiveLocalFindingKind.ChangedInstaller);

    private GogArchiveComparison? CurrentArchiveUpdates => _knownUpdates is { } snapshot && _overview is { } current &&
        ReferenceEquals(snapshot.Comparison.AccountGeneration, _inventory.ComparisonAccountGeneration) &&
        snapshot.Settings == ConfirmedSelectionFor(Root) &&
        snapshot.Overview.ManifestStamp == current.ManifestStamp &&
        snapshot.Overview.Manifest.ArchiveId == current.Manifest.ArchiveId &&
        snapshot.Overview.Receipts.Select(receipt => receipt.GenerationId).ToHashSet(StringComparer.Ordinal)
            .SetEquals(current.Receipts.Select(receipt => receipt.GenerationId)) ? snapshot.Comparison : null;

    private void ConfigureArchiveManager(Action<string?, GogArchiveOfferSnapshot?>? download)
    {
        BackToArchive = new AsyncRelayCommand(async () =>
        {
            if (IsImportPage && await FinishOriginalImportAsync()) return;
            SelectedArchiveTab = 0;
            if (LoadAssignments.IsRunning && LoadAssignments.ExecutionTask is { } pending) await pending;
            else if (LoadAssignments.CanExecute(null)) await LoadAssignments.ExecuteAsync(null);
        }, () => !IsImportPage || !SaveAndVerifyImport.IsRunning && !SaveImportAssignments.IsRunning);
        SaveAndVerifyImport.PropertyChanged += (_, _) => BackToArchive.NotifyCanExecuteChanged();
        SaveImportAssignments.PropertyChanged += (_, _) => BackToArchive.NotifyCanExecuteChanged();
        OpenRecovery = new RelayCommand(() => SelectedArchiveTab = 5);
        void Download(string? productId)
        {
            var known = _lastComparison is { } comparison && _overview is { } overview &&
                ConfirmedSelectionFor(Root) is { } settings ? new GogArchiveOfferSnapshot(settings, overview, comparison) : _knownUpdates;
            download?.Invoke(productId, known);
        }
        DownloadInstaller = new RelayCommand(() => Download(SelectedArchiveRow?.Product.Id), () => download != null && CanCheckArchive());
        DownloadProductInstaller = new RelayCommand<ArchiveTableRow>(row =>
        {
            if (CanDownloadProduct(row))
                Download(row!.Product.Id);
        }, CanDownloadProduct);
        CompareProductInstallers = new AsyncRelayCommand<ArchiveTableRow>((row, ct) =>
            row != null && CanManageProductFolder(row) ? ResumeImportAsync(ct, row.Product.Id) : Task.CompletedTask,
            row => CanManageProductFolder(row) && CanAdopt());
        ToggleDlcGroup = new RelayCommand<ArchiveTableRow>(row =>
        {
            if (row?.HasChildren != true)
                return;
            if (!_expandedFamilies.Add(row.Product.FamilyId))
                _expandedFamilies.Remove(row.Product.FamilyId);
            RebuildArchiveTable();
        });

        bool CanDownloadProduct(ArchiveTableRow? row) => download != null && row != null && ArchiveRows.Contains(row) &&
            CanCheckArchive();
    }

    internal void SetKnownArchiveUpdates(GogArchiveOfferSnapshot? snapshot)
    {
        _knownUpdates = snapshot;
        RebuildOverview();
    }

    private void RefreshArchiveNavigation()
    {
        OnPropertyChanged(nameof(IsArchiveHome));
        OnPropertyChanged(nameof(ShowInitialArchiveLoading));
        OnPropertyChanged(nameof(IsImportPage));
        OnPropertyChanged(nameof(IsRecoveryPage));
        OnPropertyChanged(nameof(IsProviderVerificationPage));
        if (!IsArchiveHome)
            ConfirmArchiveIntegrity = false;
        RefreshCleanupCommands();
        RequestArchiveIntegrity.NotifyCanExecuteChanged();
        CheckInstallerIntegrity.NotifyCanExecuteChanged();
    }

    private void RefreshArchiveHeader()
    {
        OnPropertyChanged(nameof(ShowInitialArchiveLoading));
        OnPropertyChanged(nameof(ShowArchiveStatus));
        OnPropertyChanged(nameof(ShowArchiveTable));
        OnPropertyChanged(nameof(ArchiveStatusTitle));
        OnPropertyChanged(nameof(CanReloadUnavailableArchive));
        OnPropertyChanged(nameof(RegisteredArchiveProducts));
        OnPropertyChanged(nameof(KnownArchiveUpdates));
        OnPropertyChanged(nameof(ArchiveAttentionCount));
        OnPropertyChanged(nameof(ArchiveTotals));
        OnPropertyChanged(nameof(ArchiveCleanupPolicy));
        OnPropertyChanged(nameof(ArchiveSetupError));
        OnPropertyChanged(nameof(ArchiveSetupNotice));
        RefreshIntegrityPresentation();
        DownloadInstaller?.NotifyCanExecuteChanged();
    }

    private bool HasAttention(OverviewProductRow row) => row.HasProblems || row.HasVerificationFindings || FindingsFor(row).Any();
    private IEnumerable<GogArchiveLocalFinding> FindingsFor(OverviewProductRow row) => LocalArchive?.Findings.Where(finding =>
        finding.Assignment?.ProductId == row.Id && !WasCleaned(finding, row.Id) || finding.Assignment == null &&
        finding.Kind is GogArchiveLocalFindingKind.InstallerCandidate or GogArchiveLocalFindingKind.Unreadable &&
        row.Registered && GogArchiveManifestStore.ContainsDirectory(row.Folder, Path.GetDirectoryName(finding.Path) is { Length: > 0 } dir
            ? dir : ".")) ?? [];

    private bool WasCleaned(GogArchiveLocalFinding finding, string productId)
    {
        if (finding.Kind != GogArchiveLocalFindingKind.MissingInstaller || _cleanupPreview is not { } preview)
            return false;
        var dir = Path.GetDirectoryName(finding.Path);
        var reference = new GogArchiveInstallerReference(string.IsNullOrEmpty(dir) ? "." : dir, Path.GetFileName(finding.Path));
        return preview.RemovedOriginals.Contains(new(productId, reference)) ||
            preview.RemovedGenerations.Count != 0 && preview.Overview.Receipts.Any(receipt =>
                preview.RemovedGenerations.Contains(receipt.GenerationId) && receipt.Assignment.ProductId == productId &&
                receipt.SourceDirectory == reference.Directory && receipt.Files.Any(file => file.RelativePath == reference.FileName));
    }
    private static ArchiveFindingRow DescribeFinding(GogArchiveLocalFinding finding) =>
        new(GogArchiveStrings.LocalFinding(finding.Kind), finding.Path);

    private void RefreshLocalProduct()
    {
        OnPropertyChanged(nameof(SelectedLocalStatus));
        OnPropertyChanged(nameof(SelectedLocalFindings));
        OnPropertyChanged(nameof(UnassignedArchiveFindings));
        OnPropertyChanged(nameof(HasUnassignedArchiveFindings));
        OnPropertyChanged(nameof(SelectedNeedsImport));
        OnPropertyChanged(nameof(SelectedCanVerify));
    }

    private void RebuildArchiveTable()
    {
        var selection = SelectedArchiveRow?.Product.Id;
        var rows = new List<ArchiveTableRow>();
        var discoveryFilter = !string.IsNullOrWhiteSpace(TitleSearch) || StatusFilter?.Key != null ||
            PlatformFilter?.Key != null || LanguageFilter?.Key != null || CleanupFilter?.Key != null;
        var found = new HashSet<string>(OverviewProducts.Select(row => row.Id), StringComparer.Ordinal);
        foreach (var family in _overviewProducts.Where(row => row.Registered || IsApprovalMode && row.InstallerSets.Any(set => set.Approval != null)).GroupBy(row => row.FamilyId, StringComparer.Ordinal))
        {
            var members = family.Where(row => found.Contains(row.Id)).ToArray();
            if (members.Length == 0)
                continue;
            var parent = family.FirstOrDefault(row => row.Id == family.Key);
            var children = members.Where(row => row.Id != family.Key).ToArray();
            var expanded = discoveryFilter || IsApprovalOffer || IsApprovalMode && parent != null && !found.Contains(parent.Id) ||
                _expandedFamilies.Contains(family.Key);
            if (parent != null)
                rows.Add(new(parent, ArchiveColumns, children.Length > 0, expanded, false, HasAttention(parent)));
            if (parent == null || expanded)
                rows.AddRange(children.Select(child => new ArchiveTableRow(child, ArchiveColumns, false, false, parent != null, HasAttention(child))));
        }
        _updatingArchiveRows = true;
        try { ArchiveRows = rows; }
        finally { _updatingArchiveRows = false; }
        SelectedArchiveRow = rows.FirstOrDefault(row => row.Product.Id == selection && (!IsApprovalMode || found.Contains(selection))) ??
            (IsApprovalMode ? rows.FirstOrDefault(row => found.Contains(row.Product.Id)) : null) ?? rows.FirstOrDefault();
        RefreshArchiveHeader();
        RefreshLocalProduct();
    }

    public sealed record ArchiveFindingRow(string Status, string Path)
    {
        public string Label => Status + " · " + System.IO.Path.GetFileName(Path);
        public string Details => Status + Environment.NewLine + Path;
    }

    public sealed class ArchiveTableRow
    {
        internal ArchiveTableRow(OverviewProductRow product, ImportColumnLayout columns, bool hasChildren, bool expanded, bool child, bool needsAttention)
        {
            Product = product;
            Columns = columns;
            HasChildren = hasChildren;
            Indicator = expanded ? "▾" : "▸";
            Title = child ? "    " + product.Title : product.Title;
            Platform = string.Join(" / ", product.Variants.Select(variant => variant.Platform?.ToString()).OfType<string>().Distinct());
            var versions = product.Variants.Select(variant => variant.Generations.FirstOrDefault()?.Version).OfType<string>().Distinct().ToArray();
            Version = versions.Length == 0 ? UnspecifiedVersion : string.Join(" / ", versions);
            Status = needsAttention ? GogArchiveStrings.Attention : product.Summary;
        }

        public OverviewProductRow Product { get; }
        public ImportColumnLayout Columns { get; }
        public string Title { get; }
        public string Platform { get; }
        public string Version { get; }
        public string Status { get; }
        public string StatusDetails => string.Join(Environment.NewLine,
            new[] { Status, Product.Problems, Product.VerificationFindings }.Concat(Product.Variants.Select(variant => variant.Details))
            .Where(text => !string.IsNullOrWhiteSpace(text)).Distinct());
        public bool HasChildren { get; }
        public string Indicator { get; }
    }
}
