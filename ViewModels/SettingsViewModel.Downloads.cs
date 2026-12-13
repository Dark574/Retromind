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

    public string GogArchiveHint => string.Format(DownloadStrings.ArchiveHintFormat, GogInstallerArchive.DefaultRoot);

    public string? GogInstallerArchiveDirectory
    {
        get => DownloadOptions.GogArchiveDirectory;
        set
        {
            var path = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(DownloadOptions.GogArchiveDirectory, path, StringComparison.Ordinal))
                return;
            var settings = DownloadOptions;
            if (!settings.GogCleanupNewProfileDefault)
                settings = settings.ProtectExistingInstallers();
            DownloadOptions = settings with { GogArchiveDirectory = path, GogArchiveIdentity = null };
            OnPropertyChanged();
            OnPropertyChanged(nameof(GogArchiveConfirmationStatus));
            OnPropertyChanged(nameof(GogRetentionStatus));
        }
    }

    public string GogArchiveConfirmationStatus => DownloadOptions.GogArchiveIdentity != null
        ? T("Downloads.ArchiveConfirmed", "Archive target confirmed.")
        : !string.IsNullOrWhiteSpace(DownloadOptions.GogArchiveDirectory)
            ? T("Downloads.ArchiveNeedsConfirmation", "Confirm the chosen archive target before use.")
            : string.Empty;

    [RelayCommand]
    private async Task ConfirmGogArchiveAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            (desktop.Windows.LastOrDefault(window => window.IsActive) ?? desktop.MainWindow) is not { } owner)
            return;

        var settings = DownloadOptions;
        try
        {
            var path = GogInstallerArchive.GetArchiveRoot(settings);
            var prompt = T("Downloads.ArchiveConfirmFormat",
                "Confirm this archive directory when the intended drive is connected. The folder will be created if it does not exist.\n{0}");
            if (!await DesktopDialogs.ShowConfirmAsync(owner, string.Format(prompt, path)) ||
                settings != DownloadOptions)
                return;

            DownloadOptions = GogArchiveVolume.ConfirmWithRetention(settings);
            OnPropertyChanged(nameof(GogArchiveConfirmationStatus));
            OnPropertyChanged(nameof(GogRetentionStatus));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await DesktopDialogs.ShowInfoAsync(owner, ex is GogArchiveMarkerMissingException ? ex.Message :
                GogArchiveVolume.Message(DownloadReason.ArchiveVolumeUnverified));
        }
    }

    public bool KeepGogOfflineInstallers
    {
        get => DownloadOptions.KeepGogInstallers;
        set => DownloadOptions = DownloadOptions with { KeepGogInstallers = value };
    }

    public string GogRetentionStatus => DownloadOptions.GogRetention == GogInstallerRetention.RemoveSuperseded
        ? GogArchiveStrings.Get("Cleanup.Remove", "Remove superseded installers after successful replacement")
        : GogArchiveStrings.Get("Cleanup.Keep", "Keep all installer versions");

    [RelayCommand]
    private void KeepAllGogInstallerVersions()
    {
        DownloadOptions = DownloadOptions.ProtectExistingInstallers();
        OnPropertyChanged(nameof(GogRetentionStatus));
    }

    [RelayCommand]
    private async Task AllowGogCleanupAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            (desktop.Windows.LastOrDefault(window => window.IsActive) ?? desktop.MainWindow) is not { } owner)
            return;

        try
        {
            await ConfirmAutomaticCleanupAsync(() => DesktopDialogs.ShowConfirmAsync(owner, GogArchiveStrings.Get("Cleanup.Confirm",
                    "Do you want to automatically remove old installers once a replacement has been fully verified and saved in the archive?\n\n" +
                    "This applies to future updates. Enabling this option does not delete any files.\n\n" +
                    "Imported original installers still require separate approval before deletion."),
                    GogArchiveStrings.Get("Cleanup.ConfirmTitle", "Automatically delete old installers?")));
        }
        catch (IOException ex)
        {
            await DesktopDialogs.ShowInfoAsync(owner, ex is GogArchiveVolumeException ? ex.Message :
                GogArchiveVolume.Message(DownloadReason.ArchiveVolumeUnverified));
        }
    }

    internal async Task ConfirmAutomaticCleanupAsync(Func<Task<bool>> confirm)
    {
        var settings = DownloadOptions;
        var volume = GogArchiveVolume.Validate(settings);
        if (volume.ArchiveId is not { } id)
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
        if (settings.CleanupConsentFor(id) != null && settings.GogCleanupFileSystem != null)
            return;
        if (!await confirm() || DownloadOptions != settings)
            return;
        volume.VerifyPath(volume.Root);
        DownloadOptions = settings.AllowFutureCleanup(id, volume.ReadCleanupBinding());
        OnPropertyChanged(nameof(GogRetentionStatus));
    }

    [RelayCommand]
    private async Task BrowseGogInstallerArchiveAsync()
    {
        if (ResolveStorageProvider() is not { } provider)
            return;
        var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = T("Downloads.Archive", "GOG offline installer archive"),
            AllowMultiple = false
        });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            GogInstallerArchiveDirectory = PreferPortableLaunchPaths
                ? PortablePathHelper.ConvertPathToPortableIfInsideDataRootPreserveEmpty(path)
                : path;
        }
    }
}
