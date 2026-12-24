using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services;

/// <summary>
/// Service responsible for persisting application settings.
/// Configured for portable usage: Settings are stored directly in the application directory.
/// </summary>
public class SettingsService
{
    internal const string FileName = "app_settings.json";

    // Ensure the application has write permissions to its own folder!
    private string SettingsFolder => AppPaths.DataRoot;
    private string FilePath => Path.Combine(SettingsFolder, FileName);

    // keep a stable backup of the last known-good settings
    private string BackupPath => FilePath + ".bak";
    private string TempPath => FilePath + ".tmp";
    private string MigrationBackupTempPath => BackupPath + ".migration.tmp";
    
    // Serialize settings IO to avoid concurrent temp/backup/replace races.
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly SemaphoreSlim _savePipelineGate = new(1, 1);
    private SettingsLoadException? _loadFailure;
    private bool _regularSavesBlocked;
    private bool _loaded;
    private bool _loadedFromBackup;

    public SettingsLoadException? LoadFailure => Volatile.Read(ref _loadFailure);

    public bool HasLoadFailure => LoadFailure != null;
    
    /// <summary>
    /// Saves the settings asynchronously.
    /// Uses a temporary file strategy to prevent data corruption during crashes.
    /// </summary>
    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfRegularSaveDisallowed();
        var json = Serialize(settings);
        await SaveJsonAsync(json, cancellationToken).ConfigureAwait(false);
    }

    internal async Task RunSavePipelineAsync(Func<Task> save, CancellationToken cancellationToken = default)
    {
        await _savePipelineGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfRegularSaveDisallowed();
            await save().ConfigureAwait(false);
        }
        finally
        {
            _savePipelineGate.Release();
        }
    }

    internal Task UpdateStoredSettingsAsync(Action<AppSettings> update, Func<Task> publish) =>
        RunSavePipelineAsync(async () =>
        {
            var persistedSettings = await LoadAsync().ConfigureAwait(false);
            update(persistedSettings);
            await SaveJsonCoreAsync(Serialize(persistedSettings), ThrowIfRegularSaveDisallowed, publish: publish)
                .ConfigureAwait(false);
        });

    /// <summary>
    /// Drains any active settings write and blocks regular saves while metadata is restored.
    /// Complete the scope after a successful restore to retain the block until restart;
    /// disposing an incomplete scope allows regular saves again after failure or rollback.
    /// </summary>
    internal async Task<RestoreScope> BeginRestoreAsync()
    {
        await _ioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _regularSavesBlocked))
                throw new InvalidOperationException("A metadata restore already blocks regular settings saves.");

            var scope = new RestoreScope(this);
            Volatile.Write(ref _regularSavesBlocked, true);
            return scope;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    internal sealed class RestoreScope(SettingsService owner) : IDisposable
    {
        private SettingsService? _owner = owner;
        private bool _completed;

        internal Task SaveCurrentSettingsAsync(string json)
        {
            var service = _owner;
            ObjectDisposedException.ThrowIf(service == null, this);
            return service.SaveJsonCoreAsync(json, service.ThrowIfLoadFailed);
        }

        internal async Task RestoreBothAsync(string libraryJson, string settingsJson)
        {
            var service = _owner;
            ObjectDisposedException.ThrowIf(service == null, this);
            await service._ioGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(() => new MetadataRestoreTransaction(AppPaths.DataRoot)
                    .RestoreAsync(libraryJson, ProtectRestoredArchiveRetention(settingsJson))).ConfigureAwait(false);
                service.AcceptWritten();
            }
            finally
            {
                service._ioGate.Release();
            }
        }

        public void Complete()
        {
            ObjectDisposedException.ThrowIf(_owner == null, this);
            _completed = true;
        }

        public void Dispose()
        {
            var service = Interlocked.Exchange(ref _owner, null);
            if (service != null && !_completed)
                Volatile.Write(ref service._regularSavesBlocked, false);
        }
    }

    /// <summary>
    /// Loads the settings from disk.
    /// Restores a valid backup when the primary file cannot be loaded.
    /// </summary>
    /// <exception cref="SettingsLoadException">
    /// Thrown when persisted settings exist but neither the primary file nor its backup can be loaded.
    /// Further writes are blocked for this service instance after this failure.
    /// </exception>
    public async Task<AppSettings> LoadAsync()
    {
        ThrowIfLoadFailed();
        await _ioGate.WaitAsync().ConfigureAwait(false);
        Exception? primaryError = null;
        Exception? backupError = null;
        try
        {
            ThrowIfLoadFailed();

            MetadataRestoreTransaction.RequireNoPending(SettingsFolder);
            Directory.CreateDirectory(SettingsFolder);
            MetadataFileStorage.TryDeleteTemporaryFile(TempPath);
            MetadataFileStorage.TryDeleteTemporaryFile(MigrationBackupTempPath);
            MetadataFileStorage.TryDeleteTemporaryFile(MetadataFileStorage.CopyTemporaryPath(FilePath));
            MetadataFileStorage.TryDeleteTemporaryFile(MetadataFileStorage.CopyTemporaryPath(BackupPath));

            var mainFileExists = MetadataFileStorage.Exists(FilePath);
            if (mainFileExists)
            {
                try
                {
                    return AcceptLoaded(await LoadFromFileAsync(FilePath).ConfigureAwait(false));
                }
                catch (JsonException ex)
                {
                    primaryError = ex;
                    MetadataFileStorage.TryQuarantine(FilePath, ".corrupt_");
                }
                catch (Exception ex)
                {
                    primaryError = ex;
                }
            }

            var backupFileExists = MetadataFileStorage.Exists(BackupPath);
            if (backupFileExists)
            {
                try
                {
                    var recovered = await LoadFromFileAsync(BackupPath).ConfigureAwait(false);
                    // Preserve the validated fallback even if quarantine or this repair fails.
                    var protectedDownloads = recovered.Downloads is { } downloads
                        ? downloads.ProtectExistingInstallers().ProtectItchPackages() with { FirstArchiveInstallHintPending = false }
                        : null;
                    if (protectedDownloads != null && protectedDownloads != recovered.Downloads)
                    {
                        recovered.Downloads = protectedDownloads;
                        try
                        {
                            await MetadataFileStorage.WriteNewAsync(TempPath, Serialize(recovered)).ConfigureAwait(false);
                            MetadataFileStorage.Publish(TempPath, FilePath);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        finally { MetadataFileStorage.TryDeleteTemporaryFile(TempPath); }
                    }
                    else
                        MetadataFileStorage.TryPublishCopy(BackupPath, FilePath);
                    return AcceptLoaded(recovered, fromBackup: true);
                }
                catch (Exception ex)
                {
                    backupError = ex;
                }
            }

            if (!mainFileExists && !backupFileExists && !MetadataFileStorage.HasPreviousData(FilePath))
            {
                var settings = new AppSettings();
                // Existing profiles can have a library or queue even if their settings file is absent.
                if (!MetadataFileStorage.Exists(Path.Combine(SettingsFolder, MediaDataService.FileName)) &&
                    !MetadataFileStorage.Exists(Path.Combine(SettingsFolder, "retromind_tree.bak")) &&
                    !MetadataFileStorage.Exists(Path.Combine(SettingsFolder, "State", "downloads.json")) &&
                    !Stores.GameArchiveConfiguration.IsConfigured(settings.Downloads, SettingsFolder))
                    settings.Downloads = DownloadSettings.ForNewProfile();
                return AcceptLoaded(settings);
            }

            throw RecordLoadFailure(
                primaryError ?? (!backupFileExists ? new IOException("Previous settings recovery files exist.") : null),
                backupError);
        }
        catch (SettingsLoadException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw RecordLoadFailure(primaryError ?? ex, backupError);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private AppSettings AcceptLoaded(AppSettings settings, bool fromBackup = false)
    {
        var downloads = settings.Downloads ?? new DownloadSettings();
        if (downloads.ConfirmedGogCleanupConsent == null) downloads = downloads.ProtectExistingInstallers();
        settings.Downloads = downloads.ConfirmedItchCleanupConsent != null ? downloads : downloads.ProtectItchPackages();
        _loaded = true;
        _loadedFromBackup = fromBackup;
        return settings;
    }

    private void AcceptWritten()
    {
        _loaded = true;
        _loadedFromBackup = false;
        Interlocked.Exchange(ref _loadFailure, null);
    }

    private async Task<AppSettings> LoadFromFileAsync(string path)
    {
        using var stream = MetadataFileStorage.OpenRead(path);
        var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream).ConfigureAwait(false)
                       ?? throw new JsonException($"Settings file '{path}' contains null instead of settings.");

        ValidateSettingsStructure(settings);
        UnprotectSensitiveData(settings);
        return settings;
    }

    /// <summary>
    /// Serializes the settings using the same options as SaveAsync.
    /// Call this on the UI thread to avoid cross-thread collection access.
    /// </summary>
    public string Serialize(AppSettings settings)
    {
        if (settings == null) throw new ArgumentNullException(nameof(settings));

        var options = CreateSerializerOptions();
        return JsonSerializer.Serialize(settings, options);
    }

    /// <summary>
    /// Publishes settings after legacy secrets were moved to the persistent secret store.
    /// Both the primary file and its stable backup receive the sanitized snapshot so the
    /// normal backup step cannot retain the preceding secret-bearing JSON.
    /// </summary>
    internal async Task SaveAfterSecretMigrationAsync(
        AppSettings settings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfRegularSaveDisallowed();

        var json = Serialize(settings);
        ValidateSerializedSettings(json);

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfRegularSaveDisallowed();
            Directory.CreateDirectory(SettingsFolder);
            if (!_loaded)
                await VerifyExistingSettingsAsync().ConfigureAwait(false);

            try
            {
                // Publishing the sanitized backup first leaves a valid copy if
                // the process stops before the primary replacement.
                MetadataFileStorage.PrepareTemporaryPath(TempPath);
                MetadataFileStorage.PrepareTemporaryPath(MigrationBackupTempPath);
                await MetadataFileStorage.WriteNewAsync(TempPath, json).ConfigureAwait(false);
                await MetadataFileStorage.WriteNewAsync(MigrationBackupTempPath, json).ConfigureAwait(false);
                MetadataFileStorage.Publish(MigrationBackupTempPath, BackupPath);
                MetadataFileStorage.Publish(TempPath, FilePath);
                AcceptWritten();
            }
            finally
            {
                MetadataFileStorage.TryDeleteTemporaryFile(TempPath);
                MetadataFileStorage.TryDeleteTemporaryFile(MigrationBackupTempPath);
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    /// <summary>
    /// Saves a pre-serialized JSON snapshot to disk asynchronously using
    /// the same atomic write strategy as SaveAsync.
    /// </summary>
    public async Task SaveJsonAsync(string json, CancellationToken cancellationToken = default)
    {
        await SaveJsonCoreAsync(json, ThrowIfRegularSaveDisallowed, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates and restores serialized settings through the normal atomic write gate.
    /// Unlike a regular save, this can recover a service whose persisted settings failed to load.
    /// </summary>
    public async Task RestoreJsonAsync(string json)
    {
        ValidateSerializedSettings(json);
        await SaveJsonCoreAsync(ProtectRestoredArchiveRetention(json), ensureSaveAllowed: null).ConfigureAwait(false);
    }

    internal static string ProtectRestoredArchiveRetention(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject root || root[nameof(AppSettings.Downloads)] is not JsonObject downloads)
            return json;
        var changed = false;
        foreach (var name in new[] { nameof(DownloadSettings.GogRetention), nameof(DownloadSettings.GogCleanupConsent),
                     nameof(DownloadSettings.GogCleanupArchiveId), nameof(DownloadSettings.GogCleanupFileSystem),
                     nameof(DownloadSettings.GogCleanupExplicitConfirmation),
                     nameof(DownloadSettings.GogImportedCleanupConsent),
                     nameof(DownloadSettings.GogCleanupNewProfileDefault), nameof(DownloadSettings.ItchCleanupApproval),
                     nameof(DownloadSettings.FirstArchiveInstallHintPending) })
            changed |= downloads.Remove(name);
        return changed ? root.ToJsonString() : json;
    }

    internal static void ValidateSerializedSettings(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new JsonException("The serialized settings are empty.");

        var settings = JsonSerializer.Deserialize<AppSettings>(json)
                       ?? throw new JsonException(
                           "The serialized settings contain null instead of application settings.");
        ValidateSettingsStructure(settings);
    }

    private static void ValidateSettingsStructure(AppSettings settings)
    {
        ValidateRequiredList(settings.SavedSearchTerms, "$.SavedSearchTerms");
        if (settings.SavedSearchOnlyFavorites == null)
            throw InvalidNull("$.SavedSearchOnlyFavorites");
        ValidateRequiredList(settings.SteamLibraryPaths, "$.SteamLibraryPaths");
        ValidateOptionalList(settings.LastBigModeNavigationPath, "$.LastBigModeNavigationPath");
        if (settings.BigModeNavigation != null)
            ValidateOptionalList(settings.BigModeNavigation.EnteredNodeIds, "$.BigModeNavigation.EnteredNodeIds");

        if (settings.ControllerBindings == null)
            throw InvalidNull("$.ControllerBindings");
        if (settings.KeyboardBindings == null)
            throw InvalidNull("$.KeyboardBindings");
        if (settings.ScraperImport == null)
            throw InvalidNull("$.ScraperImport");
        if (settings.RetroAchievements == null)
            throw InvalidNull("$.RetroAchievements");
        if (settings.SteamAchievements == null)
            throw InvalidNull("$.SteamAchievements");

        ValidateRequiredList(settings.Emulators, "$.Emulators");
        for (var index = 0; index < settings.Emulators.Count; index++)
        {
            var emulator = settings.Emulators[index]!;
            if (emulator.EnvironmentOverrides == null)
                throw InvalidNull($"$.Emulators[{index}].EnvironmentOverrides");

            ValidateDictionaryValues(
                emulator.EnvironmentOverrides,
                $"$.Emulators[{index}].EnvironmentOverrides");
            ValidateOptionalList(
                emulator.NativeWrappersOverride,
                $"$.Emulators[{index}].NativeWrappersOverride");
        }

        ValidateRequiredList(settings.Scrapers, "$.Scrapers");
        ValidateRequiredList(settings.RunnerVersions, "$.RunnerVersions");
    }

    private static void ValidateRequiredList<T>(IReadOnlyList<T>? values, string path)
        where T : class
    {
        if (values == null)
            throw InvalidNull(path);

        ValidateOptionalList(values, path);
    }

    private static void ValidateOptionalList<T>(IReadOnlyList<T>? values, string path)
        where T : class
    {
        if (values == null)
            return;

        for (var index = 0; index < values.Count; index++)
        {
            if (values[index] == null)
                throw InvalidNull($"{path}[{index}]");
        }
    }

    private static void ValidateDictionaryValues(
        IReadOnlyDictionary<string, string> values,
        string path)
    {
        foreach (var pair in values)
        {
            if (pair.Value == null)
                throw InvalidNull($"{path}[{JsonSerializer.Serialize(pair.Key)}]");
        }
    }

    private static JsonException InvalidNull(string path) =>
        new($"Settings member '{path}' must not be null.");

    private async Task SaveJsonCoreAsync(
        string json,
        Action? ensureSaveAllowed,
        CancellationToken cancellationToken = default,
        Func<Task>? publish = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        cancellationToken.ThrowIfCancellationRequested();
        ensureSaveAllowed?.Invoke();

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ensureSaveAllowed?.Invoke();

            MetadataRestoreTransaction.RequireNoPending(SettingsFolder);
            Directory.CreateDirectory(SettingsFolder);
            if (ensureSaveAllowed != null && !_loaded)
                await VerifyExistingSettingsAsync().ConfigureAwait(false);

            // Once writing begins, finish publishing without cancellation.
            try
            {
                MetadataFileStorage.PrepareTemporaryPath(TempPath);
                await MetadataFileStorage.WriteNewAsync(TempPath, json).ConfigureAwait(false);
                if (ensureSaveAllowed != null && !_loadedFromBackup)
                    MetadataFileStorage.TryPublishCopy(FilePath, BackupPath);

                MetadataFileStorage.Publish(TempPath, FilePath);
                AcceptWritten();
                if (publish != null)
                    await publish().ConfigureAwait(false);
            }
            finally
            {
                MetadataFileStorage.TryDeleteTemporaryFile(TempPath);
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private async Task VerifyExistingSettingsAsync()
    {
        try
        {
            if (MetadataFileStorage.Exists(FilePath))
                await LoadFromFileAsync(FilePath).ConfigureAwait(false);
            else if (MetadataFileStorage.Exists(BackupPath) || MetadataFileStorage.HasPreviousData(FilePath))
                throw new IOException("Load the existing settings before saving them.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new SettingsLoadException(ex, null);
        }
    }

    private SettingsLoadException RecordLoadFailure(Exception? primaryError, Exception? backupError)
    {
        var failure = new SettingsLoadException(primaryError, backupError);
        return Interlocked.CompareExchange(ref _loadFailure, failure, null) ?? failure;
    }

    private void ThrowIfLoadFailed()
    {
        if (LoadFailure is { } failure)
            throw failure;
    }

    private void ThrowIfRegularSaveDisallowed()
    {
        ThrowIfLoadFailed();
        MetadataRestoreTransaction.RequireNoPending(SettingsFolder);
        if (Volatile.Read(ref _regularSavesBlocked))
            throw new OperationCanceledException("Regular settings saves are blocked by a metadata restore.");
    }

    private void UnprotectSensitiveData(AppSettings settings)
    {
        foreach (var scraper in settings.Scrapers)
        {
            scraper.ApiKey = SecurityHelper.Decrypt(scraper.EncryptedApiKey ?? "");
            scraper.Password = SecurityHelper.Decrypt(scraper.EncryptedPassword ?? "");
            scraper.ClientSecret = SecurityHelper.Decrypt(scraper.EncryptedClientSecret ?? "");
        }
    }

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        return new JsonSerializerOptions { WriteIndented = true };
    }

}
