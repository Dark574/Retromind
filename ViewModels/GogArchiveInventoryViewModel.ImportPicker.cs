using System;
using System.Collections.Generic;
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

    public IRelayCommand OpenImportPicker { get; private set; } = null!;
    public IRelayCommand RemoveImportChoice { get; private set; } = null!;
    public IAsyncRelayCommand ResolveImportTitle { get; private set; } = null!;
    public IAsyncRelayCommand ResolveImportDlcs { get; private set; } = null!;

    public ImportColumnLayout ImportColumns { get; } = new();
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
            if (SetProperty(ref _selectedImportProduct, value))
                RefreshImportPickerCommands();
        }
    }

    public bool IsImportPickerOpen { get => _isImportPickerOpen; private set => SetProperty(ref _isImportPickerOpen, value); }

    public bool CanResolveImportTitle => SelectedImportProduct is { IsDlc: false, NeedsTitle: true, Owned: true };
    public bool CanResolveImportDlcs => PendingDlcLookupBase() != null;
    public bool CanRemoveImportChoice => SelectedImportRow is { PreviousProductId: not null } or { IsManual: true };
    public bool HasSelectedImportRow => SelectedImportRow != null;

    public string ImportPickerLabel => SelectedImportRow is { PreviousProductId: not null } or { IsManual: true }
        ? GogArchiveStrings.Get("Import.CorrectProduct", "Correct assignment")
        : GogArchiveStrings.Get("Import.ChooseProduct", "Assign product");

    private void ConfigureImportPicker()
    {
        OpenImportPicker = new RelayCommand(() =>
        {
            IsImportPickerOpen = !IsImportPickerOpen;
            if (IsImportPickerOpen)
                RefreshImportProductOptions();
        }, () => CanEditImportRow() && SelectedImportRow?.Installer?.PrimaryIdentity != null);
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
        ResolveImportTitle = new AsyncRelayCommand(ct => ResolveImportProductAsync(loadDlcs: false, ct), () =>
            CanEditImportRow() && _importPreview is { ReviewPaused: false } && CanResolveImportTitle);
        ResolveImportDlcs = new AsyncRelayCommand(ct => ResolveImportProductAsync(loadDlcs: true, ct), () =>
            CanEditImportRow() && _importPreview is { ReviewPaused: false } && CanResolveImportDlcs);
    }

    private bool CanEditImportRow() => CanReadImport() && _importPreview is { } preview &&
        ReferenceEquals(preview.AccountGeneration, _inventory.ComparisonAccountGeneration) &&
        SelectedImportRow is { Installer: { } installer } row && _allImportRows.Contains(row) &&
        (installer.PrimaryIdentity != null || row.PreviousProductId != null);

    private void ResetImportPicker()
    {
        IsImportPickerOpen = false;
        SelectedImportProduct = null;
        ImportProductInput = string.Empty;
        RefreshImportProductOptions();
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
        OnPropertyChanged(nameof(CanRemoveImportChoice));
        OnPropertyChanged(nameof(HasSelectedImportRow));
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
        var matches = row.Candidates.Select(item => library.GetValueOrDefault(item.Id, item))
            .Concat(preview.Products).DistinctBy(item => item.Id)
            .Select(item => new ImportProductOption(item, library.GetValueOrDefault(item.BaseProductId ?? string.Empty),
                candidates.Contains(item.Id), library.ContainsKey(item.Id)))
            .Where(option => words.All(word => option.SearchText.Contains(word, StringComparison.CurrentCultureIgnoreCase)));
        ImportProductOptions = matches.GroupBy(option => option.Product.BaseProductId ?? option.Product.Id, StringComparer.Ordinal)
            .OrderByDescending(group => group.Any(option => option.IsCandidate))
            .ThenBy(group => library.GetValueOrDefault(group.Key)?.Title ?? group.First().FamilyTitle, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .SelectMany(group => group.OrderBy(option => option.IsDlc)
                .ThenByDescending(option => option.IsCandidate)
                .ThenBy(option => option.Product.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(option => option.Product.Id, StringComparer.Ordinal)).ToArray();
        SelectedImportProduct = ImportProductOptions.FirstOrDefault(option => option.Product.Id == selected);
        RefreshImportPickerCommands();
    }

    private GogArchiveProduct? ProductForImport()
    {
        var option = SelectedImportProduct ??
            ImportProductOptions.SingleOrDefault(option => option.Product.Id == ImportProductInput.Trim());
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
            ImportStatus = GogArchiveStrings.Get("Import.InvalidChoice", "This GOG product is already assigned to a different archive folder.");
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
        if (_importPreview is not { } preview || SelectedImportProduct is not { Owned: true } option)
            return null;
        var id = option.Product.BaseProductId ?? option.Product.Id;
        var product = preview.Products.FirstOrDefault(item => item.Id == id);
        return product is { BaseProductId: null, HasKnownTitle: true } && !preview.Catalog.UnclearParents.Contains(id) &&
            (!preview.Catalog.LoadedDlcLists.Contains(id) ||
             preview.Products.Any(item => item.BaseProductId == id && !item.HasKnownTitle)) ? product : null;
    }

    private async Task ResolveImportProductAsync(bool loadDlcs, CancellationToken ct)
    {
        if (!CanEditImportRow() || SelectedImportProduct is not { } option || _importPreview is not { ReviewPaused: false } preview)
            return;
        var target = loadDlcs ? PendingDlcLookupBase() : CanResolveImportTitle ? option.Product : null;
        if (target == null)
            return;

        IsPackageBusy = true;
        if (loadDlcs)
            ImportStatus = Format("Import.LoadingDlcTitles", "Loading DLC titles for {0}…", target.Title);
        try
        {
            var archiveRoot = GogInstallerArchive.GetArchiveRoot(new DownloadSettings { GogArchiveDirectory = Root });
            var (catalog, status) = await _inventory.ResolveImportProductAsync(preview, target, loadDlcs, archiveRoot,
                GogArchiveInventory.ImportCheckpointPath, ct);
            if (_disposed || !ReferenceEquals(preview, _importPreview))
                return;

            var paused = status is GogArchiveCatalogStatus.AccessDenied or GogArchiveCatalogStatus.RateLimited;
            _importPreview = preview with { Catalog = catalog ?? preview.Catalog, ReviewPaused = paused };
            ImportStatus = string.Empty;
            if (catalog != null && loadDlcs)
            {
                RefreshImportProductOptions();
                if (!ImportProductOptions.Any(item => item.Product.Id == target.Id || item.Product.BaseProductId == target.Id))
                    ImportProductInput = target.Id;

                var dlcs = catalog.Products.Where(item => item.BaseProductId == target.Id).ToArray();
                var unresolved = dlcs.Count(item => !item.HasKnownTitle);
                ImportStatus = Format("Import.DlcsLoaded", "{0} owned DLCs found for {1}.", dlcs.Length, target.Title);
                if (unresolved != 0)
                    ImportStatus += " " + Format("Import.DlcTitlesMissing", "DLC titles still unknown: {0}.", unresolved);
            }
            else if (catalog?.Products.FirstOrDefault(item => item.Id == target.Id) is { HasKnownTitle: true } product)
            {
                // Keep the result visible if the old search text no longer matches the loaded title.
                ImportProductInput = product.Id;
                RefreshImportProductOptions();
                SelectedImportProduct = ImportProductOptions.FirstOrDefault(item => item.Product.Id == product.Id);
                ImportStatus = Format("Import.TitleLoaded", "GOG title loaded for {0}.", ProductLabel(product));
            }

            if (ct.IsCancellationRequested)
                AddStatus(GogArchiveStrings.Get("Cancelled", "Inventory cancelled."));
            else if (status != GogArchiveCatalogStatus.Available)
                AddStatus(GogArchiveStrings.Get("Catalog." + status, status.ToString()));
            if (_inventory.ImportRetryAt(GogArchiveInventory.ImportCheckpointPath) is { } retryAt)
                AddStatus(Format("ComparisonRetryAfter", "Retry after {0:g}", retryAt.ToLocalTime()));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ImportStatus = GogArchiveStrings.Get("Cancelled", "Inventory cancelled.");
        }
        finally { IsPackageBusy = false; }

        void AddStatus(string text) => ImportStatus = string.IsNullOrEmpty(ImportStatus) ? text : ImportStatus + " · " + text;
    }

    private static string ImportProductKind(GogArchiveProduct? product) => product?.BaseProductId != null
        ? GogArchiveStrings.Get("Import.Kind.Dlc", "DLC")
        : product is { HasKnownTitle: true }
            ? GogArchiveStrings.Get("Import.Kind.Base", "Base game")
            : GogArchiveStrings.Get("Import.Kind.Unknown", "Unclassified");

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
