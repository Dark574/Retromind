using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;

namespace Retromind.ViewModels;

public partial class SettingsViewModel
{
    private AchievementSecretRollbackState? _achievementSecretRollbackState;
    private ScraperCredentialRollbackState? _scraperCredentialRollbackState;

    private sealed record AchievementSecretRollbackState(
        bool RestoreRetroAchievementsKey,
        string? RetroAchievementsApiKey,
        bool RestoreSteamKey,
        string? SteamApiKey,
        RetroAchievementsSettings RetroAchievementsSettings,
        SteamAchievementsSettings SteamAchievementsSettings);

    private sealed record ScraperCredentialRollbackState(
        ScraperCredentialService.ScraperCredentialTransaction Transaction,
        List<ScraperConfig> PreviousProfiles);

    private bool CanSave()
    {
        // Prevent persisting half-configured scraper entries.
        return !_archiveConfirming && !IsGeReleaseDownloadActive && !ShelfImportBusy &&
               Scrapers.All(s => s.Type != ScraperType.None) &&
               Scrapers.All(HasCompleteScreenScraperMemberCredentials) &&
               CanSaveRetroAchievements() &&
               CanSaveSteamAchievements();
    }

    private static bool HasCompleteScreenScraperMemberCredentials(ScraperConfig scraper)
    {
        if (scraper.Type != ScraperType.ScreenScraper)
            return true;

        return string.IsNullOrWhiteSpace(scraper.Username) ==
               string.IsNullOrWhiteSpace(scraper.Password);
    }

    private void RefreshHintProperties()
    {
        OnPropertyChanged(nameof(IsTmdbSelected));
        OnPropertyChanged(nameof(IsIgdbSelected));
        OnPropertyChanged(nameof(IsEmuMoviesSelected));
        OnPropertyChanged(nameof(IsTheGamesDbSelected));
        OnPropertyChanged(nameof(IsSteamGridDbSelected));
        OnPropertyChanged(nameof(IsGoogleBooksSelected));
        OnPropertyChanged(nameof(IsComicVineSelected));
        OnPropertyChanged(nameof(IsScreenScraperSelected));
        OnPropertyChanged(nameof(IsApiKeyUsedSelected));
        OnPropertyChanged(nameof(IsApiKeyRequiredSelected));
        OnPropertyChanged(nameof(IsLanguageSelectionSupported));
    }

    // --- Emulator wrapper editor actions ---

    private void AddEmulatorWrapper()
    {
        EmulatorNativeWrappers.Add(new LaunchWrapperRow());
        MoveEmulatorWrapperUpCommand.NotifyCanExecuteChanged();
        MoveEmulatorWrapperDownCommand.NotifyCanExecuteChanged();
    }

    private void RemoveEmulatorWrapper(LaunchWrapperRow? row)
    {
        if (row == null) return;
        EmulatorNativeWrappers.Remove(row);
        MoveEmulatorWrapperUpCommand.NotifyCanExecuteChanged();
        MoveEmulatorWrapperDownCommand.NotifyCanExecuteChanged();
    }

    private void MoveEmulatorWrapperUp(LaunchWrapperRow? row)
    {
        if (row == null) return;

        var idx = EmulatorNativeWrappers.IndexOf(row);
        if (idx <= 0) return;

        EmulatorNativeWrappers.Move(idx, idx - 1);
        MoveEmulatorWrapperUpCommand.NotifyCanExecuteChanged();
        MoveEmulatorWrapperDownCommand.NotifyCanExecuteChanged();
    }

    private void MoveEmulatorWrapperDown(LaunchWrapperRow? row)
    {
        if (row == null) return;

        var idx = EmulatorNativeWrappers.IndexOf(row);
        if (idx < 0 || idx >= EmulatorNativeWrappers.Count - 1) return;

        EmulatorNativeWrappers.Move(idx, idx + 1);
        MoveEmulatorWrapperUpCommand.NotifyCanExecuteChanged();
        MoveEmulatorWrapperDownCommand.NotifyCanExecuteChanged();
    }
    
