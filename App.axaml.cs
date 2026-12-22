using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Achievements;
using Retromind.Services.GameIdentification;
using Retromind.Services.Downloads;
using Retromind.Services.RetroAchievements;
using Retromind.Services.Scrapers;
using Retromind.Services.SteamAchievements;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Abstractions;
using Retromind.Services.Stores.Epic;
using Retromind.Services.Stores.Epic.Legendary;
using Retromind.Services.Stores.Itch;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Gog.Achievements;
using Retromind.Services.Stores.Gog.Auth;
using Retromind.Services.Stores.Gog.Comet;
using Retromind.Services.Stores.Gog.Playtime;
using Retromind.Services.Stores.Security;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind;

public partial class App : Application
{
    /// <summary>
    /// Provides static access to the current App instance.
    /// </summary>
    public new static App? Current => Application.Current as App;

    /// <summary>
    /// Gets the <see cref="IServiceProvider"/> instance to resolve application services.
    /// </summary>
    public IServiceProvider? Services { get; private set; }

    internal (SettingsService Service, AppSettings? Settings)? StartupSettings { get; set; }
    
    /// <summary>
    /// Global flag indicating if the application should run in BigMode (UI optimized for controllers/TV).
    /// </summary>
    public bool IsBigModeOnly { get; set; } = false;

    /// <summary>
    /// Gets whether the native Wayland backend was requested at startup.
    /// </summary>
    public bool IsWaylandRequested { get; set; }
    
