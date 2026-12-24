using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Views;

namespace Retromind.ViewModels;

public partial class SettingsViewModel
{
    internal const int GameArchiveTabIndex = 8;
    private string? _gameArchiveInput;
    private CancellationTokenSource? _archiveObservation;
    private CancellationTokenSource? _archiveSetupCancellation;
    private readonly DownloadSettings _initialArchiveSettings;
    private DownloadSettings? _originalArchiveSettings;
    private bool ArchiveConfigurationCurrent
    {
        get
        {
            var current = _targetSettings.Downloads ?? new DownloadSettings();
            var initial = _initialArchiveSettings;
            return GogArchiveTarget.Capture(current) == GogArchiveTarget.Capture(initial) &&
                (current.EffectiveItchArchiveDirectory, current.ItchArchiveIdentity, current.ItchArchiveInode, current.ItchArchiveFileSystem) ==
                (initial.EffectiveItchArchiveDirectory, initial.ItchArchiveIdentity, initial.ItchArchiveInode, initial.ItchArchiveFileSystem) &&
                current.LocalArchiveIdentity == initial.LocalArchiveIdentity && current.ArchiveRemovalLimited == initial.ArchiveRemovalLimited &&
                current.ConfirmedGogCleanupConsent == initial.ConfirmedGogCleanupConsent &&
                current.ConfirmedGogImportedCleanupConsent == initial.ConfirmedGogImportedCleanupConsent &&
                current.ItchCleanupApproval == initial.ItchCleanupApproval;
        }
    }

