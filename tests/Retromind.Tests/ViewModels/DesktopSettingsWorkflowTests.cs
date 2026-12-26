using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Achievements;
using Retromind.Services.RetroAchievements;
using Retromind.Services.SteamAchievements;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using ControllableSecretStore = Retromind.Tests.Services.Stores.Security.SecretStoreSafetyTests.ControllableSecretStore;

namespace Retromind.Tests.ViewModels;

public sealed class DesktopSettingsWorkflowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShelfDraftUsesSettingsWriteEvenWhenTheLibraryWasNotSaved(bool settingsWriteSucceeds)
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        using var http = new HttpClient(new UnusedHandler());
        using var runners = new RunnerVersionService(temp.RootPath);
        var old = new ShelfSettings { Board = new("oak") };
        var settings = new AppSettings { Shelf = old };
        var service = new SettingsService();
        await service.SaveAsync(settings);
        var workflow = CreateShelfWorkflow(settings, service, http, runners);

        using (var cancelled = await workflow.CreateViewModelAsync([], null, null))
        {
            var change = cancelled.CreateShelfSystemEditor();
            change.SearchText = "sega.dreamcast";
            change.Selected!.ChooseColor("#823953");
            cancelled.ApplyShelfSystemEditor(change);
            Assert.Equal("#823953", cancelled.CreateShelfSystemEditor().BuildOverrides()["sega.dreamcast"].PlasticColor);
            cancelled.ShelfAutomaticGamePackaging = false;
            using var png = Retromind.Tests.Services.ShelfTextureStoreTests.Png();
            await cancelled.AddShelfTextureAsync(png, "Draft.png", CancellationToken.None);
            var draftCopy = Assert.IsType<string>(ShelfTextureStore.Resolve(Assert.Single(cancelled.ShelfTextures).Path));
            Assert.True(File.Exists(draftCopy));
            cancelled.Dispose();
            Assert.False(File.Exists(draftCopy));
        }

        using var editor = await workflow.CreateViewModelAsync([], null, null);
        Assert.True(editor.ShelfAutomaticGamePackaging);
        Assert.Empty(editor.CreateShelfSystemEditor().BuildOverrides());
        var discarded = editor.CreateShelfSystemEditor();
        discarded.SearchText = "nintendo.game-boy";
        discarded.Selected!.ChooseColor("#123456");
        Assert.Empty(editor.CreateShelfSystemEditor().BuildOverrides());
        var systems = editor.CreateShelfSystemEditor();
        systems.SearchText = "sega.dreamcast";
        systems.Selected!.ChooseColor("#6C8CE3");
        editor.ApplyShelfSystemEditor(systems);
        systems.ResetAll();
        editor.ShelfAutomaticGamePackaging = false;
        editor.ShelfAutomaticGamePackaging = true;
        Assert.Equal("#6C8CE3", editor.CreateShelfSystemEditor().BuildOverrides()["sega.dreamcast"].PlasticColor);
        editor.ShelfAutomaticGamePackaging = false;
        using var texture = Retromind.Tests.Services.ShelfTextureStoreTests.Png();
        await editor.AddShelfTextureAsync(texture, "Selected.png", CancellationToken.None);
        editor.SelectedShelfMotion = editor.ShelfMotionChoices.Single(choice => choice.Id == "off");
        var selected = Assert.Single(editor.ShelfTextures);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.True(editor.IsSaved);
        Assert.Same(old, settings.Shelf);
        editor.Dispose(); // The real window closes before the persistence workflow.

        var notified = false;
        if (!settingsWriteSucceeds)
            Directory.CreateDirectory(temp.GetPath("app_settings.json.tmp"));
        await workflow.CompleteAsync(editor, false, false, () => { }, async () =>
        {
            Assert.Equal(selected.Path, settings.Shelf?.Board?.Texture);
            Assert.Equal("#6C8CE3", settings.Shelf?.SystemPackaging?["sega.dreamcast"].PlasticColor);
            try
            {
                await service.SaveAsync(settings);
                return (false, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (false, false);
            }
        }, () => { }, _ => Task.CompletedTask, settingsPersisted: () => notified = true);

        Assert.Equal(settingsWriteSucceeds, notified);
        Assert.True(File.Exists(ShelfTextureStore.Resolve(selected.Path)));
        var persisted = (await new SettingsService().LoadAsync()).Shelf;
        if (!settingsWriteSucceeds)
        {
            Assert.Equal(old, settings.Shelf);
            Assert.Equal(old, persisted);
            return;
        }

        Assert.Equal("off", persisted?.Motion);
        Assert.False(persisted?.AutomaticGamePackaging);
        Assert.Equal("#6C8CE3", persisted?.SystemPackaging?["sega.dreamcast"].PlasticColor);
        Assert.Equal(selected.Path, persisted?.Board?.Texture);
        var backup = service.Serialize(settings);
        using var remove = await workflow.CreateViewModelAsync([], null, null);
        remove.SelectedShelfBoard = remove.ShelfBoardChoices.Single(choice => choice.Id == "walnut");
        remove.ManagedShelfTexture = Assert.Single(remove.ShelfTextures);
        remove.RemoveShelfTextureCommand.Execute(null);
        Assert.Empty(remove.ShelfTextures);
        await remove.SaveCommand.ExecuteAsync(null);
        await workflow.CompleteAsync(remove, false, false, () => { },
            async () => { await service.SaveAsync(settings); return (true, true); },
            () => { }, _ => Task.CompletedTask);
        Assert.True(File.Exists(ShelfTextureStore.Resolve(selected.Path)));
        await service.RestoreJsonAsync(backup);
        Assert.Equal(selected.Path, (await new SettingsService().LoadAsync()).Shelf?.Board?.Texture);
        Assert.True(File.Exists(ShelfTextureStore.Resolve(selected.Path)));
    }

    private static DesktopSettingsWorkflow CreateShelfWorkflow(AppSettings settings, SettingsService service,
        HttpClient http, RunnerVersionService runners)
    {
        var secrets = new ControllableSecretStore();
        return new DesktopSettingsWorkflow(settings, service,
            new RetroAchievementsAccountService(new RetroAchievementsApiClient(http), secrets),
            new SteamAchievementsAccountService(new SteamApiClient(http), secrets), new SteamAccountDiscoveryService([]),
            runners, new ScraperCredentialService(secrets), new LibraryHealthService(),
            new RetroAchievementsCachePathProvider(settings), new StoreAchievementCachePathProvider(settings));
    }

    [Fact]
    public async Task F26_RestoredOrIncompleteSettingsCannotReviveItchConsent()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var (store, initial, _) = Retromind.Tests.Services.Stores.Itch.ItchArchiveStoreTests.Configure(temp);
        var authorized = store.AllowFutureCleanup(initial);
        Assert.NotNull(authorized.ConfirmedItchCleanupConsent);
        var service = new SettingsService();
        await service.SaveAsync(new AppSettings { Downloads = authorized });
        Assert.Equal(authorized.ConfirmedItchCleanupConsent, (await service.LoadAsync()).Downloads.ConfirmedItchCleanupConsent);
        await service.RestoreJsonAsync(System.Text.Json.JsonSerializer.Serialize(new AppSettings { Downloads = authorized }));
        Assert.Null((await service.LoadAsync()).Downloads.ConfirmedItchCleanupConsent);
        var incomplete = authorized with { ItchCleanupApproval = authorized.ItchCleanupApproval! with { Inode = 0 } };
        await service.SaveAsync(new AppSettings { Downloads = incomplete });
        Assert.Null((await service.LoadAsync()).Downloads.ConfirmedItchCleanupConsent);
    }

    [Fact]
    public async Task RestoringSettingsClearsTheImportedInstallerCleanupPermission()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var archive = Retromind.Tests.Services.Stores.Gog.GogArchiveManifestTests.Confirm(temp);
        var authorized = Retromind.Services.Stores.Gog.GogArchiveVolume.Validate(archive).AllowFutureCleanup(archive) with
        {
            GogImportedCleanupConsent = Guid.NewGuid()
        };
        var service = new SettingsService();
        await service.RestoreJsonAsync(System.Text.Json.JsonSerializer.Serialize(new AppSettings { Downloads = authorized }));
        var restored = (await service.LoadAsync()).Downloads!;
        Assert.Null(restored.GogImportedCleanupConsent);
        Assert.Null(restored.ConfirmedGogCleanupConsent);
        Assert.Equal(authorized.GogArchiveIdentity, restored.GogArchiveIdentity);
    }

    [Fact]
    public async Task SharedArchiveConfirmationIsExplicitAndFailedSettingsSaveRestoresLiveSelection()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var http = new HttpClient(new UnusedHandler());
        using var runners = new RunnerVersionService(temp.RootPath);
        var settings = new AppSettings();
        var service = new SettingsService();
        var secrets = new ControllableSecretStore();
        var workflow = new DesktopSettingsWorkflow(settings, service,
            new RetroAchievementsAccountService(new RetroAchievementsApiClient(http), secrets),
            new SteamAchievementsAccountService(new SteamApiClient(http), secrets), new SteamAccountDiscoveryService([]),
            runners, new ScraperCredentialService(secrets), new LibraryHealthService(),
            new RetroAchievementsCachePathProvider(settings), new StoreAchievementCachePathProvider(settings));
        using var vm = await workflow.CreateViewModelAsync([], null, null);
        using var stale = await workflow.CreateViewModelAsync([], null, null);
        vm.GameArchiveInput = "Archive Test";
        vm.RefreshArchiveConfiguration();
        vm.ApplyGameArchiveFolderSelection(temp.GetPath("Folder Picker Choice"));
        Assert.Equal(temp.GetPath("Folder Picker Choice"), vm.GameArchiveInput);
        vm.GameArchiveInput = "Archive Test";
        vm.ApplyGameArchiveFolderSelection(null);
        Assert.Equal("Archive Test", vm.GameArchiveInput);
        Assert.False(Directory.Exists(temp.GetPath("Archive Test")));
        await vm.ConfirmArchiveSelectionAsync(_ => Task.FromResult(false));
        Assert.False(Directory.Exists(temp.GetPath("Archive Test")));
        Assert.Null(settings.Downloads.GameArchiveRoot);
        await vm.ConfirmArchiveSelectionAsync(_ => Task.FromResult(true));
        Assert.True(vm.ArchiveRootConfirmed);
        Assert.Null(settings.Downloads.GameArchiveRoot);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Archive Test", settings.Downloads.GameArchiveRoot);
        await stale.SaveCommand.ExecuteAsync(null);
        Assert.False(stale.IsSaved);
        Assert.Equal("Archive Test", settings.Downloads.GameArchiveRoot);
        await workflow.CompleteAsync(vm, false, false, () => { }, () => Task.FromResult((false, false)),
            () => throw new InvalidOperationException("Unpersisted archive must not be published to the queue."), _ => Task.CompletedTask,
            settingsPersisted: () => throw new InvalidOperationException("Unpersisted archive must not be shown."));
        Assert.Null(settings.Downloads.GameArchiveRoot);
        Assert.True(Directory.Exists(temp.GetPath("Archive Test/GOG")));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task CompleteAsync_UsesActualSettingsWriteAndRespectsRestore(bool settingsSaved, bool requiresRestart)
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var httpClient = new HttpClient(new UnusedHandler());
        using var runnerService = new RunnerVersionService(temp.RootPath);
        var settings = new AppSettings
        {
            UsePortableHomeInAppImage = false,
            Downloads = Retromind.Tests.Services.Stores.Gog.GogArchiveManifestTests.Confirm(temp),
            RetroAchievements = new RetroAchievementsSettings { Enabled = true, Username = "OldUser" },
            Scrapers = [new ScraperConfig { Id = "profile-1", Type = ScraperType.IGDB, ApiKey = "old-scraper-key" }]
        };
        var settingsService = new SettingsService();
        await settingsService.SaveAsync(settings);
        var secrets = new ControllableSecretStore();
        var account = new RetroAchievementsAccountService(new RetroAchievementsApiClient(httpClient), secrets);
        await account.StoreApiKeyAsync("old-achievement-key");
        var scraperKey = new SecretKey("retromind:scraper", "profile-1:api-key");
        await secrets.SetAsync(scraperKey, "old-scraper-key");
        var retroCachePaths = new RetroAchievementsCachePathProvider(settings);
        var storeCachePaths = new StoreAchievementCachePathProvider(settings);
        var retroCacheFile = temp.CreateFile("Cache/RetroAchievements/catalog.json", "{}");
        var storeCacheFile = temp.CreateFile("Cache/StoreAchievements/Steam/Progress/progress.json", "{}");
        var workflow = new DesktopSettingsWorkflow(
            settings, settingsService, account, new SteamAchievementsAccountService(new SteamApiClient(httpClient), secrets),
            new SteamAccountDiscoveryService([]), runnerService, new ScraperCredentialService(secrets),
            new LibraryHealthService(), retroCachePaths, storeCachePaths);
        using var viewModel = await workflow.CreateViewModelAsync([], gamepadService: null, initialTabIndex: 2);
        Assert.Equal(2, viewModel.SelectedSettingsTabIndex);
        Assert.Equal(6, viewModel.GogUpdateIntervalOptions.Length);
        Assert.Equal(3, viewModel.GogUpdateIntervalIndex);
        viewModel.GogUpdateIntervalIndex = 5;
        viewModel.GogUpdateIntervalIndex = -1;
        Assert.Equal(5, viewModel.GogUpdateIntervalIndex);
        Assert.True(viewModel.HasStoredRetroAchievementsApiKey);
        viewModel.RetroAchievementsApiKey = "new-achievement-key";
        Assert.Single(viewModel.Scrapers).ApiKey = "new-scraper-key";
        viewModel.UsePortableHomeInAppImage = true;
        var prompts = 0;
        Assert.False(viewModel.AutomaticGogCleanupEnabled);
        Assert.False(viewModel.ImportedGogCleanupEnabled);
        await viewModel.ConfirmImportedCleanupAsync(() => { prompts++; return Task.FromResult(true); });
        Assert.Equal(0, prompts);
        await viewModel.ConfirmAutomaticCleanupAsync(() => { prompts++; return Task.FromResult(false); });
        Assert.False(viewModel.AutomaticGogCleanupEnabled);
        await viewModel.ConfirmAutomaticCleanupAsync(() => { prompts++; return Task.FromResult(true); });
        await viewModel.ConfirmAutomaticCleanupAsync(() => { prompts++; return Task.FromResult(false); });
        Assert.Equal(2, prompts);
        Assert.True(viewModel.AutomaticGogCleanupEnabled);
        await viewModel.ConfirmImportedCleanupAsync(() => Task.FromResult(false));
        Assert.False(viewModel.ImportedGogCleanupEnabled);
        await viewModel.ConfirmImportedCleanupAsync(() => Task.FromResult(true));
        Assert.True(viewModel.ImportedGogCleanupEnabled);
        Assert.Null(settings.Downloads!.GogImportedCleanupConsent);
        viewModel.DisableImportedGogCleanup();
        Assert.True(viewModel.AutomaticGogCleanupEnabled);
        Assert.False(viewModel.ImportedGogCleanupEnabled);
        await viewModel.ConfirmImportedCleanupAsync(() => Task.FromResult(true));
        await viewModel.SaveCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsSaved);
        Assert.NotNull(settings.Downloads!.GogCleanupConsent);

        var operations = new List<string>();
        await workflow.CompleteAsync(
            viewModel, portableHomeWasEnabled: false, requiresRestart,
            markLibraryDirty: () => operations.Add("dirty"),
            saveData: async () =>
            {
                operations.Add("save");
                if (settingsSaved)
                    await settingsService.SaveAsync(settings);
                return (AllSaved: false, SettingsSaved: settingsSaved);
            },
            settingsAccepted: () => operations.Add("accepted"),
            refreshAchievements: forceRefresh =>
            {
                Assert.True(forceRefresh);
                operations.Add("refresh");
                return Task.CompletedTask;
            }, settingsPersisted: () => operations.Add("persisted"));

        if (settingsSaved)
        {
            // Finalized transactions no longer roll back when asked to restore the old secrets.
            Assert.True(await viewModel.RollbackAchievementChangesAsync());
            Assert.True(await viewModel.RollbackScraperCredentialChangesAsync());
        }

        var keepNewSecrets = settingsSaved || requiresRestart;
        Assert.Equal(keepNewSecrets ? "new-achievement-key" : "old-achievement-key", await account.GetApiKeyAsync());
        Assert.Equal(keepNewSecrets ? "new-scraper-key" : "old-scraper-key", await secrets.GetAsync(scraperKey));
        Assert.Equal(keepNewSecrets ? "new-scraper-key" : "old-scraper-key", Assert.Single(settings.Scrapers).ApiKey);
        var persisted = await settingsService.LoadAsync();
        Assert.Equal(settingsSaved, persisted.UsePortableHomeInAppImage);
        Assert.Equal(settingsSaved ? GogUpdateInterval.Days7 : GogUpdateInterval.Hours24, persisted.Downloads.GogUpdateCheckInterval);
        Assert.Equal(settingsSaved ? settings.Downloads.GogCleanupConsent : null, persisted.Downloads!.GogCleanupConsent);
        Assert.NotNull(settings.Downloads.GogImportedCleanupConsent);
        Assert.Equal(settingsSaved ? settings.Downloads.GogImportedCleanupConsent : null, persisted.Downloads.GogImportedCleanupConsent);
        Assert.Equal(!settingsSaved, File.Exists(retroCacheFile));
        Assert.Equal(!settingsSaved, File.Exists(storeCacheFile));
        Assert.True(File.Exists(Path.Combine(retroCachePaths.GetCacheDirectory(), "catalog.json")));
        Assert.True(File.Exists(Path.Combine(storeCachePaths.GetSteamProgressCacheDirectory(), "progress.json")));
        Assert.Equal(requiresRestart ? [] : settingsSaved ? ["accepted", "save", "persisted", "refresh"] : ["accepted", "save"],
            operations);
    }

    private sealed class UnusedHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No HTTP request is expected in this test.");
    }
}
