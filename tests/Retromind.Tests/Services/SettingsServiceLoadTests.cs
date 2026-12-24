using System.Text.Json;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class SettingsServiceLoadTests
{
    [Fact]
    public async Task LoadAsync_ReturnsDefaultsAndAllowsSavingWhenNoPersistedFilesExist()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();

        var settings = await service.LoadAsync();
        Assert.True(settings.Downloads.GameArchiveDisabled);
        Assert.True(settings.Downloads.FirstArchiveInstallHintPending);
        Assert.False(settings.Downloads.DownloadManagerDisabled);
        Assert.Equal(AutomaticUpdateMode.Disabled, settings.Downloads.AutomaticUpdates);
        Assert.False(settings.Downloads.EffectiveKeepGogInstallers);
        Assert.Null(settings.Downloads.ConfirmedGogCleanupConsent);
        Assert.Null(settings.Downloads.ConfirmedItchCleanupConsent);
        settings.ItemWidth = 222;
        await service.SaveAsync(settings);

        Assert.False(service.HasLoadFailure);
        Assert.True(File.Exists(temp.GetPath("app_settings.json")));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task F28I04_UpgradeAndRestoreKeepLegacyArchiveAndManagerModes(bool? archive, bool manager)
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var mode = new Dictionary<string, object> { ["DownloadManagerDisabled"] = manager, ["KeepGogInstallers"] = true };
        if (archive.HasValue) mode["GameArchiveDisabled"] = archive.Value;
        var json = JsonSerializer.Serialize(new { Downloads = mode });
        temp.CreateFile("app_settings.json", json);
        var service = new SettingsService();
        var loaded = await service.LoadAsync();
        Assert.Equal(archive ?? false, loaded.Downloads.GameArchiveDisabled);
        Assert.Equal(manager, loaded.Downloads.DownloadManagerDisabled);
        Assert.False(loaded.Downloads.FirstArchiveInstallHintPending);
        await service.SaveAsync(loaded);
        Assert.Equal(loaded.Downloads, (await new SettingsService().LoadAsync()).Downloads);
        await service.RestoreJsonAsync(json);
        Assert.Equal(loaded.Downloads, (await new SettingsService().LoadAsync()).Downloads);
        Assert.False(Directory.Exists(temp.GetPath("GogOfflineInstallers")));
    }

    [Fact]
    public async Task F28I04_ExistingLibraryWithoutSettingsDoesNotBecomeANewProfile()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        temp.CreateFile(MediaDataService.FileName, "[]");
        var settings = await new SettingsService().LoadAsync();
        Assert.False(settings.Downloads.GameArchiveDisabled);
        Assert.False(settings.Downloads.FirstArchiveInstallHintPending);
    }

    [Fact]
    public async Task LegacyDownloadSettings_DefaultToDailyGogChecksAndPersistASelectedInterval()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        File.WriteAllText(temp.GetPath("app_settings.json"), """{"Downloads":{"AutomaticUpdates":1}}""");

        var settings = await service.LoadAsync();
        Assert.Equal(GogUpdateInterval.Hours24, settings.Downloads.GogUpdateCheckInterval);
        settings.Downloads = settings.Downloads with { GogUpdateCheckInterval = GogUpdateInterval.Days7 };
        await service.SaveAsync(settings);

        var reloaded = await new SettingsService().LoadAsync();
        Assert.Equal(GogUpdateInterval.Days7, reloaded.Downloads.GogUpdateCheckInterval);
        Assert.Equal(AutomaticUpdateMode.DownloadOnly, reloaded.Downloads.AutomaticUpdates);
    }

    [Fact]
    public async Task LegacySettings_KeepDownloadingAndPersistTheSelectedGameplayMode()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        File.WriteAllText(temp.GetPath("app_settings.json"), """{"Downloads":{"AutomaticUpdates":1}}""");
        var service = new SettingsService();

        var settings = await service.LoadAsync();
        Assert.Equal(GameplayDownloadMode.Continue, settings.Downloads.GameplayDownloads);
        settings.Downloads = settings.Downloads with { GameplayDownloads = GameplayDownloadMode.PauseForSelected };
        await service.SaveAsync(settings);

        var reloaded = await new SettingsService().LoadAsync();
        Assert.Equal(GameplayDownloadMode.PauseForSelected, reloaded.Downloads.GameplayDownloads);
        Assert.False(JsonSerializer.Deserialize<MediaItem>("""{"Title":"Legacy"}""")!.PauseDownloadsWhilePlaying);
    }

    [Fact]
    public async Task LegacySettings_RestoreBigModePositionByDefaultAndPersistOptOutWithBookmark()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        File.WriteAllText(temp.GetPath("app_settings.json"),
            """{"BigModeNavigation":{"Version":1,"EnteredNodeIds":["category"],"SelectedMediaId":"game"}}""");

        var settings = await service.LoadAsync();
        Assert.True(settings.RestoreBigModeNavigationOnStartup);
        settings.RestoreBigModeNavigationOnStartup = false;
        await service.SaveAsync(settings);

        var reloaded = await service.LoadAsync();
        Assert.False(reloaded.RestoreBigModeNavigationOnStartup);
        Assert.Equal(["category"], reloaded.BigModeNavigation!.EnteredNodeIds);
        Assert.Equal("game", reloaded.BigModeNavigation.SelectedMediaId);
    }

    [Fact]
    public async Task LoadAsync_DoesNotInspectBackupWhenPrimarySettingsAreValid()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        File.WriteAllText(
            temp.GetPath("app_settings.json"),
            service.Serialize(new AppSettings { ItemWidth = 222 }));
        Directory.CreateDirectory(temp.GetPath("app_settings.json.bak"));

        var settings = await service.LoadAsync();

        Assert.Equal(222, settings.ItemWidth);
        Assert.False(service.HasLoadFailure);
        Assert.True(Directory.Exists(temp.GetPath("app_settings.json.bak")));
    }

    [Fact]
    public async Task LoadAsync_AcceptsLegacyGlobalWrappersAndDropsThemOnNextSave()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        var settingsPath = temp.GetPath("app_settings.json");
        File.WriteAllText(
            settingsPath,
            """
            {
              "DefaultNativeWrappers": [
                { "Path": "legacy-global-wrapper", "Args": "{file}" }
              ],
              "Emulators": [
                {
                  "Id": "legacy-emulator",
                  "Name": "Legacy emulator",
                  "Path": "/usr/bin/example",
                  "NativeWrapperMode": 2,
                  "NativeWrappersOverride": [
                    { "Path": "emulator-wrapper", "Args": "{file}" }
                  ]
                }
              ]
            }
            """);

        var settings = await service.LoadAsync();

        var emulator = Assert.Single(settings.Emulators);
        var wrapper = Assert.Single(emulator.NativeWrappersOverride!);
        Assert.Equal("emulator-wrapper", wrapper.Path);

        await service.SaveAsync(settings);
        var savedJson = await File.ReadAllTextAsync(settingsPath);

        Assert.DoesNotContain("DefaultNativeWrappers", savedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("NativeWrapperMode", savedJson, StringComparison.Ordinal);
        Assert.Contains("emulator-wrapper", savedJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_AcceptsLegacyHeroicPathsAndDropsThemOnNextSave()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        var settingsPath = temp.GetPath("app_settings.json");
        File.WriteAllText(
            settingsPath,
            """
            {
              "HeroicEpicConfigPaths": ["/tmp/legacy-heroic"]
            }
            """);

        var settings = await service.LoadAsync();
        await service.SaveAsync(settings);

        var savedJson = await File.ReadAllTextAsync(settingsPath);
        Assert.DoesNotContain("HeroicEpicConfigPaths", savedJson, StringComparison.Ordinal);
        Assert.DoesNotContain("legacy-heroic", savedJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_UsesBackupAndRestoresPrimaryWhenPrimaryIsCorrupt()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        File.WriteAllText(temp.GetPath("app_settings.json"), "{ invalid primary");
        File.WriteAllText(
            temp.GetPath("app_settings.json.bak"),
            service.Serialize(new AppSettings { ItemWidth = 222 }));

        var settings = await service.LoadAsync();

        Assert.Equal(222, settings.ItemWidth);
        Assert.False(service.HasLoadFailure);
        Assert.Single(Directory.EnumerateFiles(
            temp.RootPath,
            "app_settings.json.corrupt_*",
            SearchOption.TopDirectoryOnly));

        using var restoredJson = JsonDocument.Parse(File.ReadAllText(temp.GetPath("app_settings.json")));
        Assert.Equal(222, restoredJson.RootElement.GetProperty(nameof(AppSettings.ItemWidth)).GetDouble());
    }

    [Fact]
    public async Task LoadAsync_UsesBackupWhenPrimarySettingsAreStructurallyInvalid()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        File.WriteAllText(
            temp.GetPath("app_settings.json"),
            """
            {
              "Emulators": null,
              "Scrapers": []
            }
            """);
        File.WriteAllText(
            temp.GetPath("app_settings.json.bak"),
            service.Serialize(new AppSettings { ItemWidth = 222 }));

        var settings = await service.LoadAsync();

        Assert.Equal(222, settings.ItemWidth);
        Assert.False(service.HasLoadFailure);
        Assert.Single(Directory.EnumerateFiles(
            temp.RootPath,
            "app_settings.json.corrupt_*",
            SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public void ValidateSerializedSettings_AcceptsSparseSettingsObject()
    {
        SettingsService.ValidateSerializedSettings("{}");
    }

    [Theory]
    [InlineData("{\"SavedSearchTerms\":null}", "$.SavedSearchTerms")]
    [InlineData("{\"LastBigModeNavigationPath\":[null]}", "$.LastBigModeNavigationPath[0]")]
    [InlineData("{\"BigModeNavigation\":{\"EnteredNodeIds\":[null]}}", "$.BigModeNavigation.EnteredNodeIds[0]")]
    [InlineData("{\"ControllerBindings\":null}", "$.ControllerBindings")]
    [InlineData("{\"KeyboardBindings\":null}", "$.KeyboardBindings")]
    [InlineData("{\"ScraperImport\":null}", "$.ScraperImport")]
    [InlineData("{\"RetroAchievements\":null}", "$.RetroAchievements")]
    [InlineData("{\"SteamAchievements\":null}", "$.SteamAchievements")]
    [InlineData("{\"Emulators\":null}", "$.Emulators")]
    [InlineData("{\"Emulators\":[null]}", "$.Emulators[0]")]
    [InlineData("{\"Emulators\":[{\"EnvironmentOverrides\":null}]}", "$.Emulators[0].EnvironmentOverrides")]
    [InlineData("{\"Emulators\":[{\"NativeWrappersOverride\":[null]}]}", "$.Emulators[0].NativeWrappersOverride[0]")]
    [InlineData("{\"Scrapers\":[null]}", "$.Scrapers[0]")]
    [InlineData("{\"RunnerVersions\":[null]}", "$.RunnerVersions[0]")]
    public void ValidateSerializedSettings_RejectsNullStructuralMembers(
        string json,
        string expectedPath)
    {
        var exception = Assert.Throws<JsonException>(
            () => SettingsService.ValidateSerializedSettings(json));

        Assert.Contains(expectedPath, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LoadAsync_ThrowsAndBlocksWritesWhenBothFilesAreCorrupt()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        var backupPath = temp.GetPath("app_settings.json.bak");
        File.WriteAllText(temp.GetPath("app_settings.json"), "{ invalid primary");
        File.WriteAllText(backupPath, "{ invalid backup");

        var exception = await Assert.ThrowsAsync<SettingsLoadException>(() => service.LoadAsync());

        Assert.IsType<JsonException>(exception.PrimaryError);
        Assert.IsType<JsonException>(exception.BackupError);
        Assert.True(service.HasLoadFailure);
        Assert.Same(exception, service.LoadFailure);
        Assert.False(File.Exists(temp.GetPath("app_settings.json")));
        Assert.Equal("{ invalid backup", File.ReadAllText(backupPath));

        var saveException = await Assert.ThrowsAsync<SettingsLoadException>(
            () => service.SaveAsync(new AppSettings()));
        Assert.Same(exception, saveException);
        Assert.False(File.Exists(temp.GetPath("app_settings.json")));
        Assert.Equal("{ invalid backup", File.ReadAllText(backupPath));
    }

    [Fact]
    public async Task RestoreJsonAsync_RecoversServiceAfterPersistedSettingsFailedToLoad()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        File.WriteAllText(temp.GetPath("app_settings.json"), "{ invalid primary");
        File.WriteAllText(temp.GetPath("app_settings.json.bak"), "{ invalid backup");

        await Assert.ThrowsAsync<SettingsLoadException>(() => service.LoadAsync());

        var restoredJson = service.Serialize(new AppSettings { ItemWidth = 234 });
        await service.RestoreJsonAsync(restoredJson);
        var restored = await service.LoadAsync();

        Assert.False(service.HasLoadFailure);
        Assert.Equal(234, restored.ItemWidth);
    }

    [Fact]
    public async Task LoadAsync_ThrowsAndBlocksWritesWhenPrimaryPathCannotBeReadAsAFile()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        var primaryPath = temp.GetPath("app_settings.json");
        Directory.CreateDirectory(primaryPath);

        var exception = await Assert.ThrowsAsync<SettingsLoadException>(() => service.LoadAsync());

        Assert.NotNull(exception.PrimaryError);
        Assert.True(service.HasLoadFailure);
        await Assert.ThrowsAsync<SettingsLoadException>(() => service.SaveJsonAsync("{}"));
        Assert.True(Directory.Exists(primaryPath));
    }

    [Fact]
    public async Task LoadAsync_ThrowsWhenOnlyPersistedBackupIsCorrupt()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        var backupPath = temp.GetPath("app_settings.json.bak");
        File.WriteAllText(backupPath, "{ invalid backup");

        var exception = await Assert.ThrowsAsync<SettingsLoadException>(() => service.LoadAsync());

        Assert.Null(exception.PrimaryError);
        Assert.IsType<JsonException>(exception.BackupError);
        Assert.True(service.HasLoadFailure);
        Assert.False(File.Exists(temp.GetPath("app_settings.json")));
        Assert.Equal("{ invalid backup", File.ReadAllText(backupPath));
    }

    [Fact]
    public async Task LoadAsync_RemainsFailedAfterOnlyCorruptPrimaryWasQuarantined()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseDataRoot(temp.RootPath);
        var service = new SettingsService();
        File.WriteAllText(temp.GetPath("app_settings.json"), "{ invalid primary");

        var firstException = await Assert.ThrowsAsync<SettingsLoadException>(() => service.LoadAsync());
        var secondException = await Assert.ThrowsAsync<SettingsLoadException>(() => service.LoadAsync());

        Assert.Same(firstException, secondException);
        Assert.False(File.Exists(temp.GetPath("app_settings.json")));
        Assert.False(File.Exists(temp.GetPath("app_settings.json.bak")));

        var restarted = new SettingsService();
        await Assert.ThrowsAsync<SettingsLoadException>(() => restarted.LoadAsync());
        await Assert.ThrowsAsync<SettingsLoadException>(() => restarted.SaveJsonAsync("{}"));
        await Assert.ThrowsAsync<SettingsLoadException>(() =>
            restarted.UpdateStoredSettingsAsync(settings => settings.ItemWidth = 250, () => Task.CompletedTask));
        Assert.False(File.Exists(temp.GetPath("app_settings.json")));
        await restarted.RestoreJsonAsync("{\"ItemWidth\":234}");
        Assert.Equal(234, (await new SettingsService().LoadAsync()).ItemWidth);
        Assert.Single(Directory.EnumerateFiles(temp.RootPath, "app_settings.json.corrupt_*"));
    }

    private static EnvironmentVariableScope UseDataRoot(string rootPath)
        => new(
            ("APPIMAGE", Path.Combine(rootPath, "Retromind.AppImage")),
            ("APPDIR", null));
}
