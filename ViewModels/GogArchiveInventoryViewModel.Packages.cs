using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private bool _packageBusy;

    public bool IsPackageBusy
    {
        get => _packageBusy;
        private set
        {
            if (!SetProperty(ref _packageBusy, value))
                return;
            OnPropertyChanged(nameof(IsTargetLocked));
            Browse.NotifyCanExecuteChanged();
            RefreshAssignmentCommands();
        }
    }

    private void RefreshPackageCommands()
    {
        OpenRecovery.NotifyCanExecuteChanged();
        RestoreManifest.NotifyCanExecuteChanged();
        OpenBackupRestore.NotifyCanExecuteChanged();
        ReviewReconstruction.NotifyCanExecuteChanged();
        RecoverSelected.NotifyCanExecuteChanged();
        CheckIntegrity?.NotifyCanExecuteChanged();
        CheckInstallerIntegrity?.NotifyCanExecuteChanged();
        RebindIntegrity?.NotifyCanExecuteChanged();
        DownloadInstaller?.NotifyCanExecuteChanged();
        InstallSelectedArchive?.NotifyCanExecuteChanged();
        DownloadProductInstaller?.NotifyCanExecuteChanged();
        CompareProductInstallers?.NotifyCanExecuteChanged();
        RefreshImportCommands();
        RefreshCleanupCommands();
        TryRefreshConfiguredArchive();
        TryRefreshPublishedArchive();
    }

    private void CancelWork(GogArchiveVerificationCancellationReason reason)
    {
        _verificationCancellation?.Record(reason);
        OpenRecovery.Cancel();
        LoadAssignments.Cancel();
        FindImportSuggestions.Cancel();
        ReviewOpenImports.Cancel();
        ContinueImportReview.Cancel();
        ResolveImportTitle.Cancel();
        ResolveImportDlcs.Cancel();
        SaveAndVerifyImport.Cancel();
        SaveImportAssignments.Cancel();
        IgnoreSelectedImports.Cancel();
        RestoreIgnoredImports.Cancel();
        OpenIgnoredInventory.Cancel();
        RefreshIgnoredInventory.Cancel();
        ReleaseIgnoredSelection.Cancel();
        OpenIgnoredFolder.Cancel();
        IgnoreArchiveFinding.Cancel();
        IgnoreProductFinding.Cancel();
        ResumeImport.Cancel();
        VerifySelectedInstaller.Cancel();
        RunLocalArchiveCheck.Cancel();
        CompareProductInstallers.Cancel();
        ChangeProductFolder.Cancel();
        OpenProductFolder.Cancel();
        CheckCleanup.Cancel();
        RevokeOriginal.Cancel();
        RetryCleanup.Cancel();
        RemoveReviewedInstaller.Cancel();
        CheckIntegrity.Cancel();
        CheckInstallerIntegrity.Cancel();
        RebindIntegrity.Cancel();
    }

}
