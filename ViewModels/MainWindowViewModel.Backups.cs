using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Services;
using Retromind.Views;

namespace Retromind.ViewModels;

public partial class MainWindowViewModel
{
    private bool _startupMetadataBackupAttempted;
    private SettingsViewModel? _backupSettingsEditor;

    private async Task RestoreMetadataBackupAsync(MetadataBackupInfo backup, MetadataRestoreMode restoreMode)
    {
        if (HasStoreActivity)
            throw new InvalidOperationException(Resources.DownloadStrings.ExitBusy);
        _closingDownloads = true;
        OpenGameArchiveCommand.NotifyCanExecuteChanged();
        await _downloads.StopAsync();
        try
        {
            await _metadataBackups.RestoreAsync(backup, restoreMode);
            _audioService.StopMusic();
        }
        catch
        {
            ResumeDownloadsAfterCancelledClose();
            throw;
        }
    }

    private async Task RestoreCombinedMetadataAsync(MetadataRestoreReview review, System.Collections.Generic.IReadOnlyCollection<string> gogChoices)
    {
        if (HasStoreActivity) throw new InvalidOperationException(Resources.DownloadStrings.ExitBusy);
        _closingDownloads = true;
        OpenGameArchiveCommand.NotifyCanExecuteChanged();
        await _downloads.StopAsync();
        try
        {
            await _metadataBackups.RestoreCombinedAsync(review, gogChoices);
            _audioService.StopMusic();
        }
        catch
        {
            ResumeDownloadsAfterCancelledClose();
            throw;
        }
    }

    private async Task<bool> OpenMetadataBackupsAsync(Window owner)
    {
        var viewModel = new MetadataBackupViewModel(
            _metadataBackupService,
            _metadataBackups.CreateBackupAsync,
            RestoreMetadataBackupAsync,
            _metadataBackups.ShouldCreateAutomaticBackup(MetadataBackupReason.BeforeRestore),
            () => _settingsService.HasLoadFailure ? null : _currentSettings.Downloads)
        {
            CombinedRestore = RestoreCombinedMetadataAsync,
            CreateCancellableBackup = _metadataBackups.CreateBackupAsync
        };
        var dialog = new MetadataBackupView { DataContext = viewModel };
        return await dialog.ShowDialog<bool>(owner);
    }

    public async Task CreateStartupMetadataBackupIfEnabledAsync()
    {
        if (_startupMetadataBackupAttempted)
            return;

        _startupMetadataBackupAttempted = true;
        if (new MetadataRestoreTransaction(Retromind.Helpers.AppPaths.DataRoot).HasInterruptedAreas && CurrentWindow is { } reviewOwner)
            await ShowInfoDialog(reviewOwner, T("MetadataBackup.InterruptedAreas", "A previous metadata restore was interrupted. Open metadata backups and review the current archive state before continuing."));
        if (!_metadataBackups.ShouldCreateAutomaticBackup(MetadataBackupReason.OnStartup))
            return;

        try
        {
            await _metadataBackups.CreateBackupAsync(MetadataBackupReason.OnStartup);
        }
        catch (Exception ex)
        {
            if (CurrentWindow is { } owner)
            {
                var format = T(
                    "MetadataBackup.StartupFailedFormat",
                    "The automatic startup backup could not be created. Retromind will continue normally.\n\n{0}");
                await ShowInfoDialog(owner, string.Format(format, ex.Message));
            }
        }
    }
}
