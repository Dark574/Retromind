using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel : ViewModelBase, IDisposable
{
    private readonly GogArchiveInventory _inventory;
    private readonly Func<DownloadSettings> _settings;
    private string _root;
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
        ChangeProductFolder = new AsyncRelayCommand<ArchiveTableRow>(ChangeProductFolderAsync, CanManageProductFolder);
        RemoveProductAssignment = new AsyncRelayCommand<ArchiveTableRow>(RemoveAssignmentAsync, CanManageProductFolder);
        OpenProductFolder = new AsyncRelayCommand<ArchiveTableRow>(OpenProductFolderAsync,
            row => _openFolder != null && CanManageProductFolder(row));
        RestoreManifest = new AsyncRelayCommand(RestoreManifestAsync, () =>
            !_disposed && !IsTargetLocked && _manifest?.Status is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Recoverable);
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
            () => FindRecovery.CanBeCanceled || LoadReceipts.CanBeCanceled ||
            LoadAssignments.CanBeCanceled || CheckUpdates.CanBeCanceled || CheckProductOffer.CanBeCanceled ||
            FindImportSuggestions.CanBeCanceled || SaveAndVerifyImport.CanBeCanceled || SaveImportAssignments.CanBeCanceled || ResumeImport.CanBeCanceled ||
            IgnoreSelectedImports.CanBeCanceled || RestoreIgnoredImports.CanBeCanceled ||
            ReviewOpenImports.CanBeCanceled || ContinueImportReview.CanBeCanceled ||
            ResolveImportTitle.CanBeCanceled || ResolveImportDlcs.CanBeCanceled ||
            CheckCleanup.CanBeCanceled || CanCancelApprovals || RetryCleanup.CanBeCanceled || RemoveReviewedInstaller.CanBeCanceled ||
            CheckIntegrity.CanBeCanceled || CheckInstallerIntegrity.CanBeCanceled || CompareProductInstallers.CanBeCanceled);
        foreach (var command in new[] { FindRecovery, LoadReceipts, LoadAssignments, CheckUpdates,
                     CheckProductOffer, FindImportSuggestions, SaveAndVerifyImport, SaveImportAssignments, ResumeImport,
                     ReviewOpenImports, ContinueImportReview, ResolveImportTitle, ResolveImportDlcs,
                     IgnoreSelectedImports, RestoreIgnoredImports,
                     CheckCleanup, RetryCleanup, RemoveReviewedInstaller, ApproveOriginal, RevokeOriginal, LoadOriginalVariants,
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
    }

    public IAsyncRelayCommand Browse { get; }
    public IRelayCommand Cancel { get; }
    public bool IsTargetLocked => IsPackageBusy || IsManifestBusy;

    public string Root
    {
        get => _root;
        set
        {
            if (!SetProperty(ref _root, value ?? string.Empty))
                return;
            _preferredImportPath = null;
            LastImportVerification = null;
            ResetImportPreview();
            ResetIntegrityPresentation();
            SetManifest(null);
            RefreshLocalArchiveCheck();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _inventory.CatalogAccountChanged -= OnCatalogAccountChanged;
        CancelWork(GogArchiveVerificationCancellationReason.ViewModelDisposed);
        Browse.Cancel();
    }
}
