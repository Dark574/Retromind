using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel : ViewModelBase, IDisposable
{
    public IAsyncRelayCommand? SearchUnrecordedFiles { get; internal set; }

    private readonly GogArchiveInventory _inventory;
    private readonly Func<DownloadSettings> _settings;
    private readonly LibraryHealthService? _libraryHealth;
    private string _root;
    private bool _disposed;

    internal GogArchiveInventoryViewModel(GogArchiveInventory inventory, Func<DownloadSettings> settings,
        Func<Task<string?>> chooseFolder, Func<string, Task<bool>> confirm, GogArchiveManifestStore? manifestStore = null,
        Func<DownloadSettings, string?, CancellationToken,
            Task<GogArchiveCleanupRun>>? runCleanup = null,
        Action<string?, GogArchiveOfferSnapshot?>? downloadInstaller = null,
        Func<string, CancellationToken, Task<bool>>? openFolder = null,
        MetadataBackupService? backupService = null, Func<string, Task>? openBackupRestore = null,
        AppSettings? profileSettings = null, Action? saveProfileSettings = null, LibraryHealthService? libraryHealth = null,
        Func<string, IReadOnlyList<string>, Task<bool>>? confirmRemoval = null,
        Func<GogArchiveLocalInstaller, Task>? installLocal = null, Func<string, Task>? showInstallError = null,
        ItchArchiveStore? itchArchiveStore = null,
        Func<DesktopItchWorkflow.ArchiveAction, ItchArchiveStore.Entry?, Task>? itchArchiveAction = null,
        Func<Task>? importLocalArchive = null,
        Services.Downloads.DownloadManagerService? removalQueue = null,
        Func<RemovalPrompt, Task<bool>>? confirmDeletion = null, Func<Task>? openGameArchiveSettings = null)
    {
        OpenGameArchiveSettings = new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(openGameArchiveSettings ?? (() => Task.CompletedTask), () => openGameArchiveSettings != null);
        _inventory = inventory;
        _removalQueue = removalQueue;
        _confirmDeletion = confirmDeletion ?? (prompt => confirm(prompt.Message + Environment.NewLine +
            string.Join(Environment.NewLine, prompt.Files)));
        if (removalQueue != null) removalQueue.Changed += RemovalUsageChanged;
        _settings = settings;
        _libraryHealth = libraryHealth;
        _manifestStore = manifestStore ?? new GogArchiveManifestStore(checks: inventory.CheckStore);
        _confirm = confirm;
        _chooseFolder = chooseFolder;
        _openFolder = openFolder;
        _profileSettings = profileSettings;
        _saveProfileSettings = saveProfileSettings;
        ArchiveColumns.Restore(profileSettings?.GogArchiveOverviewColumnWidths, includeFolder: false);
        ImportColumns.Restore(profileSettings?.GogArchiveImportColumnWidths, includeFolder: true);
        var configured = settings().EffectiveGogArchiveDirectory;
        _root = string.IsNullOrWhiteSpace(configured) ? GogInstallerArchive.DefaultRoot : configured;
        _configuredArchiveRoot = _root;
        Browse = new AsyncRelayCommand(async ct =>
        {
            if (await chooseFolder() is { } path && !_disposed)
            {
                Root = path;
                await LoadAssignmentsAsync(ct);
            }
        }, () => !IsTargetLocked);
        LoadAssignments = new AsyncRelayCommand(LoadAssignmentsAsync,
            () => !_disposed && !IsManifestBusy && !IsPackageBusy && !string.IsNullOrWhiteSpace(Root));
        ChangeProductFolder = new AsyncRelayCommand<ArchiveTableRow>(ChangeProductFolderAsync, CanManageProductFolder);
        RemoveProductAssignment = new AsyncRelayCommand<ArchiveTableRow>(RemoveAssignmentAsync, CanManageProductFolder);
        OpenProductFolder = new AsyncRelayCommand<ArchiveTableRow>(OpenProductFolderAsync,
            row => _openFolder != null && CanManageProductFolder(row));
        ConfigureRecovery(backupService, openBackupRestore);
        ConfigureImport();
        ConfigureCleanup(runCleanup, confirmRemoval ?? ((message, files) =>
            confirm(message + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, files))));
        OpenLocalImport = new AsyncRelayCommand(async () =>
        {
            var selection = _settings();
            if (openGameArchiveSettings != null && selection.GameArchiveRoot == null &&
                !await Task.Run(() => Services.Stores.GameArchiveConfiguration.HasLegacyArchive(selection, Helpers.AppPaths.DataRoot)))
                await openGameArchiveSettings();
            else if (!_disposed) OpenImportFromOverview();
        });
        ConfigureIntegrity();
        ConfigureArchiveManager(downloadInstaller);
        ConfigureLocalInstall(installLocal, showInstallError);
        ConfigureGameArchive(itchArchiveStore, itchArchiveAction, showInstallError);
        HasLocalArchiveImport = importLocalArchive != null;
        ImportLocalArchive = new AsyncRelayCommand(importLocalArchive ?? (() => Task.CompletedTask), () => !_disposed && HasLocalArchiveImport);
        Cancel = new RelayCommand(() => CancelWork(GogArchiveVerificationCancellationReason.CancelButton),
            () => OpenRecovery.CanBeCanceled ||
            LoadAssignments.CanBeCanceled ||
            FindImportSuggestions.CanBeCanceled || SaveAndVerifyImport.CanBeCanceled || SaveImportAssignments.CanBeCanceled || ResumeImport.CanBeCanceled ||
            IgnoreSelectedImports.CanBeCanceled || RestoreIgnoredImports.CanBeCanceled ||
            OpenIgnoredInventory.CanBeCanceled || RefreshIgnoredInventory.CanBeCanceled || ReleaseIgnoredSelection.CanBeCanceled ||
            IgnoreArchiveFinding.CanBeCanceled || IgnoreProductFinding.CanBeCanceled ||
            ReviewOpenImports.CanBeCanceled || ContinueImportReview.CanBeCanceled ||
            ResolveImportTitle.CanBeCanceled || ResolveImportDlcs.CanBeCanceled ||
            CheckCleanup.CanBeCanceled || CanCancelApprovals || RetryCleanup.CanBeCanceled || RemoveReviewedInstaller.CanBeCanceled ||
            CheckIntegrity.CanBeCanceled || CheckInstallerIntegrity.CanBeCanceled || RebindIntegrity.CanBeCanceled ||
            CompareProductInstallers.CanBeCanceled || RunLocalArchiveCheck.CanBeCanceled || VerifySelectedInstaller.CanBeCanceled);
        foreach (var command in new[] { OpenRecovery, LoadAssignments,
                     FindImportSuggestions, SaveAndVerifyImport, SaveImportAssignments, ResumeImport,
                     ReviewOpenImports, ContinueImportReview, ResolveImportTitle, ResolveImportDlcs,
                     IgnoreSelectedImports, RestoreIgnoredImports, OpenIgnoredInventory, RefreshIgnoredInventory,
                     ReleaseIgnoredSelection, IgnoreArchiveFinding, IgnoreProductFinding,
                     CheckCleanup, RetryCleanup, RemoveReviewedInstaller, RevokeOriginal,
                     CheckIntegrity, CheckInstallerIntegrity, RebindIntegrity, CompareProductInstallers,
                     RunLocalArchiveCheck, VerifySelectedInstaller })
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
    public bool HasLocalArchiveImport { get; }
    public IAsyncRelayCommand ImportLocalArchive { get; }
    public IRelayCommand Cancel { get; }
    public bool IsTargetLocked => IsPackageBusy || IsManifestBusy;

    public string Root
    {
        get => _root;
        set
        {
            if (!SetProperty(ref _root, value ?? string.Empty))
                return;
            ClearArchiveRefresh();
            LeaveIgnoredInventory();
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
        _overviewReadCancellation?.Cancel();
        if (_removalQueue != null) _removalQueue.Changed -= RemovalUsageChanged;
        ResetRemoval();
        _itchArchiveLoad?.Cancel();
        _localConnectionTimer.Stop();
        _localRead?.Cancel();
        VerifyLocalPackage?.Cancel();
        ReviewGogCleanup.Cancel();
        ClearArchiveRefresh();
        _inventory.CatalogAccountChanged -= OnCatalogAccountChanged;
        CancelWork(GogArchiveVerificationCancellationReason.ViewModelDisposed);
        InstallSelectedArchive.Cancel();
        Browse.Cancel();
    }
}
