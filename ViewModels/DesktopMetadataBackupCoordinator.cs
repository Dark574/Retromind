using System;
using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;

namespace Retromind.ViewModels;

internal sealed class DesktopMetadataBackupCoordinator
{
    private readonly MetadataBackupService _backupService;
    private readonly MediaDataService _dataService;
    private readonly SettingsService _settingsService;
    private readonly LibraryChangeTracker _libraryTracker;
    private readonly AppSettings _settings;
    private readonly Func<ObservableCollection<MediaNode>> _getRootItems;
    private readonly Func<bool> _libraryLoadFailed;
    private readonly Action _cancelPendingSettingsSave;
    private readonly Func<bool>? _hasPendingRunnerMutation;

    internal DesktopMetadataBackupCoordinator(
        MetadataBackupService backupService,
        MediaDataService dataService,
        SettingsService settingsService,
        LibraryChangeTracker libraryTracker,
        AppSettings settings,
        Func<ObservableCollection<MediaNode>> getRootItems,
        Func<bool> libraryLoadFailed,
        Action cancelPendingSettingsSave,
        Func<bool>? hasPendingRunnerMutation = null)
    {
        _backupService = backupService;
        _dataService = dataService;
        _settingsService = settingsService;
        _libraryTracker = libraryTracker;
        _settings = settings;
        _getRootItems = getRootItems;
        _libraryLoadFailed = libraryLoadFailed;
        _cancelPendingSettingsSave = cancelPendingSettingsSave;
        _hasPendingRunnerMutation = hasPendingRunnerMutation;
    }

    internal bool RequiresRestart { get; private set; }

    internal async Task<MetadataBackupInfo> CreateBackupAsync(MetadataBackupReason reason)
    {
        var content = await CaptureCurrentMetadataAsync();
        return await _backupService.CreateBackupAsync(content, reason);
    }

    private (ObservableCollection<MediaNode> Library, string Settings) CaptureSnapshots()
    {
        EnsureMetadataStable();
        if (_libraryLoadFailed() || !_libraryTracker.IsTracking)
        {
            throw new InvalidOperationException(T(
                "MetadataBackup.LibraryUnavailable",
                "A metadata backup cannot be created because the library was not loaded successfully."));
        }

        if (_settingsService.HasLoadFailure)
        {
            throw new InvalidOperationException(T(
                "MetadataBackup.SettingsUnavailable",
                "A metadata backup cannot be created because the application settings were not loaded successfully."));
        }

        // Serializing the small settings model once detaches all its nested data. The
        // much larger library is copied in the same dispatcher turn, then encoded off-thread.
        return (_dataService.CreateSnapshot(_getRootItems()), _settingsService.Serialize(_settings));
    }

    private void EnsureMetadataStable()
    {
        MetadataRestoreTransaction.RequireNoPending(AppPaths.DataRoot);
        if (_hasPendingRunnerMutation?.Invoke() == true)
            throw new InvalidOperationException(T("MetadataBackup.RunnerChangeInProgress",
                "Wait until the runner change is complete before creating or restoring a metadata backup."));
    }

    private async Task<MetadataBackupContent> CaptureCurrentMetadataAsync()
    {
        var snapshots = await UiThreadHelper.InvokeAsync(CaptureSnapshots);
        var libraryJson = await Task.Run(() => _dataService.Serialize(snapshots.Library));
        return new MetadataBackupContent(libraryJson, snapshots.Settings);
    }

    private Task<string> CaptureCurrentSettingsAsync() =>
        UiThreadHelper.InvokeAsync(() => _settingsService.Serialize(_settings));

