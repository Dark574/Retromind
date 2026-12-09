using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed class GogArchiveInventoryViewModel : ViewModelBase, IDisposable
{
    private readonly GogArchiveInventory _inventory;
    private readonly DownloadSettings _settings;
    private readonly Dictionary<string, string> _manual = new(FileSystemPathIdentity.Comparer);
    private IReadOnlyDictionary<string, GogArchiveProduct> _products = new Dictionary<string, GogArchiveProduct>();
    private string _root;
    private string _status = string.Empty;
    private string _manualId = string.Empty;
    private IReadOnlyList<string> _productOptions = [];
    private IReadOnlyList<FolderRow> _folders = [];
    private FolderRow? _selected;
    private bool _disposed;

    internal GogArchiveInventoryViewModel(GogArchiveInventory inventory, DownloadSettings settings,
        Func<Task<string?>> chooseFolder)
    {
        _inventory = inventory;
        _settings = settings;
        _root = string.IsNullOrWhiteSpace(settings.GogArchiveDirectory)
            ? GogInstallerArchive.DefaultRoot : settings.GogArchiveDirectory;
        Scan = new AsyncRelayCommand(ScanAsync, () => !string.IsNullOrWhiteSpace(Root));
        Cancel = new RelayCommand(Scan.Cancel, () => Scan.CanBeCanceled);
        Browse = new AsyncRelayCommand(async () =>
        {
            if (await chooseFolder() is { } path && !_disposed)
                Root = path;
        }, () => !Scan.IsRunning);
        Assign = new RelayCommand(AssignProduct, () => !Scan.IsRunning && Selected != null && SelectedProductId() != null);
        ClearAssignment = new RelayCommand(ClearProduct, () => !Scan.IsRunning && Selected is { } row &&
            _manual.ContainsKey(row.Path));
        Scan.PropertyChanged += (_, _) =>
        {
            Cancel.NotifyCanExecuteChanged();
            Browse.NotifyCanExecuteChanged();
            Assign.NotifyCanExecuteChanged();
            ClearAssignment.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(IsScanning));
        };
    }

    public IAsyncRelayCommand Scan { get; }
    public IAsyncRelayCommand Browse { get; }
    public IRelayCommand Cancel { get; }
    public IRelayCommand Assign { get; }
    public IRelayCommand ClearAssignment { get; }
    public bool IsScanning => Scan.IsRunning;
    public string Root
    {
        get => _root;
        set
        {
            if (!SetProperty(ref _root, value ?? string.Empty))
                return;
            _manual.Clear();
            _products = new Dictionary<string, GogArchiveProduct>();
            ProductOptions = [];
            Folders = [];
            Selected = null;
            Status = string.Empty;
            Scan.NotifyCanExecuteChanged();
        }
    }

    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public IReadOnlyList<FolderRow> Folders { get => _folders; private set => SetProperty(ref _folders, value); }
    public IReadOnlyList<string> ProductOptions { get => _productOptions; private set => SetProperty(ref _productOptions, value); }

    public FolderRow? Selected
    {
        get => _selected;
        set
        {
            if (!SetProperty(ref _selected, value))
                return;
            ManualId = value == null ? string.Empty : _manual.GetValueOrDefault(value.Path) ?? string.Empty;
            Assign.NotifyCanExecuteChanged();
            ClearAssignment.NotifyCanExecuteChanged();
        }
    }

    public string ManualId
    {
        get => _manualId;
        set
        {
            if (SetProperty(ref _manualId, value ?? string.Empty))
                Assign.NotifyCanExecuteChanged();
        }
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        var root = Root;
        var selection = _settings with { GogArchiveDirectory = root, GogArchiveIdentity = null };
        try
        {
            if (FileSystemPathIdentity.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.ResolveDataPath(root))),
                    GogInstallerArchive.GetArchiveRoot(_settings)))
                selection = _settings;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // The inventory reports an unsafe or unreadable selection.
        }

        Folders = [];
        Selected = null;
        Status = GogArchiveStrings.Get("Starting", "Reading the archive…");
        var progress = new Progress<GogArchiveInventoryProgress>(value =>
        {
            if (_disposed || ct.IsCancellationRequested || root != Root || !IsScanning)
                return;
            Status = GogArchiveStrings.Get("Phase." + value.Phase, value.Phase.ToString()) + " · " +
                string.Format(CultureInfo.CurrentCulture, GogArchiveStrings.Get("Progress",
                    "{0} folders · {1} entries · {2} GOG requests · {3:N1} MiB read"),
                    value.Directories, value.Files, value.MetadataRequests, value.BytesRead / 1048576d);
        });
        try
        {
            var result = await _inventory.ScanAsync(selection, _manual, progress, ct);
            if (_disposed || root != Root)
                return;
            _products = result.Products.ToDictionary(product => product.Id, StringComparer.Ordinal);
            ProductOptions = result.Products.Select(ProductLabel).ToArray();
            Folders = result.Directories.Select(folder => new FolderRow(folder)).ToArray();
            Selected = Folders.FirstOrDefault();
            var archive = GogArchiveStrings.Get("Read." + result.ReadStatus, result.ReadStatus.ToString());
            var catalog = GogArchiveStrings.Get("Catalog." + result.CatalogStatus, result.CatalogStatus.ToString());
            Status = archive + " · " + catalog;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_disposed && root == Root)
                Status = GogArchiveStrings.Get("Cancelled", "Inventory cancelled.");
        }
    }

    private void AssignProduct()
    {
        if (Selected is not { } row || SelectedProductId() is not { } id)
            return;
        _manual[row.Path] = id;
        ReplaceRow(row, id);
    }

    private string? SelectedProductId()
    {
        var value = ManualId.Trim();
        if (GogInstallService.IsArchiveProductId(value))
            return value;
        var start = value.LastIndexOf(" (", StringComparison.Ordinal);
        if (start < 0 || !value.EndsWith(')'))
            return null;
        var id = value[(start + 2)..^1];
        return _products.TryGetValue(id, out var product) && ProductLabel(product) == value ? id : null;
    }

    private static string ProductLabel(GogArchiveProduct product) => $"{product.Title} ({product.Id})";

    private void ClearProduct()
    {
        if (Selected is not { } row)
            return;
        _manual.Remove(row.Path);
        ReplaceRow(row, null);
    }

    private void ReplaceRow(FolderRow row, string? id)
    {
        var product = id == null ? null : _products.GetValueOrDefault(id) ?? new GogArchiveProduct(id, $"GOG {id}", null);
        var replacement = new FolderRow(row.Result with { ManualProduct = product });
        Folders = Folders.Select(entry => ReferenceEquals(entry, row) ? replacement : entry).ToArray();
        Selected = replacement;
    }

    public void Dispose()
    {
        _disposed = true;
        Scan.Cancel();
        Browse.Cancel();
    }

    public sealed class FolderRow
    {
        internal GogArchiveDirectoryResult Result { get; }
        public string Path => Result.RelativePath;
        public string Mapping { get; }
        public string Products { get; }
        public IReadOnlyList<PackageRow> Packages { get; }
        public IReadOnlyList<string> ProtectedFiles => Result.ProtectedFiles;

        internal FolderRow(GogArchiveDirectoryResult result)
        {
            Result = result;
            Mapping = GogArchiveStrings.Get("Mapping." + result.EffectiveMapping, result.EffectiveMapping.ToString());
            if (result.SharesProductWithAnotherDirectory)
                Mapping += " · " + GogArchiveStrings.Get("MultipleFolders", "Product appears in several folders");
            Products = string.Join(", ", result.EffectiveProducts.Select(ProductLabel));
            Packages = result.Packages.Select(package => new PackageRow(package)).ToArray();
        }
    }

    public sealed class PackageRow
    {
        public string Title { get; }
        public string Evidence { get; }
        public string Parts { get; }

        internal PackageRow(GogArchivePackageResult package)
        {
            Title = string.Join(" · ", new[] { package.Product.Title, package.Variant.Platform.ToString(),
                package.Variant.Language, package.Variant.GroupId, package.Variant.Version }.Where(value =>
                !string.IsNullOrWhiteSpace(value)));
            Evidence = GogArchiveStrings.Get("Evidence." + package.Evidence, package.Evidence.ToString());
            if (package.VariantAmbiguous)
                Evidence += " · " + GogArchiveStrings.Get("VariantAmbiguous", "Variant ambiguous");
            Parts = string.Join(Environment.NewLine, package.Parts.Select(part =>
                part.Name + " · " + GogArchiveStrings.Get("Part." + part.Status, part.Status.ToString())));
        }
    }
}