    // --- Emulator env-var editor actions ---

    private void AddEmulatorEnvVar()
    {
        var row = new EnvVarRow();
        row.PropertyChanged += OnEmulatorEnvironmentRowPropertyChanged;
        EmulatorEnvironmentOverrides.Add(row);
    }

    private void RemoveEmulatorEnvVar(EnvVarRow? row)
    {
        if (row == null) return;
        row.PropertyChanged -= OnEmulatorEnvironmentRowPropertyChanged;
        EmulatorEnvironmentOverrides.Remove(row);
        RefreshEmulatorExecutableResolution();
    }

    private void ApplyPortableXdgPreset()
    {
        ApplyPortableOverrides(includeHome: false);
    }

    private void ApplyPortableXdgAndHomePreset()
    {
        ApplyPortableOverrides(includeHome: true);
    }

    private void ApplyPortableOverrides(bool includeHome)
    {
        if (SelectedEmulator == null)
            return;

        SelectedEmulator.XdgMode = EmulatorConfig.XdgOverrideMode.Custom;
        SelectedEmulator.XdgConfigPath = "Home/.config";
        SelectedEmulator.XdgDataPath = "Home/.local/share";
        SelectedEmulator.XdgCachePath = "Home/.cache";
        SelectedEmulator.XdgStatePath = "Home/.local/state";

        if (includeHome)
            UpsertEmulatorEnvVar("HOME", "Home");
    }