    internal async Task RestoreAsync(
        MetadataBackupInfo backup,
        MetadataRestoreMode restoreMode)
    {
        var restored = await _backupService.ReadBackupAsync(backup.FilePath);

        // Validate the actual persistence contracts, not only JSON syntax and archive checksums.
        MediaDataService.ValidateSerializedLibrary(restored.LibraryJson);
        if (restoreMode == MetadataRestoreMode.LibraryAndSettings)
            SettingsService.ValidateSerializedSettings(restored.SettingsJson);

        await UiThreadHelper.InvokeAsync(EnsureMetadataStable);

        // Block every regular settings save before capturing the preceding state.
        // The scope drains an active write and unblocks automatically if restore fails.
        _cancelPendingSettingsSave();
        using var settingsRestore = await _settingsService.BeginRestoreAsync();

        var libraryLoaded = !_libraryLoadFailed() && _libraryTracker.IsTracking;
        await _libraryTracker.RunRestoreAsync(async () =>
        {
            if (libraryLoaded && !_settingsService.HasLoadFailure && ShouldCreateAutomaticBackup(MetadataBackupReason.BeforeRestore))
            {
                var current = await CaptureCurrentMetadataAsync();
                await _backupService.CreateBackupAsync(current, MetadataBackupReason.BeforeRestore);
            }

            if (restoreMode == MetadataRestoreMode.LibraryAndSettings)
            {
                var archiveSelection = await UiThreadHelper.InvokeAsync(() => _settingsService.HasLoadFailure ? null : _settings.Downloads);
                var settingsJson = PreserveArchiveBinding(restored.SettingsJson, archiveSelection);
                await _dataService.RestoreWithSettingsAsync(restored.LibraryJson, settingsJson, settingsRestore);
            }
            else
            {
                // Library-only restores skip the normal shutdown flush.
                if (!_settingsService.HasLoadFailure)
                    await settingsRestore.SaveCurrentSettingsAsync(await CaptureCurrentSettingsAsync());
                await _dataService.RestoreJsonAsync(restored.LibraryJson);
            }

            await UiThreadHelper.InvokeAsync(() =>
            {
                settingsRestore.Complete();
                RequiresRestart = true;
                _libraryTracker.StopTracking();
            });
        }, flushCurrentChanges: libraryLoaded);
    }

    internal static string PreserveArchiveBinding(string json, DownloadSettings? current)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        var downloads = root[nameof(AppSettings.Downloads)] as JsonObject;
        // A restored settings backup cannot move or confirm the live shared archive.
        if (current?.GameArchiveRoot != null || downloads?.ContainsKey(nameof(DownloadSettings.GameArchiveRoot)) == true)
        {
            if (downloads == null)
                root[nameof(AppSettings.Downloads)] = downloads = new JsonObject();
            var live = System.Text.Json.JsonSerializer.SerializeToNode(current ?? new DownloadSettings())!.AsObject();
            foreach (var key in new[] { nameof(DownloadSettings.GameArchiveRoot), nameof(DownloadSettings.GameArchivePosition),
                         nameof(DownloadSettings.GameArchiveMountDepth), nameof(DownloadSettings.ArchiveRemovalLimited),
                         nameof(DownloadSettings.LocalArchiveIdentity), nameof(DownloadSettings.GogArchiveDirectory),
                         nameof(DownloadSettings.GogArchiveIdentity), nameof(DownloadSettings.ItchArchiveDirectory),
                         nameof(DownloadSettings.ItchArchiveIdentity), nameof(DownloadSettings.ItchArchiveInode),
                         nameof(DownloadSettings.ItchArchiveFileSystem) })
            {
                if (live[key] is { } value) downloads[key] = value.DeepClone();
                else downloads.Remove(key);
            }
            return root.ToJsonString();
        }
        var path = nameof(DownloadSettings.GogArchiveDirectory);
        var identity = nameof(DownloadSettings.GogArchiveIdentity);
        if (current != null && (current.GogArchiveIdentity != null || !string.IsNullOrWhiteSpace(current.GogArchiveDirectory)))
        {
            if (downloads == null)
                root[nameof(AppSettings.Downloads)] = downloads = new JsonObject();
            downloads[path] = current.GogArchiveDirectory;
            if (current.GogArchiveIdentity != null)
                downloads[identity] = current.GogArchiveIdentity;
            else
                downloads.Remove(identity);
        }
        else if (downloads?.Remove(identity) != true) // A binding from the selected backup cannot confirm the current medium.
            return json;
        return root.ToJsonString();
    }

    internal bool ShouldCreateAutomaticBackup(MetadataBackupReason reason)
    {
        if (!_settings.EnableAutomaticMetadataBackups)
            return false;

        return reason switch
        {
            MetadataBackupReason.BeforeBulkEdit => _settings.BackupBeforeBulkEdit,
            MetadataBackupReason.BeforeBulkScrape => _settings.BackupBeforeBulkScrape,
            MetadataBackupReason.OnStartup => _settings.BackupOnStartup,
            MetadataBackupReason.BeforeRestore => _settings.BackupBeforeRestore,
            _ => false
        };
    }

    private static string T(string key, string fallback)
    {
        var value = Strings.ResourceManager.GetString(key, Strings.Culture);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }
}
