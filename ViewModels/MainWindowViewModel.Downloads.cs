using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;

namespace Retromind.ViewModels;

public partial class MainWindowViewModel
{
    private bool _closingDownloads;
    private bool _downloadsReady;
    private bool _isGameArchiveConfigured;
    private volatile bool _hasDownloadRecovery;
    private volatile DownloadState _downloadActivity;
    private volatile IReadOnlySet<(string ItemId, string? StoreGameId)> _pendingGogInstallations =
        ImmutableHashSet<(string, string?)>.Empty;

    private bool _hasOutstandingDownloads;
    public bool HasDownloadRecovery => _hasDownloadRecovery;
    public bool ShowDownloadManagerButton => !_currentSettings.Downloads.DownloadManagerDisabled || _hasOutstandingDownloads;
    public string DownloadManagerLabel => _currentSettings.Downloads.DownloadManagerDisabled
        ? T("Downloads.ActiveOrders", "Download orders") : DownloadStrings.Title;
    internal bool HasPendingGogArchive(MediaItem item) => _gogWorkflow.HasPendingDirectArchive(item);
    public bool IsGameArchiveConfigured => _isGameArchiveConfigured;
    public IReadOnlySet<(string ItemId, string? StoreGameId)> PendingGogInstallations => _pendingGogInstallations;
    public bool IsDownloadManagerActive => _downloadActivity is DownloadState.Downloading or DownloadState.Installing;
    public string DownloadManagerToolTip => _downloadActivity switch
    {
        DownloadState.Downloading => T("Downloads.State.Downloading", "Preparing or downloading"),
        DownloadState.Installing => T("Downloads.State.Installing", "Installing"),
        _ when HasDownloadRecovery =>
            T("Downloads.RecoveryAvailable", "A game installation may need repair. Open the download manager."),
        _ => DownloadManagerLabel
    };

    private void OnDownloadQueueChanged()
    {
        var status = _downloads.GetQueueStatus();
        if (status.Activity.GetValueOrDefault() != _downloadActivity || status.NeedsRepair != _hasDownloadRecovery ||
            !ReferenceEquals(status.PendingGogInstallations, _pendingGogInstallations) ||
            _hasOutstandingDownloads != _downloads.HasOutstandingDownloads)
            UiThreadHelper.Post(RefreshDownloadQueueStatus);
    }

    private void RefreshDownloadQueueStatus()
    {
        var status = _downloads.GetQueueStatus();
        var activity = status.Activity.GetValueOrDefault();
        if (_hasOutstandingDownloads != _downloads.HasOutstandingDownloads)
        {
            _hasOutstandingDownloads = _downloads.HasOutstandingDownloads;
            OnPropertyChanged(nameof(ShowDownloadManagerButton));
        }
        if (activity != _downloadActivity || status.NeedsRepair != _hasDownloadRecovery)
        {
            _downloadActivity = activity;
            _hasDownloadRecovery = status.NeedsRepair;
            OnPropertyChanged(nameof(IsDownloadManagerActive));
            OnPropertyChanged(nameof(HasDownloadRecovery));
            OnPropertyChanged(nameof(DownloadManagerToolTip));
        }

        if (!ReferenceEquals(status.PendingGogInstallations, _pendingGogInstallations))
        {
            _pendingGogInstallations = status.PendingGogInstallations;
            OnPropertyChanged(nameof(PendingGogInstallations));
        }
    }

    internal bool HasStoreActivity => _downloads.HasStoreActivity || _itchWorkflow.HasForegroundOperation || _localInstallActive;

    [RelayCommand]
    private void OpenDownloads() => _downloads.ShowDownloads(GetCurrentSelectedItem());

    private void RefreshGameArchiveVisibility()
    {
        OnPropertyChanged(nameof(ShowDownloadManagerButton));
        OnPropertyChanged(nameof(DownloadManagerLabel));
        var settings = _currentSettings.Downloads ?? new DownloadSettings();
        var configured = !settings.GameArchiveDisabled && GameArchiveConfiguration.IsConfigured(settings, AppPaths.DataRoot);
        if (configured == _isGameArchiveConfigured)
            return;
        _isGameArchiveConfigured = configured;
        OnPropertyChanged(nameof(IsGameArchiveConfigured));
    }

    private bool CanOpenGameArchive() => _loadDataTcs.Task.IsCompleted && !_closingDownloads;

    [RelayCommand(CanExecute = nameof(CanOpenGameArchive))]
    private void OpenGameArchive() => _downloads.ShowGameArchive();

    internal void ResumeAfterCancelledClose()
    {
        if (Volatile.Read(ref _cleanupOnce) != 0 || RequiresRestartAfterRestore)
            return;
        _launcherService.ResumeAfterCancelledShutdown();
        _persistence.ResumeAfterCancelledShutdown();
        ResumeDownloadsAfterCancelledClose();
        if (_resumeStartupWarmupAfterClose)
        {
            _resumeStartupWarmupAfterClose = false;
            StartStartupWarmup();
        }
    }

    internal void ResumeDownloadsAfterCancelledClose()
    {
        _bigModeSession.ResumeAfterCancelledShutdown();
        _closingDownloads = false;
        OpenGameArchiveCommand.NotifyCanExecuteChanged();
        if (_downloadsReady && !_metadataBackups.RequiresRestart)
            _downloads.Start();
    }
}
