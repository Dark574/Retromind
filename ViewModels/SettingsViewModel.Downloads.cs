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
            DownloadOptions = DownloadOptions with { GogArchiveDirectory = path, GogArchiveIdentity = null };
            OnPropertyChanged();
            OnPropertyChanged(nameof(GogArchiveConfirmationStatus));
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

            DownloadOptions = GogArchiveVolume.Confirm(settings);
            OnPropertyChanged(nameof(GogArchiveConfirmationStatus));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await DesktopDialogs.ShowInfoAsync(owner, GogArchiveVolume.Message(DownloadReason.ArchiveVolumeUnverified));
        }
    }

    public bool KeepGogOfflineInstallers
    {
        get => DownloadOptions.KeepGogInstallers;
        set => DownloadOptions = DownloadOptions with { KeepGogInstallers = value };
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