    public override void Initialize()
    {
        // For testing specific cultures, uncomment the following:
        //System.Threading.Thread.CurrentThread.CurrentUICulture = new System.Globalization.CultureInfo("en-US");
        AvaloniaXamlLoader.Load(this);
        AttachGlobalExceptionHandlers();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        try
        {
            if (StartupSettings is not { } startup)
            {
                // The designer does not own the portable data directory.
                base.OnFrameworkInitializationCompleted();
                return;
            }

            var (settingsService, settings) = startup;
            if (settings == null)
            {
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime recoveryDesktop)
                    recoveryDesktop.MainWindow = CreateSettingsRecoveryWindow(settingsService);
                base.OnFrameworkInitializationCompleted();
                return;
            }

            AppPaths.EnsurePortableThemes();

            // Now build the final container exactly once (single Settings instance for the whole app).
            var services = new ServiceCollection();
            services.AddSingleton(settings);
            services.AddSingleton(settingsService);
            ConfigureServices(services);

            Services = services.BuildServiceProvider();

            if (settings.EnableGogGalaxyIntegration)
            {
                Services
                    .GetRequiredService<IGogPlaytimeSyncService>()
                    .RequestPendingSync();
            }

            if (!settingsService.HasLoadFailure)
            {
                try
                {
                    var scraperCredentialService = Services.GetRequiredService<ScraperCredentialService>();
                    Task.Run(() => scraperCredentialService.InitializeAsync(settings, settingsService))
                        .GetAwaiter()
                        .GetResult();
                }
                catch (Exception ex)
                {
                    // Startup must remain possible when the desktop keyring is locked or
                    // unavailable. Unmigrated legacy values stay in the settings files.
                    Debug.WriteLine($"[App] Scraper credential initialization failed: {ex.Message}");
                }
            }

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var mainViewModel = Services.GetRequiredService<MainWindowViewModel>();

                // Check CLI arguments for BigMode override
                if (desktop.Args is { Length: > 0 } && desktop.Args.Any(a => a == "--bigmode"))
                {
                    IsBigModeOnly = true;
                    Debug.WriteLine("[App] CLI: --bigmode detected.");
                }

                var mainWindow = new MainWindow
                {
                    DataContext = mainViewModel
                };
                desktop.MainWindow = mainWindow;

                // Fire-and-forget data loading to keep the UI responsive
                var dataLoadingTask = mainViewModel.LoadData();

                if (IsBigModeOnly)
                {
                    mainWindow.Loaded += async (_, _) =>
                    {
                        await dataLoadingTask;
                        await mainViewModel.CreateStartupMetadataBackupIfEnabledAsync();

                        if (mainViewModel.EnterBigModeCommand.CanExecute(null))
                        {
                            mainViewModel.EnterBigModeCommand.Execute(null);
                        }
                        else
                        {
                            mainWindow.ShowDesktopAfterBigModeStartupFailure();
                        }
                    };
                }
                else
                {
                    mainWindow.Loaded += async (_, _) =>
                    {
                        await dataLoadingTask;
                        await mainViewModel.CreateStartupMetadataBackupIfEnabledAsync();
                        mainWindow.FocusSelectedMediaArea();
                    };
                }

                // Ensure resources (like music playback) are cleaned up on exit
                desktop.Exit += (_, _) => { mainViewModel.Cleanup(); };
            }
        }
        catch (Exception ex)
        {
            // Catch critical startup errors that might otherwise be swallowed by the framework
            Debug.WriteLine($"[App] CRITICAL STARTUP ERROR: {ex}");
            throw;
        }
        
        base.OnFrameworkInitializationCompleted();
    }

    private static MetadataBackupView CreateSettingsRecoveryWindow(SettingsService settingsService)
    {
        var backups = new MetadataBackupService();
        var library = new MediaDataService();
        var tracker = new LibraryChangeTracker(library, (_, _) => { });
        var coordinator = new DesktopMetadataBackupCoordinator(backups, library, settingsService,
            tracker, new AppSettings(), () => [], () => true, () => { });
        var viewModel = new MetadataBackupViewModel(backups, null, coordinator.RestoreAsync, false)
        {
            CombinedRestore = coordinator.RestoreCombinedAsync,
            DefaultRestoreAreas = MetadataRestoreAreas.Library | MetadataRestoreAreas.Settings,
            StatusText = Strings.ResourceManager.GetString("MetadataBackup.SettingsRecovery", Strings.Culture)
                ?? "Retromind could not load its settings. Restore the library and settings from a metadata backup, then restart."
        };
        viewModel.SelectedRestoreMode = viewModel.RestoreModes.Single(mode =>
            mode.Value == MetadataRestoreMode.LibraryAndSettings);
        return new MetadataBackupView { DataContext = viewModel };
    }

    private static void AttachGlobalExceptionHandlers()
    {
        // 1) UI thread exceptions
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            if (IsRandrKeyOutOfRange(e.Exception))
            {
                LogUnhandled("Handled RandR screens exception (known sporadic X11 bug).", e.Exception);
                e.Handled = true;
                return;
            }

            LogUnhandled("Unhandled UI thread exception.", e.Exception);
        };

        // 2) Non-UI exceptions
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            LogUnhandled("Unhandled AppDomain exception.", e.ExceptionObject as Exception);
        };

        // 3) Background task exceptions
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            if (IsBenignDbusServiceUnknown(e.Exception))
            {
                LogUnhandled("Handled benign DBus ServiceUnknown (non-fatal environment gap).", e.Exception);
            }
            else
            {
                LogUnhandled("Unobserved task exception.", e.Exception);
            }

            // Prevent noisy finalizer-thread rethrow logs for already captured background errors.
            e.SetObserved();
        };
    }

    private static bool IsRandrKeyOutOfRange(Exception? ex)
    {
        if (ex is not ArgumentOutOfRangeException { ParamName: "key" }) return false;
        return ex.StackTrace?.Contains("Randr15ScreensImpl", StringComparison.Ordinal) == true;
    }

    private static bool IsBenignDbusServiceUnknown(Exception? ex)
    {
        if (ex == null)
            return false;

        if (ContainsDbusServiceUnknownMarker(ex))
            return true;

        if (ex is not AggregateException aggregate)
            return false;

        foreach (var inner in aggregate.Flatten().InnerExceptions)
        {
            if (ContainsDbusServiceUnknownMarker(inner))
                return true;
        }

        return false;
    }

    private static bool ContainsDbusServiceUnknownMarker(Exception ex)
    {
        var detail = ex.ToString();
        return detail.Contains("org.freedesktop.DBus.Error.ServiceUnknown", StringComparison.Ordinal) &&
               detail.Contains("The name is not activatable", StringComparison.Ordinal);
    }

    private static void LogUnhandled(string message, Exception? ex)
    {
        var detail = ex?.ToString() ?? "(no exception)";
        Debug.WriteLine($"[Unhandled] {message} {detail}");
        Console.WriteLine($"[Unhandled] {message} {detail}");
    }

    /// <summary>
    /// Configures the application's dependency injection container.
    /// </summary>
    internal static void ConfigureServices(IServiceCollection services)
    {
        // --- Infrastructure ---
        services.AddSingleton<HttpClient>(_ =>
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Retromind/1.0 (Linux Portable Media Manager)");
            return client;
        });

        // --- Path-based Services (AppImage/Portable Support) ---
        var libraryPath = AppPaths.LibraryRoot;
        if (!Directory.Exists(libraryPath))
            Directory.CreateDirectory(libraryPath);

        // --- Core Services ---
        services.AddSingleton<AudioService>();
        services.AddSingleton<SoundEffectService>();
        services.AddSingleton<MediaDataService>();
        services.AddSingleton<MetadataBackupService>();
        services.AddSingleton(provider => new GogArchiveCheckStore(AppPaths.DataRoot, errors: provider.GetRequiredService<IErrorService>()));
        services.AddSingleton(provider => new LibraryHealthService(AppPaths.DataRoot, AppPaths.LibraryRoot,
            provider.GetRequiredService<GogArchiveCheckStore>()));
        services.AddSingleton<IErrorService>(_ => new ErrorService(
            Path.Combine(AppPaths.DataRoot, "Logs", "Exceptions")));
        services.AddSingleton<FileManagementService>(provider => new FileManagementService(
            libraryPath, provider.GetRequiredService<IErrorService>()));
        services.AddSingleton(_ => new LaunchLogService(
            Path.Combine(AppPaths.DataRoot, "Logs", "Launch")));
        services.AddSingleton(provider => new LaunchPlaylistService(
            libraryPath, provider.GetRequiredService<IErrorService>()));
        services.AddSingleton<LaunchEnvironmentService>();
        services.AddSingleton(provider => new ProtonPrefixRelocationService(
            libraryPath,
            provider.GetRequiredService<AppSettings>()));
        services.AddSingleton(provider => new WinePrefixService(
            libraryPath,
            provider.GetRequiredService<AppSettings>()));
        services.AddSingleton<LaunchProcessService>();
        services.AddSingleton<SteamProcessTrackingService>();
        services.AddSingleton<LauncherService>(provider =>
        {
            var settings = provider.GetRequiredService<AppSettings>();
            var launchLogService = provider.GetRequiredService<LaunchLogService>();
            var launchPlaylistService = provider.GetRequiredService<LaunchPlaylistService>();
            var launchEnvironmentService = provider.GetRequiredService<LaunchEnvironmentService>();
            var winePrefixService = provider.GetRequiredService<WinePrefixService>();
            var launchProcessService = provider.GetRequiredService<LaunchProcessService>();
            var protonPrefixRelocationService = provider.GetRequiredService<ProtonPrefixRelocationService>();
            var steamProcessTrackingService = provider.GetRequiredService<SteamProcessTrackingService>();
            var gogCometSessionService = provider.GetRequiredService<IGogCometSessionService>();
            var gogPlaytimeSyncService = provider.GetRequiredService<IGogPlaytimeSyncService>();
            var errorService = provider.GetRequiredService<IErrorService>();
            return new LauncherService(
                libraryPath,
                settings,
                launchLogService,
                launchPlaylistService,
                launchEnvironmentService,
                winePrefixService,
                launchProcessService,
                protonPrefixRelocationService,
                steamProcessTrackingService,
                gogCometSessionService,
                gogPlaytimeSyncService,
                errorService,
                beginItemGameplaySession: provider.GetRequiredService<DownloadManagerService>().BeginGameplaySession);
        });
        services.AddSingleton<ImportService>();
        services.AddSingleton<StoreImportService>();
        services.AddSingleton(_ => new RunnerVersionService(AppPaths.DataRoot));
        services.AddSingleton(provider => new WinetricksService(
            AppPaths.LibraryRoot, provider.GetRequiredService<IErrorService>()));
        
        // --- Store providers ---
        services.AddSingleton<SecretServiceSecretStore>();
        services.AddSingleton<IPersistentSecretStore>(provider =>
            provider.GetRequiredService<SecretServiceSecretStore>());
        services.AddSingleton<ScraperCredentialService>();
        services.AddSingleton<InMemorySecretStore>();
        services.AddSingleton<ISecretStore>(provider =>
        {
            var primary = provider.GetRequiredService<SecretServiceSecretStore>();
            var fallback = provider.GetRequiredService<InMemorySecretStore>();
            return new CompositeSecretStore(primary, fallback, provider.GetRequiredService<IErrorService>());
        });
        services.AddSingleton<GogOAuthClient>();
        services.AddSingleton<GogPkceService>();
        services.AddSingleton<GogAuthService>();
        services.AddSingleton<IGogPlaytimeApiClient>(provider => new GogPlaytimeApiClient(
            provider.GetRequiredService<HttpClient>()));
        services.AddSingleton<IGogPlaytimeSyncService>(provider => new GogPlaytimeSyncService(
            provider.GetRequiredService<GogAuthService>(),
            provider.GetRequiredService<IGogPlaytimeApiClient>(),
            GogPlaytimeSyncService.GetDefaultQueuePath(AppPaths.DataRoot),
            provider.GetRequiredService<IErrorService>()));
        services.AddSingleton<GogAchievementsApiClient>();
        services.AddSingleton<IGogAchievementsProgressService, GogAchievementsProgressService>();
        services.AddSingleton<GogLibraryService>();
        services.AddSingleton(provider =>
        {
            var installer = ActivatorUtilities.CreateInstance<GogInstallService>(provider);
            installer.ArchiveChecks = provider.GetRequiredService<GogArchiveCheckStore>();
            return installer;
        });
        services.AddSingleton(provider => new GogArchiveInventory(provider.GetRequiredService<GogAuthService>(),
            provider.GetRequiredService<GogLibraryService>(), provider.GetRequiredService<GogInstallService>(),
            provider.GetRequiredService<IErrorService>()) { CheckStore = provider.GetRequiredService<GogArchiveCheckStore>() });
        services.AddSingleton<GogLaunchDetectionService>();
        services.AddSingleton<GogInstallerProcessService>();
        services.AddSingleton(provider => new GogInstallerExecutionService(
            provider.GetRequiredService<GogInstallerProcessService>(),
            AppPaths.LibraryRoot));
        services.AddSingleton<GogInstallerWorkflowService>();
        services.AddSingleton<GogQueuedDownloadService>();
        services.AddSingleton<DownloadManagerService>();
        RegisterGogCometServices(services, AppPaths.DataRoot);
        services.AddSingleton<GogProvider>();
        services.AddSingleton<IStoreProvider>(provider => provider.GetRequiredService<GogProvider>());
        services.AddSingleton<StoreProviderRegistry>();
        services.AddSingleton(_ => new LegendaryExecutableResolver(AppPaths.DataRoot));
        services.AddSingleton<ILegendaryCliProcessRunner>(provider => new LegendaryCliProcessRunner(
            provider.GetRequiredService<LegendaryExecutableResolver>(),
            LegendaryCliProcessRunner.GetDefaultConfigDirectory(AppPaths.DataRoot)));
        services.AddSingleton<LegendaryCliClient>();
        services.AddSingleton<EpicLibraryService>();
        services.AddSingleton(provider => new EpicInstallService(
            provider.GetRequiredService<LegendaryCliClient>(), provider.GetRequiredService<IErrorService>()));
        services.AddSingleton(provider => new EpicLaunchService(
            provider.GetRequiredService<LegendaryCliClient>()));
        services.AddSingleton<EpicProvider>();
        services.AddSingleton<IStoreProvider>(provider => provider.GetRequiredService<EpicProvider>());
        services.AddSingleton(_ => new ItchProvider(
            new ItchHostState(Program.ItchHostStateHome, AppPaths.DataRoot),
            new ItchOAuth(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 64 * 1024
            }, SystemBrowserLauncher.TryOpenQuietlyAsync), ItchButler.StartAsync));
        services.AddSingleton<IStoreProvider>(provider => provider.GetRequiredService<ItchProvider>());

        services.AddSingleton<RetroAchievementsApiClient>();
        services.AddSingleton<RetroAchievementsAccountService>();
        services.AddSingleton<RetroAchievementsCachePathProvider>();
        services.AddSingleton<StoreAchievementCachePathProvider>();
        services.AddSingleton<IStoreAchievementImageCacheService, StoreAchievementImageCacheService>();
        services.AddSingleton<IRetroAchievementsHashService, RetroAchievementsHashService>();
        services.AddSingleton<RetroAchievementsGameCatalogService>();
        services.AddSingleton<IRetroAchievementsGameIdentificationService, RetroAchievementsGameIdentificationService>();
        services.AddSingleton<RetroAchievementsBulkIdentificationService>();
        services.AddSingleton<IRetroAchievementsProgressService, RetroAchievementsProgressService>();
        services.AddSingleton<IRetroAchievementsBadgeService, RetroAchievementsBadgeService>();
        services.AddSingleton<SteamApiClient>();
        services.AddSingleton<SteamAccountDiscoveryService>();
        services.AddSingleton<SteamAchievementsAccountService>();
        services.AddSingleton<ISteamAchievementsProgressService, SteamAchievementsProgressService>();
        services.AddSingleton<IGameFileFingerprintService, GameFileFingerprintService>();

        services.AddSingleton<MetadataService>();
        services.AddSingleton<ScrapedAssetImporter>();
        services.AddSingleton<IDocumentService, DocumentService>();

        // --- ViewModels ---
        services.AddSingleton<DesktopSettingsWorkflow>();
        services.AddSingleton<DesktopStoreWorkflowFactory>();
        // MainWindowViewModel is the long-lived app coordinator -> singleton is safer.
        services.AddSingleton<MainWindowViewModel>();
    }

    internal static void RegisterGogCometServices(
        IServiceCollection services,
        string dataRoot)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);

        // These implementation types deliberately keep their constructors internal.
        // Explicit factories avoid the DI container's public-constructor requirement.
        services.AddSingleton(_ => new CometExecutableResolver());
        services.AddSingleton(provider => new GogCometCredentialProvider(
            provider.GetRequiredService<GogAuthService>()));
        services.AddSingleton(provider => new CometProcessRunner(
            provider.GetRequiredService<CometExecutableResolver>(),
            CometProcessRunner.GetDefaultDataDirectory(dataRoot)));
        services.AddSingleton<IGogCometSessionService>(provider => new GogCometSessionService(
            provider.GetRequiredService<CometExecutableResolver>(),
            provider.GetRequiredService<GogCometCredentialProvider>(),
            provider.GetRequiredService<CometProcessRunner>()));
    }
}