    private async Task ShowArchiveConfigurationChangedAsync()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            (desktop.Windows.LastOrDefault(window => window.IsActive) ?? desktop.MainWindow) is { } owner)
            await DesktopDialogs.ShowInfoAsync(owner, GameArchiveStrings.Get("Configuration.Concurrent",
                "The archive configuration changed in another settings window. Reopen settings before continuing."));
    }
    internal bool ArchiveTargetChanged => _originalArchiveSettings != null &&
        (_originalArchiveSettings.GameArchiveRoot != _targetSettings.Downloads.GameArchiveRoot ||
         _originalArchiveSettings.GameArchivePosition != _targetSettings.Downloads.GameArchivePosition ||
         _originalArchiveSettings.GogArchiveIdentity != _targetSettings.Downloads.GogArchiveIdentity);
    internal void RollbackArchiveTarget() { if (ArchiveTargetChanged) _targetSettings.Downloads = _originalArchiveSettings!; }
    private GameArchiveConnection _archiveConnection;
    private bool _archiveChecking, _archiveConfirming, _legacyGogTarget;
    private string _archiveProviderStatus = "";
    private string _archiveRetentionStatus = "";

    public string GameArchiveInput
    {
        get => _gameArchiveInput ?? DownloadOptions.GameArchiveRoot ?? DownloadSettings.DefaultGameArchiveRoot;
        set
        {
            if (value == GameArchiveInput) return;
            _gameArchiveInput = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ResolvedGameArchiveInput));
            ConfirmGameArchiveCommand.NotifyCanExecuteChanged();
        }
    }

    public string ResolvedGameArchiveInput
    {
        get
        {
            try { return GameArchiveConfiguration.Resolve(GameArchiveInput, AppPaths.DataRoot); }
            catch (Exception ex) when (ex is IOException or ArgumentException) { return ""; }
        }
    }

    public bool HasLegacyGameArchive => _archiveConnection == GameArchiveConnection.Legacy;
    private bool CanSelectArchiveLocation => !HasLegacyGameArchive && (DownloadOptions.GameArchiveRoot == null ||
        _archiveConnection is GameArchiveConnection.Missing or GameArchiveConnection.Different);
    public bool CanEditGameArchive => !_archiveChecking && !_archiveConfirming && CanSelectArchiveLocation;
    public bool CanConfirmGameArchive => CanEditGameArchive;
    public bool ArchiveRootConfirmed => DownloadOptions.GameArchiveRoot != null;
    public bool ShowLegacyGogConfirmation => HasLegacyGameArchive && DownloadOptions.GogArchiveIdentity == null &&
        _legacyGogTarget;
    public bool CanConfigureGogArchive => !DownloadOptions.GameArchiveDisabled && (HasLegacyGameArchive || ArchiveRootConfirmed);
    public string LegacyArchiveLocations => string.Join(Environment.NewLine,
        "GOG · " + (StoreInstallPathHelper.TryResolveStoredPath(DownloadOptions.EffectiveGogArchiveDirectory, out var gog) ? gog : GogInstallerArchive.DefaultRoot),
        "itch.io · " + (DownloadOptions.EffectiveItchArchiveDirectory ?? GameArchiveStrings.Get("NotConfigured", "Not configured")),
        GameArchiveStrings.Get("Local", "Local") + " · " + Path.Combine(AppPaths.DataRoot, DownloadOptions.EffectiveLocalArchiveDirectory));
    public string ArchiveProviderStatus => _archiveProviderStatus;
    public bool ArchiveRemovalLimited => DownloadOptions.ArchiveRemovalLimited;
    public string GameArchiveStatus => _archiveChecking || _archiveConfirming ? GameArchiveStrings.Get("Loading", "Loading…") :
        GameArchiveStrings.Get("Configuration." + (_archiveConnection == GameArchiveConnection.Legacy ? "LegacyStatus" : _archiveConnection.ToString()), _archiveConnection.ToString());

    private void NotifyArchiveConfiguration()
    {
        OnPropertyChanged(nameof(HasLegacyGameArchive));
        OnPropertyChanged(nameof(CanEditGameArchive));
        OnPropertyChanged(nameof(CanConfirmGameArchive));
        OnPropertyChanged(nameof(ArchiveRootConfirmed));
        OnPropertyChanged(nameof(ShowLegacyGogConfirmation));
        OnPropertyChanged(nameof(CanConfigureGogArchive));
        OnPropertyChanged(nameof(CanConfigureItchCleanup));
        OnPropertyChanged(nameof(AutomaticItchCleanupEnabled));
        OnPropertyChanged(nameof(LegacyArchiveLocations));
        OnPropertyChanged(nameof(ArchiveProviderStatus));
        OnPropertyChanged(nameof(GameArchiveStatus));
        OnPropertyChanged(nameof(ArchiveRemovalLimited));
        OnPropertyChanged(nameof(GogRetentionStatus));
        ConfirmGameArchiveCommand.NotifyCanExecuteChanged();
        BrowseGameArchiveCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
    }

    internal void CancelArchiveObservation()
    {
        _archiveObservation?.Cancel();
        _archiveObservation = null;
        _archiveChecking = false;
    }

    internal async void RefreshArchiveConfiguration()
    {
        CancelArchiveObservation();
        if (_archiveConfirming) return;
        var settings = DownloadOptions;
        using var cancellation = new CancellationTokenSource();
        _archiveObservation = cancellation;
        _archiveChecking = true;
        NotifyArchiveConfiguration();
        try
        {
            var observed = await Task.Run(() =>
            {
                var connection = GameArchiveConfiguration.Observe(settings, AppPaths.DataRoot);
                cancellation.Token.ThrowIfCancellationRequested();
                var retention = settings.GogArchiveIdentity != null ? GogArchiveStrings.DescribeRetention(settings, warningsOnly: true) : "";
                string providers = "";
                if (settings.GameArchiveRoot != null || connection == GameArchiveConnection.Legacy)
                {
                    var gog = settings.GogArchiveIdentity != null ? Probe(() => GogArchiveVolume.Validate(settings)) : GameArchiveStrings.Get("NotConfigured", "Not configured");
                    cancellation.Token.ThrowIfCancellationRequested();
                    var itch = settings.ItchArchiveIdentity != null ? Probe(() => new ItchArchiveStore(AppPaths.DataRoot).Current(settings)) : GameArchiveStrings.Get("NotConfigured", "Not configured");
                    cancellation.Token.ThrowIfCancellationRequested();
                    var local = Probe(() => { new LocalArchiveStore(AppPaths.DataRoot, sharedSettings: settings).ValidateConnection(); return true; });
                    providers = $"GOG · {gog}   |   itch.io · {itch}   |   {GameArchiveStrings.Get("Local", "Local")} · {local}";
                    if (connection == GameArchiveConnection.Available && (gog != Available || itch != Available || local != Available))
                        connection = GameArchiveConnection.Invalid;
                }
                var legacyGog = connection == GameArchiveConnection.Legacy &&
                    (settings.GogArchiveDirectory != null || settings.KeepGogInstallers ||
                        LinuxFileSystemHelper.ReadEntryIdentity(GogInstallerArchive.DefaultRoot) != null);
                return (connection, retention, providers, legacyGog);
            }, cancellation.Token);
            if (!ReferenceEquals(_archiveObservation, cancellation)) return;
            if (settings != DownloadOptions)
            {
                RefreshArchiveConfiguration();
                return;
            }
            (_archiveConnection, _archiveRetentionStatus, _archiveProviderStatus, _legacyGogTarget) = observed;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (ReferenceEquals(_archiveObservation, cancellation))
            {
                _archiveConnection = GameArchiveConnection.Invalid;
                _archiveProviderStatus = "";
                _archiveRetentionStatus = "";
            }
        }
        finally
        {
            if (ReferenceEquals(_archiveObservation, cancellation))
            {
                _archiveObservation = null;
                _archiveChecking = false;
                NotifyArchiveConfiguration();
            }
        }
    }

    private static string Available => GameArchiveStrings.Get("Configuration.AvailableShort", "Available");
    private static string Probe<T>(Func<T> check)
    {
        try { _ = check(); return Available; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ItchException)
        { return GameArchiveStrings.Get("NotConnected", "Not connected"); }
    }

    [RelayCommand(CanExecute = nameof(CanEditGameArchive))]
    private async Task BrowseGameArchiveAsync()
    {
        if (ResolveStorageProvider() is not { } provider) return;
        var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = GameArchiveStrings.Title, AllowMultiple = false,
            SuggestedStartLocation = ResolvedGameArchiveInput is { Length: > 0 } initial
                ? await provider.TryGetFolderFromPathAsync(initial) : null
        });
        ApplyGameArchiveFolderSelection(folders.FirstOrDefault()?.TryGetLocalPath());
    }

    internal void ApplyGameArchiveFolderSelection(string? path)
    {
        // Returning from the native folder picker can activate the window and
        // start a new read-only observation. That must not discard the selection.
        if (path != null && !_disposed && !_archiveConfirming && CanSelectArchiveLocation)
            GameArchiveInput = StoreInstallPathHelper.ToStoredPath(path, PreferPortableLaunchPaths, AppPaths.DataRoot);
    }

    [RelayCommand(CanExecute = nameof(CanConfirmGameArchive))]
    private async Task ConfirmGameArchiveAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop ||
            (desktop.Windows.LastOrDefault(window => window.IsActive) ?? desktop.MainWindow) is not { } owner)
            return;
        try
        {
            await ConfirmArchiveSelectionAsync(message => DesktopDialogs.ShowConfirmAsync(owner, message));
        }
        catch (GameArchiveConfigurationException ex)
        {
            if (!_disposed) await DesktopDialogs.ShowInfoAsync(owner, GameArchiveStrings.Get("Configuration." + ex.Connection, ex.Message));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ItchException)
        {
            if (!_disposed) await DesktopDialogs.ShowInfoAsync(owner, GameArchiveStrings.Get("Configuration.Failed", "The archive could not be set up. Check the directory, drive, and permissions.") + "\n" + ex.Message);
        }
    }

    internal async Task ConfirmArchiveSelectionAsync(Func<string, Task<bool>> confirm)
    {
        if (!ArchiveConfigurationCurrent) throw new GameArchiveConfigurationException(GameArchiveConnection.Concurrent);
        var settings = DownloadOptions;
        var input = GameArchiveInput;
        var path = ResolvedGameArchiveInput;
        if (path.Length == 0) return;
        var portable = PreferPortableLaunchPaths;
        var anchor = await Task.Run(() => GameArchiveConfiguration.CaptureSetupAnchor(path, AppPaths.DataRoot));
        if (_disposed || settings != DownloadOptions || input != GameArchiveInput) return;
        var message = settings.GameArchiveRoot != null ? GameArchiveStrings.Get("Configuration.ReconfirmPrompt",
            "Confirm that this is the original archive. Automatic cleanup must be enabled again.\n\n{0}") :
            GameArchiveStrings.Get("Configuration.ConfirmPrompt", "Set up the game archive in this folder? Existing files will be kept.\n\n{0}");
        if (!await confirm(string.Format(message, path)) ||
            settings != DownloadOptions || input != GameArchiveInput)
            return;
        if (!ArchiveConfigurationCurrent) throw new GameArchiveConfigurationException(GameArchiveConnection.Concurrent);
        var references = StorePrefixUsage.Capture(_rootNodes, null, _appSettings);
        using var cancellation = new CancellationTokenSource();
        _archiveSetupCancellation = cancellation;
        _archiveConfirming = true;
        CancelArchiveObservation();
        NotifyArchiveConfiguration();
        try
        {
            var confirmed = await Task.Run(() =>
            {
                if (new StorePrefixUsage(path, false, new AppSettings { PreferPortableLaunchPaths = portable }).IsUsed(references))
                    throw new GameArchiveConfigurationException(GameArchiveConnection.Invalid);
                return GameArchiveConfiguration.Confirm(settings, input, AppPaths.DataRoot, portable, cancellation.Token, anchor);
            });
            if (!cancellation.IsCancellationRequested && !_disposed && DownloadOptions == settings && GameArchiveInput == input)
            {
                if (!ArchiveConfigurationCurrent) throw new GameArchiveConfigurationException(GameArchiveConnection.Concurrent);
                _originalArchiveSettings ??= _targetSettings.Downloads;
                DownloadOptions = confirmed with { FirstArchiveInstallHintPending = false };
                _gameArchiveInput = null;
                OnPropertyChanged(nameof(GameArchiveInput));
                OnPropertyChanged(nameof(ResolvedGameArchiveInput));
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            _archiveSetupCancellation = null;
            _archiveConfirming = false;
            if (!_disposed) RefreshArchiveConfiguration();
        }
    }
}