    private void UpsertEmulatorEnvVar(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;

        var existing = EmulatorEnvironmentOverrides
            .FirstOrDefault(row => string.Equals(row.Key?.Trim(), key, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            existing.Value = value;
            return;
        }

        var row = new EnvVarRow
        {
            Key = key,
            Value = value
        };
        row.PropertyChanged += OnEmulatorEnvironmentRowPropertyChanged;
        EmulatorEnvironmentOverrides.Add(row);
    }

    // --- Actions ---

    private void AddEmulator()
    {
        var newEmu = new EmulatorConfig { Name = Strings.Profile_New };
        newEmu.PropertyChanged += OnAnyEmulatorPropertyChanged;
        Emulators.Add(newEmu);
        SelectedEmulator = newEmu; 
    }

    private void RemoveEmulator()
    {
        if (SelectedEmulator is { } emulator)
        {
            emulator.PropertyChanged -= OnAnyEmulatorPropertyChanged;
            Emulators.Remove(emulator);
            SelectedEmulator = null;
            _emulatorEdits.Remove(emulator);
            RecomputeRunnerUsageCounts();
            RebuildSelectedEmulatorRunnerVersionOptions();
        }
    }

    private void AddScraper()
    {
        var newScraper = new ScraperConfig
        {
            // Start unconfigured; user picks the provider manually.
            Type = ScraperType.None
        };
        
        Scrapers.Add(newScraper);
        SelectedScraper = newScraper;
        SaveCommand.NotifyCanExecuteChanged();
    }

    private void RemoveScraper()
    {
        if (SelectedScraper != null)
        {
            // Unsubscribe from event to prevent leaks
            SelectedScraper.PropertyChanged -= OnScraperPropertyChanged;
            
            Scrapers.Remove(SelectedScraper);
            SelectedScraper = null;
            SaveCommand.NotifyCanExecuteChanged();
        }
    }
    
    private async Task ConvertExistingToPortableAsync()
    {
        // Forward the request to whoever is listening (typically MainWindowViewModel)
        if (RequestPortableMigration != null)
        {
            try
            {
                await RequestPortableMigration.Invoke();
            }
            catch
            {
                // Best-effort: migration errors are handled by the subscriber
            }
        }
    }

    private async Task ChangeParentalPasswordAsync()
    {
        if (RequestParentalPasswordChange == null)
            return;

        try
        {
            await RequestParentalPasswordChange.Invoke();
        }
        catch
        {
            // best-effort: caller owns error handling/UI feedback
        }
    }
    
    private async Task SaveAsync()
    {
        if (!CanSave())
            return;
        if (!ArchiveConfigurationCurrent)
        {
            await ShowArchiveConfigurationChangedAsync();
            return;
        }

        EnsureRunnerVersionIds();

        if (SelectedEmulator is { } selected)
            RememberEmulatorEdits(selected);
        foreach (var (emulator, edits) in _emulatorEdits)
            ApplyEmulatorEdits(emulator, edits.Wrappers, edits.Environment);

        if (PreferPortableLaunchPaths)
        {
            foreach (var emulator in Emulators)
            {
                if (emulator == null)
                    continue;

                var previous = _targetSettings.Emulators.FirstOrDefault(profile => profile.Id == emulator.Id);
                ConvertChangedEmulatorPathsToPortable(emulator, previous);
            }

            foreach (var runner in RunnerVersions)
            {
                runner.Path = PortablePathHelper.ConvertPathToPortableIfInsideDataRootPreserveEmpty(runner.Path) ?? runner.Path;
            }
        }

        // Complete the working model first, then copy only the settings owned by
        // this dialog into the shared runtime settings object.
        _appSettings.Emulators = Emulators.ToList();
        _appSettings.Scrapers = Scrapers.ToList();
        _appSettings.RunnerVersions = RunnerVersions.Select(r => r.ToModel()).ToList();
        _appSettings.SteamLibraryPaths = SteamLibraryPaths.ToList();
        ApplyRetroAchievementsSettings();
        ApplySteamAchievementsSettings();

        // Validate and clone the complete working model before changing secrets.
        // After the secret transaction succeeds, applying this detached snapshot
        // to the runtime settings is an in-memory operation only.
        var committed = CreateWorkingCopy(_appSettings);

        if (!await SaveScraperCredentialsAsync(committed.Scrapers))
            return;

        if (!await SaveAchievementSecretsAsync())
        {
            await RollbackScraperCredentialChangesAsync();
            return;
        }

        if (_disposed || !ArchiveConfigurationCurrent)
        {
            await RollbackAchievementChangesAsync();
            await RollbackScraperCredentialChangesAsync();
            if (!_disposed)
                await ShowArchiveConfigurationChangedAsync();
            return;
        }
        ApplyWorkingCopyToTarget(committed);
        SavedShelfDraft = committed.Shelf;
        IsSaved = true;
        RequestClose?.Invoke();
    }

    private void ApplyEmulatorEdits(EmulatorConfig emulator, LaunchWrapperRow[] wrappers, EnvVarRow[] environment)
    {
        var existingWrappers = emulator.NativeWrappersOverride ?? [];
        if (!wrappers.Select(row => (row.Path, row.Args))
            .SequenceEqual(existingWrappers.Select(wrapper => (wrapper.Path, wrapper.Args ?? string.Empty))))
        {
            var edited = wrappers.Select(row => row.ToModel()).Where(wrapper => wrapper.Path.Length != 0).ToList();
            if (PreferPortableLaunchPaths)
                PortablePathHelper.ConvertWrapperPathsToPortable(edited);
            emulator.NativeWrappersOverride = edited;
        }

        if (!environment.Select(row => (row.Key, row.Value))
            .SequenceEqual(emulator.EnvironmentOverrides.Select(pair => (pair.Key, pair.Value))))
        {
            foreach (var row in environment.Where(row => !string.IsNullOrWhiteSpace(row.Key)))
                emulator.EnvironmentOverrides[row.Key.Trim()] = row.Value ?? string.Empty;

            var remainingKeys = environment.Select(row => row.Key?.Trim() ?? string.Empty)
                .ToHashSet(emulator.EnvironmentOverrides.Comparer);
            foreach (var key in emulator.EnvironmentOverrides.Keys.Where(key => !remainingKeys.Contains(key)).ToArray())
                emulator.EnvironmentOverrides.Remove(key);

            if (PreferPortableLaunchPaths)
                EnvironmentPathHelper.ConvertDataRootPathsToPortable(emulator.EnvironmentOverrides);
        }
    }

    private async Task<bool> SaveScraperCredentialsAsync(IReadOnlyList<ScraperConfig> committedProfiles)
    {
        _scraperCredentialRollbackState = null;
        ScraperCredentialStatusText = string.Empty;

        if (_scraperCredentialService == null)
            return true;

        var previousProfiles = CloneScraperProfiles(_targetSettings.Scrapers);
        try
        {
            var transaction = await _scraperCredentialService.ApplyChangesAsync(
                _targetSettings.Scrapers,
                committedProfiles).ConfigureAwait(true);
            _scraperCredentialRollbackState = new ScraperCredentialRollbackState(
                transaction,
                previousProfiles);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Scraper credentials could not be stored: {ex.Message}");
            SetScraperCredentialWriteFailure();
            return false;
        }
    }

    internal async Task<bool> RollbackScraperCredentialChangesAsync()
    {
        var rollbackState = _scraperCredentialRollbackState;
        if (rollbackState == null)
            return true;

        var restored = await rollbackState.Transaction.RollbackAsync().ConfigureAwait(true);
        _targetSettings.Scrapers = CloneScraperProfiles(rollbackState.PreviousProfiles);
        _scraperCredentialRollbackState = null;

        if (!restored)
            SetScraperCredentialRollbackFailure();

        return restored;
    }

    internal void CompleteScraperCredentialChanges()
    {
        _scraperCredentialRollbackState?.Transaction.Complete();
        _scraperCredentialRollbackState = null;
    }

    private void SetScraperCredentialWriteFailure()
    {
        ScraperCredentialStatusText = T(
            "Settings.Scraper.CredentialsStoreFailed",
            "The scraper credentials could not be stored in the system keyring. The settings were not saved.");
    }

    private void SetScraperCredentialRollbackFailure()
    {
        ScraperCredentialStatusText = T(
            "Settings.Scraper.CredentialsRollbackFailed",
            "The previous scraper credentials could not be fully restored. Check the scraper profiles before saving again.");
    }

    private static List<ScraperConfig> CloneScraperProfiles(IReadOnlyList<ScraperConfig> source)
    {
        var json = JsonSerializer.Serialize(source);
        var clone = JsonSerializer.Deserialize<List<ScraperConfig>>(json) ?? [];
        for (var index = 0; index < clone.Count && index < source.Count; index++)
        {
            clone[index].ApiKey = source[index].ApiKey;
            clone[index].Password = source[index].Password;
            clone[index].ClientSecret = source[index].ClientSecret;
        }

        return clone;
    }

    private async Task CancelAsync()
    {
        await CancelGeReleaseDownloadAsync();
        RequestClose?.Invoke();
    }

    private void ApplyWorkingCopyToTarget(AppSettings committed)
    {
        _targetSettings.PreferPortableLaunchPaths = committed.PreferPortableLaunchPaths;
        _targetSettings.UsePortableHomeInAppImage = committed.UsePortableHomeInAppImage;
        _targetSettings.ForcePortableHomeInAppImage = committed.ForcePortableHomeInAppImage;
        _targetSettings.EnableSelectionMusicPreview = committed.EnableSelectionMusicPreview;
        _targetSettings.IgnoreLeadingArticlesInSort = committed.IgnoreLeadingArticlesInSort;
        _targetSettings.ShowStoreBadges = committed.ShowStoreBadges;
        _targetSettings.Downloads = committed.Downloads;
        _targetSettings.EnableGogGalaxyIntegration = committed.EnableGogGalaxyIntegration;
        _targetSettings.RootBigModeThemePath = committed.RootBigModeThemePath;
        _targetSettings.EnableBigModeHomeScreen = committed.EnableBigModeHomeScreen;
        _targetSettings.RestoreBigModeNavigationOnStartup = committed.RestoreBigModeNavigationOnStartup;
        _targetSettings.ControllerBindings = committed.ControllerBindings;
        _targetSettings.KeyboardBindings = committed.KeyboardBindings;
        _targetSettings.EnableAutomaticMetadataBackups = committed.EnableAutomaticMetadataBackups;
        _targetSettings.BackupBeforeBulkEdit = committed.BackupBeforeBulkEdit;
        _targetSettings.BackupBeforeBulkScrape = committed.BackupBeforeBulkScrape;
        _targetSettings.BackupOnStartup = committed.BackupOnStartup;
        _targetSettings.BackupBeforeRestore = committed.BackupBeforeRestore;
        _targetSettings.Emulators = committed.Emulators;
        _targetSettings.Scrapers = committed.Scrapers;
        _targetSettings.RunnerVersions = committed.RunnerVersions;
        _targetSettings.SteamLibraryPaths = committed.SteamLibraryPaths;
        _targetSettings.ScraperImport = committed.ScraperImport;
        _targetSettings.RetroAchievements = committed.RetroAchievements;
        _targetSettings.SteamAchievements = committed.SteamAchievements;
    }

    private async Task<bool> SaveAchievementSecretsAsync()
    {
        var changeRetroAchievementsKey =
            _removeRetroAchievementsApiKeyOnSave ||
            !string.IsNullOrWhiteSpace(RetroAchievementsApiKey);
        var changeSteamKey =
            _removeSteamApiKeyOnSave ||
            !string.IsNullOrWhiteSpace(SteamAchievementsApiKey);

        _achievementSecretRollbackState = null;

        if (!changeRetroAchievementsKey && !changeSteamKey)
            return true;

        string? previousRetroAchievementsKey = null;
        string? previousSteamKey = null;

        if (changeRetroAchievementsKey)
        {
            try
            {
                previousRetroAchievementsKey = await _retroAchievementsAccountService
                    .GetApiKeyAsync()
                    .ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch
            {
                SetRetroAchievementsSecretWriteFailure();
                return false;
            }
        }

        if (changeSteamKey)
        {
            try
            {
                previousSteamKey = await _steamAchievementsAccountService
                    .GetApiKeyAsync()
                    .ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch
            {
                SetSteamSecretWriteFailure();
                return false;
            }
        }

        var rollbackState = new AchievementSecretRollbackState(
            changeRetroAchievementsKey,
            previousRetroAchievementsKey,
            changeSteamKey,
            previousSteamKey,
            CloneRetroAchievementsSettings(_targetSettings.RetroAchievements),
            CloneSteamAchievementsSettings(_targetSettings.SteamAchievements));

        var applyingSteamKey = false;
        try
        {
            if (changeRetroAchievementsKey)
                await ApplyRetroAchievementsSecretChangeAsync().ConfigureAwait(true);

            applyingSteamKey = true;
            if (changeSteamKey)
                await ApplySteamAchievementsSecretChangeAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            var restored = await TryRestoreAchievementSecretsAsync(rollbackState).ConfigureAwait(true);
            if (!restored)
                SetAchievementSecretRollbackFailure();

            return false;
        }
        catch
        {

            if (applyingSteamKey)
                SetSteamSecretWriteFailure();
            else
                SetRetroAchievementsSecretWriteFailure();

            var restored = await TryRestoreAchievementSecretsAsync(rollbackState).ConfigureAwait(true);
            if (!restored)
                SetAchievementSecretRollbackFailure();

            return false;
        }

        _achievementSecretRollbackState = rollbackState;
        return true;
    }

    internal async Task<bool> RollbackAchievementChangesAsync()
    {
        var rollbackState = _achievementSecretRollbackState;
        if (rollbackState == null)
            return true;

        if (!await TryRestoreAchievementSecretsAsync(rollbackState).ConfigureAwait(true))
        {
            SetAchievementSecretRollbackFailure();
            return false;
        }

        _targetSettings.RetroAchievements =
            CloneRetroAchievementsSettings(rollbackState.RetroAchievementsSettings);
        _targetSettings.SteamAchievements =
            CloneSteamAchievementsSettings(rollbackState.SteamAchievementsSettings);
        _achievementSecretRollbackState = null;
        return true;
    }

    internal void CompleteAchievementSecretChanges()
    {
        _achievementSecretRollbackState = null;
    }

    private async Task<bool> TryRestoreAchievementSecretsAsync(
        AchievementSecretRollbackState rollbackState)
    {
        var restored = true;

        if (rollbackState.RestoreSteamKey)
        {
            try
            {
                await RestoreSteamApiKeyAsync(rollbackState.SteamApiKey).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Settings] Failed to restore the previous Steam API key: {ex.Message}");
                restored = false;
            }
        }

        if (rollbackState.RestoreRetroAchievementsKey)
        {
            try
            {
                await RestoreRetroAchievementsApiKeyAsync(rollbackState.RetroAchievementsApiKey)
                    .ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Settings] Failed to restore the previous RetroAchievements API key: {ex.Message}");
                restored = false;
            }
        }

        return restored;
    }

    private Task RestoreRetroAchievementsApiKeyAsync(string? apiKey)
    {
        return string.IsNullOrWhiteSpace(apiKey)
            ? _retroAchievementsAccountService.DeleteApiKeyAsync()
            : _retroAchievementsAccountService.StoreApiKeyAsync(apiKey);
    }

    private Task RestoreSteamApiKeyAsync(string? apiKey)
    {
        return string.IsNullOrWhiteSpace(apiKey)
            ? _steamAchievementsAccountService.DeleteApiKeyAsync()
            : _steamAchievementsAccountService.StoreApiKeyAsync(apiKey);
    }

    private void SetRetroAchievementsSecretWriteFailure()
    {
        RetroAchievementsStatusText = T(
            "Settings_RetroAchievementsStatusSecretWriteFailed",
            "The Web API key could not be stored. The settings were not saved.");
    }

    private void SetSteamSecretWriteFailure()
    {
        SteamAchievementsStatusText = T(
            "Settings_SteamAchievementsStatusSecretWriteFailed",
            "The Steam Web API key could not be stored. The settings were not saved.");
    }

    private void SetAchievementSecretRollbackFailure()
    {
        var message = T(
            "Settings_AchievementSecretRollbackFailed",
            "The account key change failed and the previous keys could not be fully restored. Check both achievement integrations before saving again.");
        RetroAchievementsStatusText = message;
        SteamAchievementsStatusText = message;
    }

    private static RetroAchievementsSettings CloneRetroAchievementsSettings(
        RetroAchievementsSettings? settings)
    {
        return new RetroAchievementsSettings
        {
            Enabled = settings?.Enabled ?? false,
            ShowInBigMode = settings?.ShowInBigMode ?? true,
            Username = settings?.Username,
            UserUlid = settings?.UserUlid
        };
    }

    private static SteamAchievementsSettings CloneSteamAchievementsSettings(
        SteamAchievementsSettings? settings)
    {
        return new SteamAchievementsSettings
        {
            Enabled = settings?.Enabled ?? false,
            ShowInBigMode = settings?.ShowInBigMode ?? true,
            SteamId64 = settings?.SteamId64
        };
    }

    private void EnsureRunnerVersionIds()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var runner in RunnerVersions)
        {
            var id = runner.Id?.Trim();
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
            {
                id = Guid.NewGuid().ToString();
                runner.Id = id;
                seen.Add(id);
            }
            else if (!string.Equals(runner.Id, id, StringComparison.Ordinal))
            {
                runner.Id = id;
            }
        }
    }

    private async Task BrowsePathAsync()
    {
        if (SelectedEmulator is not { } emulator) return;

        var provider = ResolveStorageProvider();
        if (provider == null) return;

        var result = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = EmulatorSettingsStrings.BrowseProgram,
            AllowMultiple = false
        });

        if (result != null && result.Count > 0 && ReferenceEquals(emulator, SelectedEmulator))
        {
            var path = result[0].Path.LocalPath;
            if (PreferPortableLaunchPaths &&
                PortablePathHelper.TryMakeDataRelativeIfInsideDataRoot(path, out var relativePath))
            {
                emulator.Path = relativePath;
            }
            else
            {
                emulator.Path = path;
            }
        }
    }

    private LaunchExecutableResolution GetSelectedEmulatorExecutableResolution()
    {
        var pathOverride = EmulatorEnvironmentOverrides.LastOrDefault(row =>
            string.Equals(row.Key?.Trim(), "PATH", StringComparison.OrdinalIgnoreCase));
        var effectivePath = pathOverride == null
            ? Environment.GetEnvironmentVariable("PATH")
            : pathOverride.Value;

        return LaunchExecutablePathHelper.ResolveForDisplay(
            SelectedEmulator?.Path,
            effectivePath);
    }

    private void RefreshEmulatorExecutableResolution()
    {
        EmulatorExecutableVersionText = string.Empty;
        OnPropertyChanged(nameof(EmulatorExecutableResolutionText));
        OnPropertyChanged(nameof(EmulatorExecutableResolutionHint));
        OnPropertyChanged(nameof(IsEmulatorWineVersionCheckVisible));
        CheckEmulatorExecutableVersionCommand?.NotifyCanExecuteChanged();
    }

    private bool CanCheckEmulatorExecutableVersion()
        => !IsCheckingEmulatorExecutableVersion && IsEmulatorWineVersionCheckVisible;

    private async Task CheckEmulatorExecutableVersionAsync()
    {
        var emulator = SelectedEmulator;
        var resolution = GetSelectedEmulatorExecutableResolution();
        if (!resolution.IsAvailable ||
            !LaunchExecutablePathHelper.IsWineExecutable(resolution.ResolvedPath))
        {
            return;
        }

        IsCheckingEmulatorExecutableVersion = true;
        CheckEmulatorExecutableVersionCommand.NotifyCanExecuteChanged();
        EmulatorExecutableVersionText = T(
            "Settings_EmulatorExecutableVersionChecking",
            "Checking...");

        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = resolution.ResolvedPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            process.StartInfo.ArgumentList.Add("--version");
            HostProcessEnvironmentSanitizer.Sanitize(process.StartInfo);

            if (!process.Start())
            {
                throw new InvalidOperationException(T(
                    "Settings_EmulatorExecutableVersionStartFailed",
                    "Wine could not be started."));
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            var exitTask = process.WaitForExitAsync();
            if (await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(3))) != exitTask)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best-effort timeout cleanup.
                }

                try
                {
                    await process.WaitForExitAsync();
                    await Task.WhenAll(stdoutTask, stderrTask);
                }
                catch
                {
                    // The timeout message below is the actionable result.
                }

                throw new TimeoutException(T(
                    "Settings_EmulatorExecutableVersionTimeout",
                    "The Wine version check timed out."));
            }

            await exitTask;
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var version = FirstNonEmptyLine(stdout) ?? FirstNonEmptyLine(stderr);
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(version))
            {
                throw new InvalidOperationException(T(
                    "Settings_EmulatorExecutableVersionUnavailable",
                    "Wine did not report a version."));
            }

            if (IsCurrentResolution())
                EmulatorExecutableVersionText = version;
        }
        catch (Exception ex)
        {
            if (IsCurrentResolution())
                EmulatorExecutableVersionText = string.Format(
                    T("Settings_EmulatorExecutableVersionFailedFormat", "Version check failed: {0}"),
                    ex.Message);
        }
        finally
        {
            IsCheckingEmulatorExecutableVersion = false;
            CheckEmulatorExecutableVersionCommand.NotifyCanExecuteChanged();
        }

        bool IsCurrentResolution() =>
            ReferenceEquals(SelectedEmulator, emulator) && GetSelectedEmulatorExecutableResolution() == resolution;
    }

    private static string? FirstNonEmptyLine(string? value)
        => value?
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

    private static void ConvertChangedEmulatorPathsToPortable(EmulatorConfig emulator, EmulatorConfig? previous)
    {
        if (emulator.Path != previous?.Path)
            emulator.Path = PortablePathHelper.ConvertPathToPortableIfInsideDataRootPreserveEmpty(emulator.Path) ?? emulator.Path;
        if (emulator.XdgConfigPath != previous?.XdgConfigPath)
            emulator.XdgConfigPath = PortablePathHelper.ConvertPathToPortableIfInsideDataRootPreserveEmpty(emulator.XdgConfigPath);
        if (emulator.XdgDataPath != previous?.XdgDataPath)
            emulator.XdgDataPath = PortablePathHelper.ConvertPathToPortableIfInsideDataRootPreserveEmpty(emulator.XdgDataPath);
        if (emulator.XdgCachePath != previous?.XdgCachePath)
            emulator.XdgCachePath = PortablePathHelper.ConvertPathToPortableIfInsideDataRootPreserveEmpty(emulator.XdgCachePath);
        if (emulator.XdgStatePath != previous?.XdgStatePath)
            emulator.XdgStatePath = PortablePathHelper.ConvertPathToPortableIfInsideDataRootPreserveEmpty(emulator.XdgStatePath);
    }

    private async Task BrowseSteamLibraryPathAsync()
    {
        var provider = ResolveStorageProvider();
        if (provider == null) return;

        var result = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Strings.Dialog_SelectSteamLibraryFolder,
            AllowMultiple = false
        });

        if (result == null || result.Count == 0) return;

        AddSteamLibraryPath(result[0].Path.LocalPath);
    }

    private void AddSteamLibraryPath()
    {
        AddSteamLibraryPath(SteamLibraryPathInput);
    }

    private void AddSteamLibraryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        var trimmed = path.Trim();
        var normalized = NormalizePathSafe(trimmed);

        if (SteamLibraryPaths.Any(path => FileSystemPathIdentity.Equals(path, normalized)))
        {
            SteamLibraryPathInput = string.Empty;
            return;
        }

        SteamLibraryPaths.Add(normalized);
        SteamLibraryPathInput = string.Empty;
    }

    private void RemoveSteamLibraryPath()
    {
        if (SelectedSteamLibraryPath == null) return;
        SteamLibraryPaths.Remove(SelectedSteamLibraryPath);
        SelectedSteamLibraryPath = null;
    }

    private static string NormalizePathSafe(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private IStorageProvider? ResolveStorageProvider()
    {
        // Try to resolve StorageProvider:
        // 1. Injected property (Priority)
        // 2. Fallback to active window (Pragmatic approach for dialogs)
        var provider = StorageProvider;
        if (provider == null && Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var activeWindow = desktop.Windows.LastOrDefault(w => w.IsActive) ?? desktop.MainWindow;
            provider = activeWindow?.StorageProvider;
        }

        return provider;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        DisposeShelfDraft();
        CancelArchiveObservation();
        _archiveSetupCancellation?.Cancel();
        _geReleaseDownloadCts?.Cancel();
        DisposeControllerBindings();
        DisposeKeyboardBindings();

        if (!IsSaved && IgnoreLeadingArticlesInSort != _originalIgnoreLeadingArticlesInSort)
        {
            MediaSortHelper.SetIgnoreLeadingArticlesInTitleSort(_originalIgnoreLeadingArticlesInSort);
            RequestSortPreviewRefresh?.Invoke();
        }

        if (SelectedScraper != null)
            SelectedScraper.PropertyChanged -= OnScraperPropertyChanged;

        if (SelectedEmulator != null)
            SelectedEmulator.PropertyChanged -= OnEmulatorPropertyChanged;

        foreach (var row in EmulatorEnvironmentOverrides)
            row.PropertyChanged -= OnEmulatorEnvironmentRowPropertyChanged;

        foreach (var emulator in Emulators)
            emulator.PropertyChanged -= OnAnyEmulatorPropertyChanged;
    }
}
