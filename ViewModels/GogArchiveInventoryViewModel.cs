using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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

public sealed partial class GogArchiveInventoryViewModel : ViewModelBase, IDisposable
{
    private readonly GogArchiveInventory _inventory;
    private readonly Func<DownloadSettings> _settings;
    private IReadOnlyDictionary<string, GogArchiveProduct> _products = new Dictionary<string, GogArchiveProduct>();
    private string _root;
    private string _status = string.Empty;
    private IReadOnlyList<string> _productOptions = [];
    private IReadOnlyList<FolderRow> _folders = [];
    private FolderRow? _selected;
    private bool _disposed;

    internal GogArchiveInventoryViewModel(GogArchiveInventory inventory, Func<DownloadSettings> settings,
        Func<Task<string?>> chooseFolder, Func<string, Task<bool>> confirm, GogArchiveManifestStore? manifestStore = null,
        Func<IReadOnlyList<GogArchiveDownload>, int>? enqueueArchive = null,
        Func<DownloadSettings, string?, IReadOnlyList<GogArchiveCleanupApproval>?, CancellationToken,
            Task<GogArchiveCleanupRun>>? runCleanup = null,
        Action<string?, GogArchiveOfferSnapshot?>? downloadInstaller = null,
        Func<string, CancellationToken, Task<bool>>? openFolder = null)
    {
        _inventory = inventory;
        _settings = settings;
        _manifestStore = manifestStore ?? new GogArchiveManifestStore();
        _confirm = confirm;
        _chooseFolder = chooseFolder;
        _openFolder = openFolder;
        var configured = settings().GogArchiveDirectory;
        _root = string.IsNullOrWhiteSpace(configured) ? GogInstallerArchive.DefaultRoot : configured;
        Scan = new AsyncRelayCommand(ScanAsync, () => !IsPackageBusy && !string.IsNullOrWhiteSpace(Root));
        Browse = new AsyncRelayCommand(async () =>
        {
            if (await chooseFolder() is { } path && !_disposed)
            {
                Root = path;
                await LoadAssignmentsAsync(CancellationToken.None);
            }
        }, () => !IsTargetLocked);
        LoadAssignments = new AsyncRelayCommand(LoadAssignmentsAsync,
            () => !IsManifestBusy && !IsPackageBusy && !string.IsNullOrWhiteSpace(Root));
        Assign = new AsyncRelayCommand(SaveAssignmentAsync, () => CanSubmitFolderAssignment);
        ChangeProductFolder = new AsyncRelayCommand<ArchiveTableRow>(ChangeProductFolderAsync, CanManageProductFolder);
        RemoveProductAssignment = new AsyncRelayCommand<ArchiveTableRow>(RemoveAssignmentAsync, CanManageProductFolder);
        OpenProductFolder = new AsyncRelayCommand<ArchiveTableRow>(OpenProductFolderAsync,
            row => _openFolder != null && CanManageProductFolder(row));
        RestoreManifest = new AsyncRelayCommand(RestoreManifestAsync, () =>
            !_disposed && !IsTargetLocked && _manifest?.Status is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Recoverable);
        AdoptSelected = new AsyncRelayCommand(AdoptSelectedAsync, CanAdoptSelected);
        AdoptBulk = new AsyncRelayCommand(ct => AdoptAsync(null, ct), CanAdopt);
        LoadReceipts = new AsyncRelayCommand(LoadReceiptsAsync, () => !IsPackageBusy && !IsManifestBusy &&
            _manifest?.Status == GogArchiveManifestStatus.Ready);
        FindRecovery = new AsyncRelayCommand(FindRecoveryAsync, CanFindRecovery);
        RecoverSelected = new AsyncRelayCommand(RecoverSelectedAsync, () =>
            CanFindRecovery() && _recoveryPlan?.Proposals.Count > 0);
        CheckUpdates = new AsyncRelayCommand(ct => CheckArchiveAsync(null, ct), CanCheckArchive);
        CheckProductOffer = new AsyncRelayCommand(ct => CheckArchiveAsync(SelectedOverviewProduct?.Id, ct),
            () => CanCheckArchive() && SelectedOverviewProduct != null);
        ConfigureArchiveDownloads(enqueueArchive);
        ConfigureImport();
        ConfigureCleanup(runCleanup);
        ConfigureOriginalApprovals();
        OpenLocalImport = new RelayCommand(OpenImportFromOverview);
        ConfigureIntegrity();
        ConfigureArchiveManager(downloadInstaller);
        Cancel = new RelayCommand(() => CancelWork(GogArchiveVerificationCancellationReason.CancelButton),
            () => Scan.CanBeCanceled || AdoptSelected.CanBeCanceled ||
            AdoptBulk.CanBeCanceled || FindRecovery.CanBeCanceled || LoadReceipts.CanBeCanceled ||
            LoadAssignments.CanBeCanceled || CheckUpdates.CanBeCanceled || CheckProductOffer.CanBeCanceled ||
            FindImportSuggestions.CanBeCanceled || SaveAndVerifyImport.CanBeCanceled || SaveImportAssignments.CanBeCanceled || ResumeImport.CanBeCanceled ||
            IgnoreSelectedImports.CanBeCanceled || RestoreIgnoredImports.CanBeCanceled ||
            ReviewOpenImports.CanBeCanceled || ContinueImportReview.CanBeCanceled ||
            ResolveImportTitle.CanBeCanceled || ResolveImportDlcs.CanBeCanceled ||
            CheckCleanup.CanBeCanceled || CanCancelApprovals || RetryCleanup.CanBeCanceled || RemoveReviewedInstaller.CanBeCanceled ||
            CheckIntegrity.CanBeCanceled || CheckInstallerIntegrity.CanBeCanceled || CompareProductInstallers.CanBeCanceled);
        foreach (var command in new[] { AdoptSelected, AdoptBulk, FindRecovery, LoadReceipts, LoadAssignments, CheckUpdates,
                     CheckProductOffer, FindImportSuggestions, SaveAndVerifyImport, SaveImportAssignments, ResumeImport,
                     ReviewOpenImports, ContinueImportReview, ResolveImportTitle, ResolveImportDlcs,
                     IgnoreSelectedImports, RestoreIgnoredImports,
                     CheckCleanup, RetryCleanup, RemoveReviewedInstaller, ApproveOriginal, RevokeOriginal,
                     ApproveMarkedOriginals, ExcludeMarkedOriginals, RevokeMarkedOriginals, FinishOriginalApprovals, LoadOriginalVariants,
                     CheckIntegrity, CheckInstallerIntegrity, CompareProductInstallers })
            command.PropertyChanged += (_, _) =>
            {
                Cancel.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(IsCleanupCancellable));
                OnPropertyChanged(nameof(CanCancelApprovals));
            };
        LoadAssignments.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(IAsyncRelayCommand.IsRunning) && !LoadAssignments.IsRunning)
                TryRefreshPublishedArchive();
        };
        _inventory.CatalogAccountChanged += OnCatalogAccountChanged;
        Scan.PropertyChanged += (_, _) =>
        {
            Cancel.NotifyCanExecuteChanged();
            Browse.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(IsScanning));
            OnPropertyChanged(nameof(IsTargetLocked));
            OnPropertyChanged(nameof(IsWorking));
            RefreshPackageCommands();
        };
    }

    public IAsyncRelayCommand Scan { get; }
    public IAsyncRelayCommand Browse { get; }
    public IRelayCommand Cancel { get; }
    public bool IsScanning => Scan.IsRunning;
    public bool IsTargetLocked => IsWorking || IsManifestBusy;
    public bool IsWorking => IsScanning || IsPackageBusy;

    public string Root
    {
        get => _root;
        set
        {
            if (!SetProperty(ref _root, value ?? string.Empty))
                return;
            _products = new Dictionary<string, GogArchiveProduct>();
            Folders = [];
            Selected = null;
            ProductOptions = [];
            _newOriginals.Clear();
            _preferredImportPath = null;
            LastImportVerification = null;
            ResetImportPreview();
            ResetIntegrityPresentation();
            SetManifest(null);
            RefreshLocalArchiveCheck();
            AssignmentPath = string.Empty;
            ManualId = string.Empty;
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
            SelectedPackage = null;
            RefreshProductOptions();
        }
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        var root = Root;
        var selection = ConfirmedSelectionFor(root) ?? new DownloadSettings { GogArchiveDirectory = root };
        var liveFolders = new ObservableCollection<FolderRow>();
        Folders = liveFolders;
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
        var completedDirectories = new Progress<IReadOnlyList<GogArchiveDirectoryResult>>(batch =>
        {
            if (_disposed || ct.IsCancellationRequested || !ReferenceEquals(Folders, liveFolders))
                return;
            foreach (var folder in batch)
                liveFolders.Add(new FolderRow(folder));
        });
        try
        {
            var result = await _inventory.ScanAsync(selection, progress: progress, ct: ct,
                completedDirectories: completedDirectories);
            if (_disposed || root != Root)
                return;
            var selectedPath = Selected?.Path;
            _products = result.Products.ToDictionary(product => product.Id, StringComparer.Ordinal);
            Folders = result.Directories.Select(folder => new FolderRow(folder)).ToArray();
            Selected = Folders.FirstOrDefault(row => row.Path == selectedPath);
            RefreshProductOptions();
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

    private void RefreshProductOptions()
    {
        ProductOptions = (_importPreview?.Products ?? []).Concat(_products.Values).Concat(Selected?.Result.Products ?? [])
            .DistinctBy(product => product.Id).Select(ProductLabel).Order(StringComparer.CurrentCulture).ToArray();
    }

    private GogArchiveProduct? LookupProduct(string id) =>
        _importPreview?.Products.FirstOrDefault(product => product.Id == id) ??
        _products.GetValueOrDefault(id) ?? Selected?.Result.Products.FirstOrDefault(product => product.Id == id);

    private string? SelectedProductId()
    {
        var value = ManualId.Trim();
        if (GogInstallService.IsArchiveProductId(value))
            return value;
        var start = value.LastIndexOf(" (", StringComparison.Ordinal);
        if (start < 0 || !value.EndsWith(')'))
            return null;
        var id = value[(start + 2)..^1];
        return LookupProduct(id) is { } product && ProductLabel(product) == value ? id : null;
    }

    private static string ProductLabel(GogArchiveProduct product) => $"{product.Title} ({product.Id})";

    public void Dispose()
    {
        _disposed = true;
        _inventory.CatalogAccountChanged -= OnCatalogAccountChanged;
        CancelWork(GogArchiveVerificationCancellationReason.ViewModelDisposed);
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
        internal GogArchivePackageResult Result { get; }

        internal PackageRow(GogArchivePackageResult package)
        {
            Result = package;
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
