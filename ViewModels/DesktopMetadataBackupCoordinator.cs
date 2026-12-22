using System;
using System.Collections.ObjectModel;
using System.Linq;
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

    internal Task<MetadataBackupInfo> CreateBackupAsync(MetadataBackupReason reason) => CreateBackupAsync(reason, default);

    internal async Task<MetadataBackupInfo> CreateBackupAsync(MetadataBackupReason reason, System.Threading.CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var content = await CaptureCurrentMetadataAsync();
        return await _backupService.CreateBackupAsync(content, reason, ct);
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
                var settingsJson = await PreserveCurrentSecretsAsync(PreserveArchiveBinding(restored.SettingsJson, archiveSelection));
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

    internal async Task RestoreCombinedAsync(MetadataRestoreReview reviewed, System.Collections.Generic.IReadOnlyCollection<string> gogChoices)
    {
        await UiThreadHelper.InvokeAsync(EnsureMetadataStable);
        _cancelPendingSettingsSave();
        using var settingsRestore = await _settingsService.BeginRestoreAsync();
        var libraryLoaded = !_libraryLoadFailed() && _libraryTracker.IsTracking;
        await _libraryTracker.RunRestoreAsync(async () =>
        {
            if (libraryLoaded && !_settingsService.HasLoadFailure && ShouldCreateAutomaticBackup(MetadataBackupReason.BeforeRestore))
                await _backupService.CreateBackupAsync(await CaptureCurrentMetadataAsync(), MetadataBackupReason.BeforeRestore);
            var current = await UiThreadHelper.InvokeAsync(() => _settingsService.HasLoadFailure ? null : _settings.Downloads);
            var revoked = false;
            var transaction = new MetadataRestoreTransaction(AppPaths.DataRoot);
            var completed = MetadataRestoreAreas.None;
            var archiveSelected = (reviewed.Areas & (MetadataRestoreAreas.Gog | MetadataRestoreAreas.Itch | MetadataRestoreAreas.Local)) != 0;
            void RecordProgress(MetadataRestoreAreas area)
            {
                if (!archiveSelected) return;
                completed |= area;
                transaction.RecordAreas(new(1, System.IO.Path.GetFileName(reviewed.Path), reviewed.Areas, completed));
            }
            var content = await _backupService.ApplyArchiveAreasAsync(reviewed, current, gogChoices, async () =>
            {
                var protectedSelection = (current ?? throw new InvalidOperationException("The current archive settings are unavailable.")).ProtectItchPackages();
                var json = JsonNode.Parse(await CaptureCurrentSettingsAsync())!.AsObject();
                json[nameof(AppSettings.Downloads)] = System.Text.Json.JsonSerializer.SerializeToNode(protectedSelection);
                await settingsRestore.SaveCurrentSettingsAsync(json.ToJsonString());
                // A failed later provider operation must not restart the old authorization in memory.
                await UiThreadHelper.InvokeAsync(() => _settings.Downloads = protectedSelection);
                current = protectedSelection;
                revoked = true;
            }, progress: RecordProgress);
            var library = reviewed.Areas.HasFlag(MetadataRestoreAreas.Library);
            var settings = reviewed.Areas.HasFlag(MetadataRestoreAreas.Settings);
            if (settings)
            {
                var json = PreserveArchiveBinding(content.SettingsJson, current);
                json = await PreserveCurrentSecretsAsync(json);
                if (library) await _dataService.RestoreWithSettingsAsync(content.LibraryJson, json, settingsRestore);
                else await _settingsService.RestoreJsonAsync(json);
            }
            else
            {
                if (!_settingsService.HasLoadFailure && !revoked)
                    await settingsRestore.SaveCurrentSettingsAsync(await CaptureCurrentSettingsAsync());
                if (library) await _dataService.RestoreJsonAsync(content.LibraryJson);
            }
            await UiThreadHelper.InvokeAsync(() =>
            {
                settingsRestore.Complete();
                RequiresRestart = true;
                _libraryTracker.StopTracking();
            });
            if (archiveSelected)
            {
                // The data commits have finished. If this advisory record cannot be retired,
                // the next startup will ask for a fresh review; never resume the old in-memory models.
                try
                {
                    RecordProgress(reviewed.Areas & (MetadataRestoreAreas.Library | MetadataRestoreAreas.Settings));
                    transaction.ClearAreas();
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
            }
        }, flushCurrentChanges: libraryLoaded);
    }

    private async Task<string> PreserveCurrentSecretsAsync(string restored)
    {
        var json = JsonNode.Parse(MetadataBackupService.SanitizeBackupSettings(restored))!.AsObject();
        if (_settingsService.HasLoadFailure) return json.ToJsonString();
        var current = JsonNode.Parse(await CaptureCurrentSettingsAsync())!.AsObject();
        foreach (var key in new[] { nameof(AppSettings.ParentalLockPasswordEncrypted), nameof(AppSettings.ParentalLockUnlocked) })
            if (current[key] is { } value) json[key] = value.DeepClone();
        // Scraper credentials in the host keyring are never restored from a ZIP. Preserve any
        // still-unmigrated local encrypted fields only for the corresponding current profile.
        if (json[nameof(AppSettings.Scrapers)] is JsonArray restoredScrapers && current[nameof(AppSettings.Scrapers)] is JsonArray liveScrapers)
            foreach (var scraper in restoredScrapers.OfType<JsonObject>())
            {
                var id = scraper["Id"]?.ToJsonString();
                if (id == null) continue;
                var live = liveScrapers.OfType<JsonObject>().FirstOrDefault(candidate => candidate["Id"]?.ToJsonString() == id);
                if (live == null) continue;
                foreach (var key in new[] { "EncryptedApiKey", "EncryptedPassword", "EncryptedClientSecret" })
                    if (live[key] is { } value) scraper[key] = value.DeepClone();
            }
        return json.ToJsonString();
    }

    internal static string PreserveArchiveBinding(string json, DownloadSettings? current)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        var downloads = root[nameof(AppSettings.Downloads)] as JsonObject;
        if (downloads == null) root[nameof(AppSettings.Downloads)] = downloads = new JsonObject();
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
        return SettingsService.ProtectRestoredArchiveRetention(root.ToJsonString());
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
