using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Retromind.Views;
using Retromind.Services.Downloads;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;

namespace Retromind.ViewModels;

public partial class SettingsViewModel
{
    private static readonly GogUpdateInterval[] GogUpdateIntervals = Enum.GetValues<GogUpdateInterval>();

    public sealed record UpdateModeOption(AutomaticUpdateMode Mode, string Label);
    public UpdateModeOption[] DownloadUpdateModes =>
    [
        new(AutomaticUpdateMode.Disabled, T("Downloads.ModeDisabled", "Disabled")),
        new(AutomaticUpdateMode.DownloadOnly, T("Downloads.ModeDownloadOnly", "Download only")),
        new(AutomaticUpdateMode.DownloadAndInstall, T("Downloads.ModeInstall", "Download and install when safe"))
    ];

    private DownloadSettings DownloadOptions
    {
        get => _appSettings.Downloads ?? new();
        set => _appSettings.Downloads = value;
    }

    public bool EnableGameArchive
    {
        get => !DownloadOptions.GameArchiveDisabled;
        set
        {
            if (value == EnableGameArchive) return;
            var options = DownloadOptions with { GameArchiveDisabled = !value, FirstArchiveInstallHintPending = false };
            DownloadOptions = value ? options : options.ProtectExistingInstallers().ProtectItchPackages();
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanConfigureGogArchive));
            OnPropertyChanged(nameof(CanConfigureItchCleanup));
            OnPropertyChanged(nameof(AutomaticGogCleanupEnabled));
            OnPropertyChanged(nameof(ImportedGogCleanupEnabled));
            OnPropertyChanged(nameof(AutomaticItchCleanupEnabled));
        }
    }

    public bool EnableDownloadManager
    {
        get => !DownloadOptions.DownloadManagerDisabled;
        set
        {
            if (value == EnableDownloadManager) return;
            DownloadOptions = DownloadOptions with { DownloadManagerDisabled = !value };
            OnPropertyChanged();
        }
    }

    public string EnableGameArchiveLabel => T("Downloads.EnableGameArchive", "Enable game archive");
    public string EnableDownloadManagerLabel => T("Downloads.EnableDownloadManager", "Enable Download Manager");
    public string DownloadModeHint => T("Downloads.FeatureModeHint",
        "Existing archives are preserved when disabled. Automatic removal must be authorized again after reactivation. Existing download orders remain accessible when action is required.");

    public int DownloadUpdateModeIndex
    {
        get => (int)DownloadOptions.AutomaticUpdates;
        set
        {
            if (Enum.IsDefined((AutomaticUpdateMode)value))
                DownloadOptions = DownloadOptions with { AutomaticUpdates = (AutomaticUpdateMode)value };
        }
    }

    public string[] GameplayDownloadModes =>
    [
        T("Downloads.GameplayContinue", "Keep downloading (default)"),
        T("Downloads.GameplayPauseAll", "Pause for all games"),
        T("Downloads.GameplayPauseSelected", "Pause for selected games")
    ];

    public int GameplayDownloadModeIndex
    {
        get => Enum.IsDefined(DownloadOptions.GameplayDownloads) ? (int)DownloadOptions.GameplayDownloads : 0;
        set
        {
            if (Enum.IsDefined((GameplayDownloadMode)value) && DownloadOptions.GameplayDownloads != (GameplayDownloadMode)value)
            {
                DownloadOptions = DownloadOptions with { GameplayDownloads = (GameplayDownloadMode)value };
                OnPropertyChanged();
            }
        }
    }

    public string GameplayDownloadHint => T("Downloads.GameplayHint",
        "All games includes every title Retromind starts and can reliably track. For selected games, use the checkbox in the media editor.");

    public string[] GogUpdateIntervalOptions => GogUpdateIntervals.Select(interval => interval switch
    {
        GogUpdateInterval.Hours24 => T("Downloads.GogUpdateEveryDay", "Every 24 hours (default)"),
        GogUpdateInterval.Days7 => T("Downloads.GogUpdateEveryWeek", "Every 7 days"),
        _ => string.Format(T("Downloads.GogUpdateEveryHours", "Every {0} hours"), (int)interval)
    }).ToArray();

    public int GogUpdateIntervalIndex
    {
        get => Array.IndexOf(GogUpdateIntervals, DownloadSettings.NormalizeGogUpdateInterval(DownloadOptions.GogUpdateCheckInterval));
        set
        {
            if (value >= 0 && value < GogUpdateIntervals.Length && DownloadOptions.GogUpdateCheckInterval != GogUpdateIntervals[value])
            {
                DownloadOptions = DownloadOptions with { GogUpdateCheckInterval = GogUpdateIntervals[value] };
                OnPropertyChanged();
            }
        }
    }

    public bool LimitDownloadWindow
    {
        get => DownloadOptions.LimitToTimeWindow;
        set => DownloadOptions = DownloadOptions with { LimitToTimeWindow = value };
    }

    public TimeSpan? DownloadWindowStart
    {
        get => DownloadOptions.WindowStart.ToTimeSpan();
        set
        {
            if (value is { } time)
                DownloadOptions = DownloadOptions with { WindowStart = TimeOnly.FromTimeSpan(time) };
        }
    }

    public TimeSpan? DownloadWindowEnd
    {
        get => DownloadOptions.WindowEnd.ToTimeSpan();
        set
        {
            if (value is { } time)
                DownloadOptions = DownloadOptions with { WindowEnd = TimeOnly.FromTimeSpan(time) };
        }
    }

    public decimal? DownloadSpeedLimit
    {
        get => DownloadOptions.MegabytesPerSecond;
        set => DownloadOptions = DownloadOptions with { MegabytesPerSecond = value ?? 0 };
    }

    [RelayCommand]
    private async Task ConfirmGogArchiveAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            (desktop.Windows.LastOrDefault(window => window.IsActive) ?? desktop.MainWindow) is not { } owner)
            return;

        var settings = DownloadOptions;
        try
        {
            var path = await Task.Run(() => GogInstallerArchive.GetArchiveRoot(settings));
            var prompt = T("Downloads.ArchiveConfirmFormat",
                "Confirm this archive directory when the intended drive is connected. The folder will be created if it does not exist.\n\n{0}\n\nNewly configured archives keep all installer versions. Automatic cleanup requires separate confirmation.");
            if (!await DesktopDialogs.ShowConfirmAsync(owner, string.Format(prompt, path)) ||
                settings != DownloadOptions)
                return;

            var confirmed = await Task.Run(() => GogArchiveVolume.ConfirmWithRetention(settings));
            if (!_disposed && DownloadOptions == settings && ArchiveConfigurationCurrent)
            {
                _originalArchiveSettings ??= _targetSettings.Downloads;
                DownloadOptions = confirmed;
            }
            RefreshGogRetentionStatus();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await DesktopDialogs.ShowInfoAsync(owner, ex is GogArchiveMarkerMissingException ? ex.Message :
                GogArchiveVolume.Message(GogArchivePublication.StorageFailure(ex) ?? DownloadReason.ArchiveVolumeUnverified));
        }
    }

    public bool KeepGogOfflineInstallers
    {
        get => DownloadOptions.KeepGogInstallers;
        set => DownloadOptions = DownloadOptions with { KeepGogInstallers = value };
    }

    public string GogRetentionStatus => _archiveRetentionStatus;
    public bool AutomaticGogCleanupEnabled => DownloadOptions.ConfirmedGogCleanupConsent != null;
    public bool ImportedGogCleanupEnabled => DownloadOptions.ConfirmedGogImportedCleanupConsent != null;
    public bool CanConfigureItchCleanup => !DownloadOptions.GameArchiveDisabled && DownloadOptions.ItchArchiveIdentity != null && !DownloadOptions.ArchiveRemovalLimited;
    public bool AutomaticItchCleanupEnabled => DownloadOptions.ConfirmedItchCleanupConsent != null;

    [RelayCommand]
    private async Task ToggleItchCleanupAsync()
    {
        if (AutomaticItchCleanupEnabled)
        {
            DownloadOptions = DownloadOptions.ProtectItchPackages();
            OnPropertyChanged(nameof(AutomaticItchCleanupEnabled));
            return;
        }
        if (!CanConfigureItchCleanup || Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            (desktop.Windows.LastOrDefault(window => window.IsActive) ?? desktop.MainWindow) is not { } owner) return;
        try
        {
            await ConfirmItchCleanupAsync(() => DesktopDialogs.ShowConfirmAsync(owner,
                GameArchiveStrings.Get("ItchCleanup.Confirm", "Remove clearly superseded itch.io packages permanently after future successful archive downloads?"),
                GameArchiveStrings.ItchCleanupRemove, preferCancel: true));
        }
        catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException)
        {
            await DesktopDialogs.ShowInfoAsync(owner, GameArchiveStrings.Get("ItchCleanup.Unavailable", "Confirm the archive before enabling automatic removal."));
        }
        finally { OnPropertyChanged(nameof(AutomaticItchCleanupEnabled)); }
    }

    internal async Task ConfirmItchCleanupAsync(Func<Task<bool>> confirm)
    {
        var settings = DownloadOptions;
        var store = new ItchArchiveStore(AppPaths.DataRoot);
        var target = await Task.Run(() => store.Current(settings));
        if (settings.ConfirmedItchCleanupConsent != null || !await confirm() || _disposed || DownloadOptions != settings) return;
        var approved = await Task.Run(() => store.AllowFutureCleanup(settings));
        if (!_disposed && DownloadOptions == settings && approved.ItchCleanupApproval?.Archive == target.Id)
            DownloadOptions = approved;
        OnPropertyChanged(nameof(AutomaticItchCleanupEnabled));
    }

    internal void RefreshGogRetentionStatus()
    {
        OnPropertyChanged(nameof(GogRetentionStatus));
        OnPropertyChanged(nameof(AutomaticGogCleanupEnabled));
        OnPropertyChanged(nameof(ImportedGogCleanupEnabled));
        if (SelectedSettingsTabIndex == GameArchiveTabIndex) RefreshArchiveConfiguration();
    }

    [RelayCommand]
    private async Task ToggleGogCleanupAsync()
    {
        if (AutomaticGogCleanupEnabled)
        {
            DownloadOptions = DownloadOptions.ProtectExistingInstallers();
            RefreshGogRetentionStatus();
            return;
        }
        await PromptForGogCleanupAsync(includeImported: false);
    }

    [RelayCommand]
    private async Task ToggleImportedGogCleanupAsync()
    {
        if (ImportedGogCleanupEnabled)
        {
            DisableImportedGogCleanup();
            return;
        }
        await PromptForGogCleanupAsync(includeImported: true);
    }

    internal void DisableImportedGogCleanup()
    {
        DownloadOptions = DownloadOptions with { GogImportedCleanupConsent = null };
        RefreshGogRetentionStatus();
    }

    private async Task PromptForGogCleanupAsync(bool includeImported)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            (desktop.Windows.LastOrDefault(window => window.IsActive) ?? desktop.MainWindow) is not { } owner)
            return;

        try
        {
            if (includeImported)
            {
                await ConfirmImportedCleanupAsync(() => DesktopDialogs.ShowConfirmAsync(owner, GogArchiveStrings.Get("Cleanup.ImportedConfirm",
                        "Retromind may permanently remove installers you originally added and verified against GOG once a newer version has been archived and verified.\n\n" +
                        "This setting applies to future verified imports in this archive. Existing individual revocations remain in effect. It can be turned off at any time."),
                    GogArchiveStrings.Get("Cleanup.ImportedConfirmTitle", "Automatically remove imported original installers?"),
                    preferCancel: true, confirmLabel: GogArchiveStrings.Get("Cleanup.Activate", "Enable"),
                    cancelLabel: GogArchiveStrings.Get("Cleanup.Cancel", "Cancel")));
            }
            else
                await ConfirmAutomaticCleanupAsync(() => DesktopDialogs.ShowConfirmAsync(owner, GogArchiveStrings.Get("Cleanup.Confirm",
                    "For future jobs, Retromind can remove superseded installers once the verified and uniquely identified replacement is durably saved in the archive.\n\n" +
                    "Removal is permanent and cannot be undone. Future imported installers verified against GOG are covered by the separate import option.\n\n" +
                    "Keep all installer versions turns off automatic cleanup."),
                    GogArchiveStrings.Get("Cleanup.ConfirmTitle", "Enable automatic archive cleanup?"), preferCancel: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await DesktopDialogs.ShowInfoAsync(owner, ex is GogArchiveVolumeException ? ex.Message :
                GogArchiveVolume.Message(DownloadReason.ArchiveVolumeUnverified));
        }
        finally { RefreshGogRetentionStatus(); }
    }

    internal async Task ConfirmAutomaticCleanupAsync(Func<Task<bool>> confirm)
    {
        var settings = DownloadOptions;
        var volume = await Task.Run(() => GogArchiveVolume.Validate(settings));
        if (volume.ArchiveId == null)
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
        if (await Task.Run(() => volume.HasCleanupConsent(settings)))
            return;
        if (!await confirm() || DownloadOptions != settings)
            return;
        var approved = await Task.Run(() => volume.AllowFutureCleanup(settings));
        if (DownloadOptions == settings) DownloadOptions = approved;
        RefreshGogRetentionStatus();
    }

    internal async Task ConfirmImportedCleanupAsync(Func<Task<bool>> confirm)
    {
        var settings = DownloadOptions;
        if (!AutomaticGogCleanupEnabled || ImportedGogCleanupEnabled)
            return;
        var volume = await Task.Run(() => GogArchiveVolume.Validate(settings));
        if (!await Task.Run(() => volume.HasCleanupConsent(settings)))
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
        if (!await confirm() || DownloadOptions != settings)
            return;
        if (!await Task.Run(() => volume.HasCleanupConsent(settings)))
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeDifferent);
        if (!_disposed && DownloadOptions == settings)
            DownloadOptions = settings with { GogImportedCleanupConsent = Guid.NewGuid() };
        RefreshGogRetentionStatus();
    }

}
