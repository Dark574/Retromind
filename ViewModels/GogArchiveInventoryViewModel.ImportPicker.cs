using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private IReadOnlyList<ImportProductOption> _importProductOptions = [];
    private ImportProductOption? _selectedImportProduct;
    private bool _isImportPickerOpen;
    private bool _importProductSearchPrefilled;
    private bool _refreshingImportProductOptions;
    private string? _automaticDlcSelectionId;
    private bool _isDlcLookupRunning;
    private string _importPickerStatus = string.Empty;
    private readonly Dictionary<string, string> _incompleteDlcLookups = new(StringComparer.Ordinal);

    public IRelayCommand OpenImportPicker { get; private set; } = null!;
    public IRelayCommand RemoveImportChoice { get; private set; } = null!;
    public IAsyncRelayCommand ResolveImportTitle { get; private set; } = null!;
    public IAsyncRelayCommand ResolveImportDlcs { get; private set; } = null!;

    public ImportColumnLayout ImportColumns { get; } = new()
    {
        Folder = new(1.65, GridUnitType.Star),
        Installer = new(2.7, GridUnitType.Star),
        Product = new(1.75, GridUnitType.Star),
        Kind = new(0.8, GridUnitType.Star),
        Status = new(1.1, GridUnitType.Star)
    };
    public IReadOnlyList<ImportProductOption> ImportProductOptions
    {
        get => _importProductOptions;
        private set => SetProperty(ref _importProductOptions, value);
    }

    public ImportProductOption? SelectedImportProduct
    {
        get => _selectedImportProduct;
        set
        {
            var previousId = _selectedImportProduct?.Product.Id;
            if (!SetProperty(ref _selectedImportProduct, value) || _refreshingImportProductOptions)
                return;

            if (previousId != value?.Product.Id)
                _automaticDlcSelectionId = value is { IsDlc: false, Owned: true } ? value.Product.Id : null;
            RefreshImportPickerCommands();
            if (AutomaticDlcTarget() != null && !IsDlcLookupRunning)
                ResolveImportDlcs.Execute(null);
        }
    }

    public bool IsImportPickerOpen { get => _isImportPickerOpen; private set => SetProperty(ref _isImportPickerOpen, value); }

    public bool CanResolveImportTitle => SelectedImportProduct is { IsDlc: false, NeedsTitle: true, Owned: true };
    public bool CanResolveImportDlcs => !IsDlcLookupRunning && PendingDlcLookupBase() is { } target &&
        (_incompleteDlcLookups.ContainsKey(target.Id) || _importPreview?.PickerPaused == true);
    public bool IsDlcLookupRunning => _isDlcLookupRunning;
    public string DlcLookupStatus
    {
        get
        {
            if (IsDlcLookupRunning)
                return GogArchiveStrings.Get("Import.LoadingDlcTitles", "Loading DLC information…");
            if (PendingDlcLookupBase() is not { } target)
                return string.Empty;
            if (_importPreview is { PickerPaused: true } preview)
            {
                var status = GogArchiveStrings.Get("Catalog." + preview.CatalogStatus, preview.CatalogStatus.ToString());
                return preview.RetryAt is { } retryAt
                    ? status + " · " + Format("ComparisonRetryAfter", "Retry after {0:g}", retryAt.ToLocalTime()) : status;
            }
            return _incompleteDlcLookups.GetValueOrDefault(target.Id) ?? string.Empty;
        }
    }
    public bool HasDlcLookupStatus => DlcLookupStatus.Length != 0;
    public bool CanRemoveImportChoice => SelectedImportRow is { PreviousProductId: not null } or { IsManual: true };
    public string ImportPickerStatus
    {
        get => _importPickerStatus;
        private set => SetProperty(ref _importPickerStatus, value);
    }

    public string ImportPickerLabel => SelectedImportRow is { PreviousProductId: not null } or { IsManual: true }
        ? GogArchiveStrings.Get("Import.CorrectProduct", "Correct assignment")
        : GogArchiveStrings.Get("Import.ChooseProduct", "Assign product");

    private void ConfigureImportPicker()
    {
        OpenImportPicker = new RelayCommand(() =>
        {
            ImportPickerStatus = string.Empty;
            SelectedImportProduct = null;
            _importProductSearchPrefilled = true;
            SetProperty(ref _importProductInput, SuggestedImportProductSearch(SelectedImportRow!, _importPreview!), nameof(ImportProductInput));
            RefreshImportProductOptions();
            IsImportPickerOpen = true;
            RefreshImportPickerCommands();
        }, () => !IsImportPickerOpen && CanEditImportRow() && SelectedImportRow?.Installer?.PrimaryIdentity != null);
        UseImportChoice = new RelayCommand(ChooseImportProduct, () => CanEditImportRow() &&
            SelectedImportRow?.Installer?.PrimaryIdentity != null && ProductForImport() != null);
        RemoveImportChoice = new RelayCommand(() =>
        {
            var row = SelectedImportRow!;
            if (row.PreviousProductId == null || row.Remove)
            {
                row.ClearManual();
                ImportStatus = GogArchiveStrings.Get("Import.DraftCleared", "The draft assignment change was cleared.");
            }
            else
            {
                row.SetRemoval();
                ImportStatus = GogArchiveStrings.Get("Import.RemovePending", "Save assignment changes to confirm the removal.");
            }
            IsImportPickerOpen = false;
            RefreshImportPickerCommands();
        }, () => CanEditImportRow() && CanRemoveImportChoice);
        ResolveImportTitle = new AsyncRelayCommand(ResolveImportTitleAsync, () =>
            CanEditImportRow() && !IsDlcLookupRunning && _importPreview is { ReviewPaused: false } && CanResolveImportTitle);
        ResolveImportDlcs = new AsyncRelayCommand(ResolveImportDlcsAsync, () => !IsDlcLookupRunning &&
            (AutomaticDlcTarget() != null || RetryDlcTarget() != null));
    }

    private static string SuggestedImportProductSearch(ImportRow row, GogArchiveImportPreview preview)
    {
        var folder = GogArchiveImportNames.Title(Path.GetFileName(row.OriginalPath));
        if (folder.Length == 0)
            folder = GogArchiveImportNames.Title(Path.GetFileName(row.SourceFolder));
        if (row.PreviousProductId is { } savedId && row.Candidates.FirstOrDefault(product =>
            product.Id == savedId && product.HasKnownTitle) is { } saved)
            return GogArchiveImportNames.Title(saved.Title);

        var installer = GogArchiveImportNames.ReadImportName(row.LocalFileName);
        if (installer.SearchTitle is not { Length: > 0 } title)
            return folder;

        var titles = preview.Products.Concat(row.Candidates).Where(product => product.HasKnownTitle)
            .DistinctBy(product => product.Id).ToDictionary(product => product.Id,
                product => (Name: GogArchiveImportNames.Title(product.Title), product.BaseProductId), StringComparer.Ordinal);
        var dlc = titles.Values.Where(product => product.BaseProductId is { } baseId && product.Name.Length > 0 &&
            (installer.Stems.Contains(product.Name) || titles.TryGetValue(baseId, out var parent) &&
                (installer.Stems.Contains(parent.Name + " " + product.Name) ||
                 installer.Stems.Contains(parent.Name + " dlc " + product.Name))))
            .Select(product => product.Name).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (dlc is [var match])
            return match;
        if (folder.Length > 0 && installer.Stems.Contains(folder))
            return folder;
        var known = titles.Values.Select(product => product.Name).ToHashSet(StringComparer.Ordinal);
        if (installer.PossibleNumberedTitle is { } numbered && known.Contains(numbered))
            return numbered;
        return known.Contains(title) ? title : installer.Stems.FirstOrDefault(known.Contains) ?? title;
    }

    private bool CanEditImportRow() => CanReadImport() && _importPreview is { } preview &&
        ReferenceEquals(preview.AccountGeneration, _inventory.ComparisonAccountGeneration) &&
        SelectedImportRow is { Installer: { } installer } row && _allImportRows.Contains(row) &&
        (installer.PrimaryIdentity != null || row.PreviousProductId != null);

    private void ResetImportPicker()
    {
        IsImportPickerOpen = false;
        _automaticDlcSelectionId = null;
        SelectedImportProduct = null;
        _importProductSearchPrefilled = false;
        ImportProductInput = string.Empty;
        RefreshImportProductOptions();
    }

    internal void CloseImportPicker()
    {
        if (!IsImportPickerOpen)
            return;
        IsImportPickerOpen = false;
        RefreshImportPickerCommands();
    }

    private void RefreshImportPickerCommands()
    {
        OpenImportPicker.NotifyCanExecuteChanged();
        UseImportChoice.NotifyCanExecuteChanged();
        RemoveImportChoice.NotifyCanExecuteChanged();
        ResolveImportTitle.NotifyCanExecuteChanged();
        ResolveImportDlcs.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ImportPickerLabel));
        OnPropertyChanged(nameof(CanResolveImportTitle));
        OnPropertyChanged(nameof(CanResolveImportDlcs));
        OnPropertyChanged(nameof(IsDlcLookupRunning));
        OnPropertyChanged(nameof(DlcLookupStatus));
        OnPropertyChanged(nameof(HasDlcLookupStatus));
        OnPropertyChanged(nameof(CanRemoveImportChoice));
    }

    private void RefreshImportProductOptions()
    {
        var selected = SelectedImportProduct?.Product.Id;
        if (_importPreview is not { } preview || SelectedImportRow is not { } row)
        {
            ImportProductOptions = [];
            return;
        }

        var words = ImportProductInput.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var library = preview.Products.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var candidates = row.Candidates.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var keepCandidates = candidates.Count > 1 && row.Status is GogArchiveImportStatus.Ambiguous or GogArchiveImportStatus.Conflict;
        var matches = row.Candidates.Select(item => library.GetValueOrDefault(item.Id, item))
            .Concat(preview.Products).DistinctBy(item => item.Id)
            .Select(item => new ImportProductOption(item, library.GetValueOrDefault(item.BaseProductId ?? string.Empty),
                candidates.Contains(item.Id), library.ContainsKey(item.Id)))
            .Where(option => _importProductSearchPrefilled ? keepCandidates && option.IsCandidate || option.MatchesTitle(words) :
                words.All(word => option.SearchText.Contains(word, StringComparison.CurrentCultureIgnoreCase)));
        _refreshingImportProductOptions = true;
        try
        {
            ImportProductOptions = matches.GroupBy(option => option.Product.BaseProductId ?? option.Product.Id, StringComparer.Ordinal)
                .OrderByDescending(group => group.Any(option => option.IsCandidate))
                .ThenBy(group => library.GetValueOrDefault(group.Key)?.Title ?? group.First().FamilyTitle, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(group => group.Key, StringComparer.Ordinal)
                .SelectMany(group => group.OrderBy(option => option.IsDlc)
                    .ThenByDescending(option => option.IsCandidate)
                    .ThenBy(option => option.Product.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(option => option.Product.Id, StringComparer.Ordinal)).ToArray();
            SelectedImportProduct = ImportProductOptions.FirstOrDefault(option => option.Product.Id == selected);
        }
        finally { _refreshingImportProductOptions = false; }
        if (SelectedImportProduct == null)
            _automaticDlcSelectionId = null;
        RefreshImportPickerCommands();
    }

    private GogArchiveProduct? ProductForImport()
    {
        var option = SelectedImportProduct ?? (_importProductSearchPrefilled ? null :
            ImportProductOptions.SingleOrDefault(option => option.Product.Id == ImportProductInput.Trim()));
        return option is { Owned: true } ? option.Product : null;
    }

    private void ChooseImportProduct()
    {
        if (!CanEditImportRow() || ProductForImport() is not { } product ||
            SelectedImportRow is not { Installer: { PrimaryIdentity: not null } installer } row || _importPreview is not { } preview)
            return;

        var existing = preview.Manifest.Assignments.FirstOrDefault(entry => entry.ProductId == product.Id);
        var path = existing?.RelativePath ?? (GogArchiveManifestStore.ContainsDirectory(row.Path, installer.Reference.Directory)
            ? row.Path : installer.Reference.Directory);
        if (!preview.Directories.ContainsKey(path) || !GogArchiveManifestStore.ContainsDirectory(path, installer.Reference.Directory))
        {
            ImportPickerStatus = GogArchiveStrings.Get("Import.InvalidChoice", "This GOG product is already assigned to a different archive folder.");
            return;
        }

        row.SetManual(product, path);
        IsImportPickerOpen = false;
        RefreshImportPickerCommands();
        ImportStatus = Format("Import.ManualChoice", "{0} selected for {1}.", ProductLabel(product), row.LocalFileName);
        if (!CanSaveImport())
            ImportStatus += " · " + GogArchiveStrings.Get("Import.ReadOnly", "You can try assignments here. Saving requires a confirmed archive.");
    }

    private GogArchiveProduct? PendingDlcLookupBase()
    {
        if (!IsImportPickerOpen || _importPreview is not { } preview || SelectedImportProduct is not { Owned: true } option)
            return null;
        var id = option.Product.BaseProductId ?? option.Product.Id;
        var product = preview.Products.FirstOrDefault(item => item.Id == id);
        return product is { BaseProductId: null, HasKnownTitle: true } && !preview.Catalog.UnclearParents.Contains(id) &&
            preview.Catalog.NeedsDlcLookup(id) ? product : null;
    }

    private GogArchiveProduct? AutomaticDlcTarget()
    {
        if (_automaticDlcSelectionId == null || !CanEditImportRow() || _importPreview is not { ReviewPaused: false })
            return null;
        var target = PendingDlcLookupBase();
        return target?.Id == _automaticDlcSelectionId && !_incompleteDlcLookups.ContainsKey(target.Id) ? target : null;
    }

    private GogArchiveProduct? RetryDlcTarget() =>
        CanEditImportRow() && _importPreview is { } preview && (!preview.ReviewPaused || preview.PickerPaused) &&
        CanResolveImportDlcs ? PendingDlcLookupBase() : null;

    private async Task ResolveImportDlcsAsync(CancellationToken ct)
    {
        if (IsDlcLookupRunning)
            return;
        var retry = RetryDlcTarget();
        var target = retry ?? AutomaticDlcTarget();
        if (target == null)
            return;

        _isDlcLookupRunning = true;
        RefreshImportPickerCommands();
        DiscardImportReview.NotifyCanExecuteChanged();
        try
        {
            // Let the list finish updating its selection before refreshing its catalog.
            await Task.Yield();
            if (retry != null && (!CanEditImportRow() || PendingDlcLookupBase()?.Id != retry.Id))
                retry = null;
            target = retry ?? AutomaticDlcTarget();
            while (target != null && _importPreview is { } preview && !ct.IsCancellationRequested)
            {
                var (catalog, status) = await FetchImportProductAsync(preview, target, loadDlcs: true, ct, retry != null);
                if (!IsCurrentImportPreview(preview))
                    break;

                ApplyPickerCatalog(preview, catalog, status);
                var currentCatalog = catalog ?? preview.Catalog;
                if (currentCatalog.NeedsDlcLookup(target.Id))
                {
                    var unresolved = currentCatalog.Products.Count(item => item.BaseProductId == target.Id && !item.HasKnownTitle);
                    var message = ct.IsCancellationRequested ? GogArchiveStrings.Get("Cancelled", "Inventory cancelled.")
                        : GogArchiveStrings.Get("Catalog." + status, status.ToString());
                    if (unresolved != 0)
                    {
                        var count = Format("Import.DlcTitlesMissing", "DLC titles still unknown: {0}.", unresolved);
                        message = status == GogArchiveCatalogStatus.Available ? count : message + " · " + count;
                    }
                    _incompleteDlcLookups[target.Id] = message;
                }
                else
                    _incompleteDlcLookups.Remove(target.Id);

                RefreshImportProductOptions();
                // Only an explicit selection made while this request was running can enqueue another family.
                retry = null;
                target = AutomaticDlcTarget();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _automaticDlcSelectionId = null;
        }
        finally
        {
            _isDlcLookupRunning = false;
            RefreshImportPickerCommands();
            DiscardImportReview.NotifyCanExecuteChanged();
        }
    }

    private async Task ResolveImportTitleAsync(CancellationToken ct)
    {
        if (!CanEditImportRow() || IsDlcLookupRunning || !CanResolveImportTitle || SelectedImportProduct is not { } option ||
            _importPreview is not { ReviewPaused: false } preview)
            return;

        IsPackageBusy = true;
        try
        {
            var (catalog, status) = await FetchImportProductAsync(preview, option.Product, loadDlcs: false, ct);
            if (!IsCurrentImportPreview(preview))
                return;
            ApplyPickerCatalog(preview, catalog, status);
            if (catalog?.Products.FirstOrDefault(item => item.Id == option.Product.Id) is { HasKnownTitle: true } product)
            {
                ImportProductInput = product.Id;
                RefreshImportProductOptions();
                _refreshingImportProductOptions = true;
                try { SelectedImportProduct = ImportProductOptions.FirstOrDefault(item => item.Product.Id == product.Id); }
                finally { _refreshingImportProductOptions = false; }
                ImportPickerStatus = Format("Import.TitleLoaded", "GOG title loaded for {0}.", ProductLabel(product));
            }
            else
                ImportPickerStatus = GogArchiveStrings.Get("Catalog." + status, status.ToString());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ImportPickerStatus = GogArchiveStrings.Get("Cancelled", "Inventory cancelled.");
        }
        finally { IsPackageBusy = false; }
    }

    private Task<(GogArchiveImportCatalog? Catalog, GogArchiveCatalogStatus Status)> FetchImportProductAsync(
        GogArchiveImportPreview preview, GogArchiveProduct product, bool loadDlcs, CancellationToken ct, bool retry = false)
    {
        var archiveRoot = GogInstallerArchive.GetArchiveRoot(new DownloadSettings { GogArchiveDirectory = Root });
        return _inventory.ResolveImportProductAsync(preview, product, loadDlcs, archiveRoot,
            GogArchiveInventory.ImportCheckpointPath, ct, retry);
    }

    private bool IsCurrentImportPreview(GogArchiveImportPreview preview) => !_disposed &&
        ReferenceEquals(preview, _importPreview) && ReferenceEquals(preview.AccountGeneration, _inventory.ComparisonAccountGeneration);

    private void ApplyPickerCatalog(GogArchiveImportPreview preview, GogArchiveImportCatalog? catalog, GogArchiveCatalogStatus status)
    {
        var paused = status is GogArchiveCatalogStatus.AccessDenied or GogArchiveCatalogStatus.RateLimited;
        _importPreview = preview with
        {
            Catalog = catalog ?? preview.Catalog, ReviewPaused = paused, PickerPaused = paused, CatalogStatus = status,
            RetryAt = paused ? _inventory.ImportRetryAt(GogArchiveInventory.ImportCheckpointPath) : null
        };
    }

    private static string ImportProductKind(GogArchiveProduct? product) => product?.BaseProductId != null
        ? GogArchiveStrings.Get("Import.Kind.Dlc", "DLC")
        : product is { HasKnownTitle: true }
            ? GogArchiveStrings.Get("Import.Kind.Base", "Base game")
            : GogArchiveStrings.Get("Import.Kind.Unknown", "Unclassified");

    private static string ProductLabel(GogArchiveProduct product) => $"{product.Title} ({product.Id})";

    public sealed class ImportProductOption
    {
        internal ImportProductOption(GogArchiveProduct product, GogArchiveProduct? baseProduct, bool isCandidate, bool owned)
        {
            Product = product;
            IsCandidate = isCandidate;
            Owned = owned;
            FamilyTitle = product.BaseProductId is { } id ? baseProduct?.Title ?? $"GOG {id}" : product.Title;
            var parent = product.BaseProductId == null ? string.Empty : Format("Import.BaseProduct", "Base game: {0}", FamilyTitle);
            Label = product.HasKnownTitle ? ProductLabel(product) :
                Format("Import.UnresolvedProductTitle", "Title unresolved (GOG {0})", product.Id);
            Details = string.Join(" · ", new[] { ImportProductKind(product), parent,
                isCandidate ? GogArchiveStrings.Get("Import.Candidate", "Detected candidate") : string.Empty,
                owned ? string.Empty : GogArchiveStrings.Get("Import.OwnershipUnconfirmed", "Ownership unconfirmed") }
                .Where(text => text.Length != 0));
            SearchText = $"{Label} {FamilyTitle} {product.BaseProductId}";
        }

        internal GogArchiveProduct Product { get; }
        internal bool Owned { get; }
        internal bool NeedsTitle => !Product.HasKnownTitle;
        public bool IsCandidate { get; }
        public bool IsDlc => Product.BaseProductId != null;
        internal string FamilyTitle { get; }
        public string Label { get; }
        public string Details { get; }
        internal string SearchText { get; }

        internal bool MatchesTitle(string[] words)
        {
            if (words.Length == 0)
                return true;
            var title = GogArchiveImportNames.Title(Product.Title).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var family = IsDlc ? GogArchiveImportNames.Title(FamilyTitle).Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
            return words.All(word => title.Contains(word) || family.Contains(word));
        }
    }

    public sealed class ImportColumnLayout : ViewModelBase
    {
        private GridLength _folder = new(1, GridUnitType.Star);
        private GridLength _installer = new(2, GridUnitType.Star);
        private GridLength _product = new(1, GridUnitType.Star);
        private GridLength _kind = new(0.75, GridUnitType.Star);
        private GridLength _status = new(0.9, GridUnitType.Star);

        public GridLength Folder { get => _folder; set => SetProperty(ref _folder, value); }
        public GridLength Installer { get => _installer; set => SetProperty(ref _installer, value); }
        public GridLength Product { get => _product; set => SetProperty(ref _product, value); }
        public GridLength Kind { get => _kind; set => SetProperty(ref _kind, value); }
        public GridLength Status { get => _status; set => SetProperty(ref _status, value); }
    }
}
