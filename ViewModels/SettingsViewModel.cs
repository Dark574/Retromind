using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.RetroAchievements;
using Retromind.Services.SteamAchievements;

namespace Retromind.ViewModels;

/// <summary>
/// ViewModel for the application settings dialog
/// Manages emulator profiles and scraper configurations
/// </summary>
public partial class SettingsViewModel : ViewModelBase, IDisposable
{
    private static readonly Uri GitHubDiscussionsUri =
        new("https://github.com/Dark574/Retromind/discussions");
    private static readonly Uri ContactEmailUri =
        new("mailto:retromind.project@proton.me");

    private readonly AppSettings _targetSettings;
    private readonly AppSettings _appSettings;
    private readonly SettingsService _settingsService;
    private readonly RunnerVersionService _runnerVersionService;
    private readonly ScraperCredentialService? _scraperCredentialService;
    private readonly ObservableCollection<MediaNode> _rootNodes;
    private readonly bool _originalIgnoreLeadingArticlesInSort;
    private readonly Dictionary<string, int> _runnerUsageById = new(StringComparer.Ordinal);
    private bool _hasAutoLoadedGeReleases;
    private CancellationTokenSource? _geReleaseDownloadCts;
    private TaskCompletionSource? _geReleaseDownloadCompletion;
    private bool _disposed;

    // Currently selected emulator profile
    [ObservableProperty] 
    [NotifyCanExecuteChangedFor(nameof(RemoveEmulatorCommand))]
    [NotifyCanExecuteChangedFor(nameof(BrowsePathCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyPortableXdgPresetCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyPortableXdgAndHomePresetCommand))]
    private EmulatorConfig? _selectedEmulator;

    // Currently selected scraper config
    [ObservableProperty] 
    [NotifyCanExecuteChangedFor(nameof(RemoveScraperCommand))]
    private ScraperConfig? _selectedScraper;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveSteamLibraryPathCommand))]
    private string? _selectedSteamLibraryPath;

    [ObservableProperty]
    private string _steamLibraryPathInput = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveRunnerVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReplaceRunnerVersionAssignmentsCommand))]
    [NotifyPropertyChangedFor(nameof(IsRunnerReplacementVisible))]
    [NotifyPropertyChangedFor(nameof(RunnerReplacementHint))]
    private RunnerVersionRow? _selectedRunnerVersion;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddRunnerVersionCommand))]
    private string _runnerVersionNameInput = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddRunnerVersionCommand))]
    private string _runnerVersionPathInput = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveRunnerVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReplaceRunnerVersionAssignmentsCommand))]
    private RunnerVersionSelectionOption? _selectedRunnerReplacement;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveRunnerVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReplaceRunnerVersionAssignmentsCommand))]
    private bool _isRemovingRunnerVersion;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveRunnerVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReplaceRunnerVersionAssignmentsCommand))]
    private bool _isReplacingRunnerVersionAssignments;

    [ObservableProperty]
    private string _runnerVersionStatusText = string.Empty;

    [ObservableProperty]
    private bool _isEmulatorCompatibilityExpanded;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadSelectedGeReleaseCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReinstallSelectedGeReleaseCommand))]
    [NotifyPropertyChangedFor(nameof(ShowGeProtonDownloadButton))]
    [NotifyPropertyChangedFor(nameof(ShowGeProtonReinstallButton))]
    private GeProtonReleaseOption? _selectedGeProtonRelease;

    [ObservableProperty]
    private int _selectedSettingsTabIndex;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadSelectedGeReleaseCommand))]
    private bool _isGeReleaseBusy;

    [ObservableProperty]
    private string _geReleaseStatusText = string.Empty;

    [ObservableProperty]
    private string _supportDiagnosticStatusText = string.Empty;

    [ObservableProperty]
    private string _scraperCredentialStatusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGeProtonDownloadButton))]
    [NotifyPropertyChangedFor(nameof(ShowGeProtonReinstallButton))]
    private bool _isGeReleaseDownloadActive;

    [ObservableProperty]
    private bool _isGeReleaseDownloadIndeterminate;

    [ObservableProperty]
    private double _geReleaseDownloadProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmulatorExecutableVersionButtonText))]
    private bool _isCheckingEmulatorExecutableVersion;

    [ObservableProperty]
    private string _emulatorExecutableVersionText = string.Empty;
    
    // Available scraper types for the UI.
    // Keep "None" so new entries can stay intentionally unconfigured.
    // EmuMovies is temporarily disabled until their API is back.
    public ScraperType[] AvailableScraperTypes { get; } = Enum.GetValues<ScraperType>()
        .Where(t => t != ScraperType.EmuMovies)
        .ToArray();

    public EmulatorConfig.XdgOverrideMode[] AvailableEmulatorXdgModes { get; } = Enum.GetValues<EmulatorConfig.XdgOverrideMode>();
    public EmulatorConfig.RunnerIntent[] AvailableEmulatorRunnerTypes { get; } = Enum.GetValues<EmulatorConfig.RunnerIntent>();
    
    // UI Collections
    public ObservableCollection<EmulatorConfig> Emulators { get; } = new();
    public ObservableCollection<ScraperConfig> Scrapers { get; } = new();
    public ObservableCollection<string> SteamLibraryPaths { get; } = new();
    public ObservableCollection<RunnerVersionRow> RunnerVersions { get; } = new();
    public IReadOnlyList<RunnerVersionSelectionOption> SelectedEmulatorRunnerVersionOptions { get; private set; } = [];
    public ObservableCollection<RunnerVersionSelectionOption> RunnerReplacementOptions { get; } = new();
    public ObservableCollection<GeProtonReleaseOption> GeProtonReleases { get; } = new();
    public ObservableCollection<string> AvailableRootBigModeThemes { get; } = new();

    [ObservableProperty]
    private string? _selectedRootBigModeTheme;

    /// <summary>
    /// Controls whether newly selected launch file paths are stored as portable
    /// DataRoot-relative paths or as absolute file system paths
    /// </summary>
    public bool PreferPortableLaunchPaths
    {
        get => _appSettings.PreferPortableLaunchPaths;
        set
        {
            if (_appSettings.PreferPortableLaunchPaths == value)
                return;

            _appSettings.PreferPortableLaunchPaths = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Controls whether the AppImage redirects HOME and XDG_* into a local folder
    /// next to the AppImage for portability. Requires restart to apply.
    /// </summary>
    public bool UsePortableHomeInAppImage
    {
        get => _appSettings.UsePortableHomeInAppImage;
        set
        {
            if (_appSettings.UsePortableHomeInAppImage == value)
                return;

            _appSettings.UsePortableHomeInAppImage = value;
            if (!value)
                _appSettings.ForcePortableHomeInAppImage = false;
            OnPropertyChanged();
        }
    }

    public void SetPortableHomeInAppImageMode(bool enabled, bool force)
    {
        _appSettings.UsePortableHomeInAppImage = enabled;
        _appSettings.ForcePortableHomeInAppImage = enabled && force;
        OnPropertyChanged(nameof(UsePortableHomeInAppImage));
    }
    
    /// <summary>
    /// Controls whether selecting an item in the main media grid should
    /// automatically start playback of its primary music asset (if present)
    /// </summary>
    public bool EnableSelectionMusicPreview
    {
        get => _appSettings.EnableSelectionMusicPreview;
        set
        {
            if (_appSettings.EnableSelectionMusicPreview == value)
                return;

            _appSettings.EnableSelectionMusicPreview = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Controls whether leading articles should be ignored in Title and SortTitle values.
    /// </summary>
    public bool IgnoreLeadingArticlesInSort
    {
        get => _appSettings.IgnoreLeadingArticlesInSort;
        set
        {
            if (_appSettings.IgnoreLeadingArticlesInSort == value)
                return;

            _appSettings.IgnoreLeadingArticlesInSort = value;
            MediaSortHelper.SetIgnoreLeadingArticlesInTitleSort(value);
            OnPropertyChanged();
            RequestSortPreviewRefresh?.Invoke();
        }
    }

    public bool ShowStoreBadges
    {
        get => _appSettings.ShowStoreBadges;
        set
        {
            if (_appSettings.ShowStoreBadges == value)
                return;

            _appSettings.ShowStoreBadges = value;
            OnPropertyChanged();
        }
    }

    public bool EnableGogGalaxyIntegration
    {
        get => _appSettings.EnableGogGalaxyIntegration;
        set
        {
            if (_appSettings.EnableGogGalaxyIntegration == value)
                return;

            _appSettings.EnableGogGalaxyIntegration = value;
            OnPropertyChanged();
        }
    }

    public bool EnableBigModeHomeScreen
    {
        get => _appSettings.EnableBigModeHomeScreen;
        set
        {
            if (_appSettings.EnableBigModeHomeScreen == value)
                return;

            _appSettings.EnableBigModeHomeScreen = value;
            OnPropertyChanged();
        }
    }

    public bool RestoreBigModeNavigationOnStartup
    {
        get => _appSettings.RestoreBigModeNavigationOnStartup;
        set
        {
            if (_appSettings.RestoreBigModeNavigationOnStartup == value)
                return;

            _appSettings.RestoreBigModeNavigationOnStartup = value;
            OnPropertyChanged();
        }
    }

    private ScraperImportSettings ScraperImportSettings
    {
        get
        {
            _appSettings.ScraperImport ??= new ScraperImportSettings();
            return _appSettings.ScraperImport;
        }
    }

    public sealed record ScraperExistingDataModeOption(ScraperExistingDataMode Value, string Name);
    public sealed record ScraperArtworkModeOption(bool AppendExisting, string Name);

    public IReadOnlyList<ScraperExistingDataModeOption> AvailableScraperExistingDataModes { get; } =
    [
        new(
            ScraperExistingDataMode.OnlyMissing,
            T("Settings_ScraperMetadataModeOnlyMissing", "Fill empty fields only")),
        new(
            ScraperExistingDataMode.OverwriteAlways,
            T("Settings_ScraperMetadataModeOverwrite", "Replace existing values")),
        new(
            ScraperExistingDataMode.AskOnConflict,
            T("Settings_ScraperMetadataModeManual", "Choose manually"))
    ];

    public IReadOnlyList<ScraperArtworkModeOption> AvailableScraperArtworkModes { get; } =
    [
        new(
            false,
            T("Settings_ScraperArtworkModeOnlyMissing", "Add missing artwork types only")),
        new(
            true,
            T("Settings_ScraperArtworkModeAppend", "Add further variants"))
    ];

    public ScraperExistingDataMode ScraperExistingDataMode
    {
        get => ScraperImportSettings.ExistingDataMode;
        set
        {
            if (ScraperImportSettings.ExistingDataMode == value)
                return;

            ScraperImportSettings.ExistingDataMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ScraperExistingDataModeHint));
        }
    }

    // Metadata switches
    public bool ScraperImportDescription
    {
        get => ScraperImportSettings.ImportDescription;
        set { if (ScraperImportSettings.ImportDescription != value) { ScraperImportSettings.ImportDescription = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportReleaseDate
    {
        get => ScraperImportSettings.ImportReleaseDate;
        set { if (ScraperImportSettings.ImportReleaseDate != value) { ScraperImportSettings.ImportReleaseDate = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportRating
    {
        get => ScraperImportSettings.ImportRating;
        set { if (ScraperImportSettings.ImportRating != value) { ScraperImportSettings.ImportRating = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportDeveloper
    {
        get => ScraperImportSettings.ImportDeveloper;
        set { if (ScraperImportSettings.ImportDeveloper != value) { ScraperImportSettings.ImportDeveloper = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportGenre
    {
        get => ScraperImportSettings.ImportGenre;
        set { if (ScraperImportSettings.ImportGenre != value) { ScraperImportSettings.ImportGenre = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportPlatform
    {
        get => ScraperImportSettings.ImportPlatform;
        set { if (ScraperImportSettings.ImportPlatform != value) { ScraperImportSettings.ImportPlatform = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportPublisher
    {
        get => ScraperImportSettings.ImportPublisher;
        set { if (ScraperImportSettings.ImportPublisher != value) { ScraperImportSettings.ImportPublisher = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportSeries
    {
        get => ScraperImportSettings.ImportSeries;
        set { if (ScraperImportSettings.ImportSeries != value) { ScraperImportSettings.ImportSeries = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportReleaseType
    {
        get => ScraperImportSettings.ImportReleaseType;
        set { if (ScraperImportSettings.ImportReleaseType != value) { ScraperImportSettings.ImportReleaseType = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportSortTitle
    {
        get => ScraperImportSettings.ImportSortTitle;
        set { if (ScraperImportSettings.ImportSortTitle != value) { ScraperImportSettings.ImportSortTitle = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportPlayMode
    {
        get => ScraperImportSettings.ImportPlayMode;
        set { if (ScraperImportSettings.ImportPlayMode != value) { ScraperImportSettings.ImportPlayMode = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportMaxPlayers
    {
        get => ScraperImportSettings.ImportMaxPlayers;
        set { if (ScraperImportSettings.ImportMaxPlayers != value) { ScraperImportSettings.ImportMaxPlayers = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportSource
    {
        get => ScraperImportSettings.ImportSource;
        set { if (ScraperImportSettings.ImportSource != value) { ScraperImportSettings.ImportSource = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportCustomFields
    {
        get => ScraperImportSettings.ImportCustomFields;
        set { if (ScraperImportSettings.ImportCustomFields != value) { ScraperImportSettings.ImportCustomFields = value; OnPropertyChanged(); } }
    }

    // Asset switches
    public bool ScraperImportCover
    {
        get => ScraperImportSettings.ImportCover;
        set { if (ScraperImportSettings.ImportCover != value) { ScraperImportSettings.ImportCover = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportBox3D
    {
        get => ScraperImportSettings.ImportBox3D;
        set { if (ScraperImportSettings.ImportBox3D != value) { ScraperImportSettings.ImportBox3D = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportCoverSpine
    {
        get => ScraperImportSettings.ImportCoverSpine;
        set { if (ScraperImportSettings.ImportCoverSpine != value) { ScraperImportSettings.ImportCoverSpine = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportCoverBack
    {
        get => ScraperImportSettings.ImportCoverBack;
        set { if (ScraperImportSettings.ImportCoverBack != value) { ScraperImportSettings.ImportCoverBack = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportWallpaper
    {
        get => ScraperImportSettings.ImportWallpaper;
        set { if (ScraperImportSettings.ImportWallpaper != value) { ScraperImportSettings.ImportWallpaper = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportScreenshot
    {
        get => ScraperImportSettings.ImportScreenshot;
        set { if (ScraperImportSettings.ImportScreenshot != value) { ScraperImportSettings.ImportScreenshot = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportLogo
    {
        get => ScraperImportSettings.ImportLogo;
        set { if (ScraperImportSettings.ImportLogo != value) { ScraperImportSettings.ImportLogo = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportVideo
    {
        get => ScraperImportSettings.ImportVideo;
        set { if (ScraperImportSettings.ImportVideo != value) { ScraperImportSettings.ImportVideo = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportMarquee
    {
        get => ScraperImportSettings.ImportMarquee;
        set { if (ScraperImportSettings.ImportMarquee != value) { ScraperImportSettings.ImportMarquee = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportBezel
    {
        get => ScraperImportSettings.ImportBezel;
        set { if (ScraperImportSettings.ImportBezel != value) { ScraperImportSettings.ImportBezel = value; OnPropertyChanged(); } }
    }
    public bool ScraperImportControlPanel
    {
        get => ScraperImportSettings.ImportControlPanel;
        set { if (ScraperImportSettings.ImportControlPanel != value) { ScraperImportSettings.ImportControlPanel = value; OnPropertyChanged(); } }
    }
    public string ScraperManualsText =>
        T("Settings_ScraperManuals", "Manuals (PDF; all available variants)");
    public bool ScraperImportManuals
    {
        get => ScraperImportSettings.ImportManuals;
        set { if (ScraperImportSettings.ImportManuals != value) { ScraperImportSettings.ImportManuals = value; OnPropertyChanged(); } }
    }
    public bool ScraperAppendAssetsDuringBulkScrape
    {
        get => ScraperImportSettings.AppendAssetsDuringBulkScrape;
        set
        {
            if (ScraperImportSettings.AppendAssetsDuringBulkScrape != value)
            {
                ScraperImportSettings.AppendAssetsDuringBulkScrape = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ScraperArtworkModeHint));
            }
        }
    }

    public string ScraperImportSectionTitle => T("Settings_SectionScraperImport", "Scraper import");
    public string SortingSectionTitle => T("Settings_SectionSorting", "Sorting");
    public string AppearanceSectionTitle => T("Settings_SectionAppearance", "Appearance");
    public string ShowStoreBadgesText => T("Settings_ShowStoreBadges", "Show store labels on game covers");
    public string ShowStoreBadgesHint => T(
        "Settings_ShowStoreBadges_Hint",
        "Shows GOG, Steam, and Epic labels on recognized store games.");
    public string RootBigModeThemeText => T(
        "Settings_RootBigModeTheme",
        "BigMode theme for the main level");
    public string RootBigModeThemeHint => T(
        "Settings_RootBigModeTheme_Hint",
        "Controls the top-level category view only. Main categories keep their own themes.");
    public string EnableBigModeHomeScreenText => T(
        "Settings_EnableBigModeHomeScreen",
        "Use the BigMode Home screen");
    public string EnableBigModeHomeScreenHint => T(
        "Settings_EnableBigModeHomeScreen_Hint",
        "Enables the configured Home action. With position restoration enabled, Home also opens on direct BigMode startup or when no media is selected on the desktop.");
    public string RestoreBigModeNavigationOnStartupText => T(
        "Settings_RestoreBigModeNavigationOnStartup", "Restore last navigation position on startup");
    public string RestoreBigModeNavigationOnStartupHint => T(
        "Settings_RestoreBigModeNavigationOnStartup_Hint",
        "Turn this off to start at the top level of the library. You can still open Home with the configured Home action.");
    public string IgnoreLeadingArticlesInSortText =>
        T("Settings_IgnoreLeadingArticlesInSort", "Ignore leading articles in title sorting");
    public string IgnoreLeadingArticlesInSortHint =>
        T("Settings_IgnoreLeadingArticlesInSort_Hint", "Applies to both Title and Sort Title.");
    public string ScraperImportHint => T(
        "Settings_ScraperImportHint",
        "Choose which data is copied from scraper results. Not every provider supplies every field.");
    public string ScraperExistingDataModeText => T(
        "Settings_ScraperExistingDataMode",
        "Default for existing metadata");
    public string ScraperExistingDataModeHint => ScraperExistingDataMode switch
    {
        ScraperExistingDataMode.OverwriteAlways => T(
            "Settings_ScraperMetadataModeOverwriteHint",
            "Manual scrape preselects changed values. Bulk scrape replaces existing values."),
        ScraperExistingDataMode.AskOnConflict => T(
            "Settings_ScraperMetadataModeManualHint",
            "Manual scrape lets you select each change. Bulk scrape retains existing values."),
        _ => T(
            "Settings_ScraperMetadataModeOnlyMissingHint",
            "Missing values are preselected. Existing values remain unchanged.")
    };
    public string ScraperArtworkModeText => T(
        "Settings_ScraperArtworkMode",
        "Default for existing media");
    public string ScraperArtworkModeHint => ScraperAppendAssetsDuringBulkScrape
        ? T(
            "Settings_ScraperArtworkModeAppendHint",
            "New media is added as variants. Existing media remains unchanged.")
        : T(
            "Settings_ScraperArtworkModeOnlyMissingHint",
            "Media is imported only when that media type is still missing.");
    public string ScraperMetadataFieldsText => T("Settings_ScraperMetadataFields", "Metadata to copy");
    public string ScraperAssetFieldsText => T("Settings_ScraperAssetFields", "Media to add");
    public string ScraperProvidersTabText => T("Settings_ScraperProvidersTab", "Providers");
    public string ScraperImportTabText => T("Settings_ScraperImportTab", "Import");

    public string ParentalSectionTitle => T("Settings_SectionParental", "Parental control");
    public string ChangeParentalPasswordText => T("Settings_ChangeParentalPassword", "Change parental password");
    public string SettingsTabGeneralTitle => T("Settings_TabGeneral", "General");
    public string SettingsTabEmulatorsTitle => T("Settings_TabEmulators", "Emulators");
    public string SettingsTabMetadataTitle => T("Settings_TabMetadataAndScrapers", "Metadata");
    public string SettingsTabLaunchCompatibilityTitle => T("Settings_TabLaunchCompatibility", "Launch");
    public ItchIntegrationViewModel? ItchIntegration { get; internal set; }

    public string SettingsTabIntegrationsTitle => T("Settings_TabIntegrations", "Integrations");
    public string GogGalaxyTabTitle => T("Settings.GogGalaxy.TabTitle", "GOG Galaxy");
    public string GogGalaxySectionTitle => T(
        "Settings.GogGalaxy.SectionTitle",
        "GOG Galaxy services (experimental)");
    public string GogGalaxyEnableText => T(
        "Settings.GogGalaxy.Enable",
        "Enable GOG Galaxy services for linked games");
    public string GogGalaxyHint => T(
        "Settings.GogGalaxy.Hint",
        "Displays GOG achievement progress, synchronizes completed playtime sessions, and starts Retromind's bundled Comet service while an eligible game runs. Comet can synchronize achievements when the game and runtime are compatible. Native Linux, Wine, Proton and UMU support varies by title.");
    public string SettingsTabBackupsTitle => T("Settings_TabBackups", "Data");
    public string SettingsTabHelpTitle => T("Settings_TabHelp", "Help");
    public string GettingStartedTitle => T("GettingStarted.Title", "Welcome to Retromind");
    public string GettingStartedIntro => T(
        "GettingStarted.Intro",
        "Set up your library. You can group games, movies, books and other media in your own categories.");
    public string GettingStartedCategoryTitle => T("GettingStarted.Category.Title", "Create your first category");
    public string GettingStartedCategoryDescription => T(
        "GettingStarted.Category.Description",
        "Start with a category such as Games, Movies or Books. You can add more categories later.");
    public string GettingStartedCategoryDetails => T(
        "GettingStarted.Category.Details",
        "1. Right-click the empty library tree to create a top-level category.\n2. Right-click a category to create a category inside it.\n3. Drag a category to reorder it or move it under another category.\n\nChild categories and media entries can use their parent category’s game system and default emulator.");
    public string GettingStartedImportTitle => T("GettingStarted.Import.Title", "Add games and other media");
    public string GettingStartedImportDescription => T(
        "GettingStarted.Import.Description",
        "Import a ROM folder or games from Steam, GOG and Epic. Set up the target category first when importing ROMs.");
    public string GettingStartedImportDetails => T(
        "GettingStarted.Import.Details",
        "1. Select the category where you want the new entries to appear.\n2. Before importing a ROM folder (a folder of game files for an emulator), set the game system and default emulator. Right-click the category and choose Settings / Rename... The game system is under General and the emulator is under Launch options. This gives the games the right launch settings. The system also helps with metadata and RetroAchievements.\n3. Right-click the category. Use Import for ROM folders and store games. To add files individually, choose Add Media.");
    public string GettingStartedSettingsTitle => T("GettingStarted.Settings.Title", "Set up emulators and online services");
    public string GettingStartedSettingsDescription => T(
        "GettingStarted.Settings.Description",
        "Set up programs to launch your games and services for game information, artwork or achievements.");
    public string GettingStartedSettingsDetails => T(
        "GettingStarted.Settings.Details",
        "1. Open Emulators to save a launch program and its options.\n2. Under Metadata → Providers, configure services for game information and artwork. Under Import, choose the data and media you want.\n3. Integrations includes RetroAchievements, Steam achievements, additional Steam library locations and the optional GOG integration through Comet on the GOG Galaxy tab.");
    public string GettingStartedRestoreTitle => T("GettingStarted.Restore.Title", "Restore an existing library");
    public string GettingStartedRestoreDescription => T(
        "GettingStarted.Restore.Description",
        "Load your library data from a backup and decide whether to restore the settings as well.");
    public string GettingStartedRestoreDetails => T(
        "GettingStarted.Restore.Details",
        "1. Open Settings → Data → Manage backups... and select an archive.\n2. Choose Library only to keep the current settings, or Library and settings to restore both.\n3. Confirm the restore. Retromind closes and loads the restored data the next time it starts.\n\nBack up the data folder separately to protect games, media, themes, prefixes and portable HOME data.");
    public HelpGuidesViewModel HelpGuides { get; } = new();
    public string HelpContactTitle => T("Help.Contact.Title", "Help and contact");
    public string HelpContactDescription => T(
        "Help.Contact.Description",
        "Use GitHub Discussions for public questions and ideas. Email the Retromind project for private matters.");
    public string OpenGitHubDiscussionsText => T(
        "Help.Contact.GitHubDiscussions",
        "Open GitHub Discussions");
    public string SendContactEmailText => T("Help.Contact.Email", "Write an email");
    public string SupportDiagnosticsTitle => T("Help.Diagnostics.Title", "Support information");
    public string SupportDiagnosticsDescription => T(
        "Help.Diagnostics.Description",
        "Copy information such as the Retromind version and system environment for your support request. Personal paths, account details and library contents are excluded.");
    public string CopySupportDiagnosticsText => T(
        "Help.Diagnostics.Copy",
        "Copy diagnostic information");
    public string RunnerVersionsSectionTitle => T("Settings_SectionRunnerVersions", "Wine/Proton versions");
    public string RunnerVersionNameLabel => T("Settings_RunnerVersionNameLabel", "Name");
    public string RunnerVersionPathLabel => T("Settings_RunnerVersionPathLabel", "Path");
    public string RunnerVersionBrowseTitle => T("Settings_RunnerVersionBrowseTitle", "Select Wine/Proton directory");
    public string RunnerVersionDefaultPathHint => T("Settings_RunnerVersionDefaultPathHint", "Managed downloads are stored under Emulators/ProtonVersions in the portable root.");
    public string RunnerVersionUsageLabel => T("Settings_RunnerVersionUsageLabel", "Games using this version");
    public string RunnerReplacementLabel => T("Settings_RunnerReplacementLabel", "Replace with");
    public string RunnerReplacementHint => IsRunnerReplacementVisible
        ? T("Settings_RunnerReplacementHint", "Choose a same-type replacement. The selected runner remains installed when replacing its uses.")
        : string.Empty;
    public string RunnerReplaceAllUsesText => T("Settings_RunnerReplaceAllUses", "Replace all uses");
    public string GeProtonSectionTitle => T("Settings_GeProtonSectionTitle", "GE-Proton download");
    public string GeProtonSelectionLabel => T("Settings_GeProtonSelectionLabel", "Available releases");
    public string GeProtonRefreshLabel => T("Settings_GeProtonRefreshLabel", "Refresh list");
    public string GeProtonDownloadLabel => T("Settings_GeProtonDownloadLabel", "Download selected");
    public string GeProtonReinstallLabel => T("Settings_GeProtonReinstallLabel", "Reinstall selected");
    public string GeProtonCancelDownloadLabel => T("Settings_GeProtonCancelDownload", "Cancel download");
    public string GeProtonStatusLabel => T("Settings_GeProtonStatusLabel", "Status");
    public bool ShowGeProtonDownloadButton =>
        !IsGeReleaseDownloadActive && SelectedGeProtonRelease is { IsInstalled: false };
    public bool ShowGeProtonReinstallButton =>
        !IsGeReleaseDownloadActive && SelectedGeProtonRelease is { IsInstalled: true };
    public string EmulatorRunnerTypeLabel => T("Settings_EmulatorRunnerTypeLabel", "Start type");
    public bool IsEmulatorRunnerAutomatic => SelectedEmulator?.RunnerType == EmulatorConfig.RunnerIntent.Auto;
    public string EmulatorRunnerVersionLabel => InferEffectiveRunnerIntent(SelectedEmulator) switch
    {
        EmulatorConfig.RunnerIntent.Wine => EmulatorSettingsStrings.DefaultWineVersion,
        EmulatorConfig.RunnerIntent.UmuProton => EmulatorSettingsStrings.DefaultProtonVersion,
        _ => T("Settings_EmulatorRunnerVersionLabel", "Default Wine or Proton version")
    };
    public string EmulatorRunnerDisabledHint => T("Settings_EmulatorRunnerDisabledHint",
        "Enable a separate Windows environment per game to use this profile's default version.");
    public string EmulatorExecutableResolutionText
    {
        get
        {
            var resolution = GetSelectedEmulatorExecutableResolution();
            if (string.IsNullOrWhiteSpace(resolution.LaunchValue))
                return EmulatorSettingsStrings.ProgramEmpty;

            if (!resolution.IsAvailable)
            {
                return string.Format(
                    T("Settings_EmulatorExecutableNotFoundFormat", "Currently resolved: not found ({0})"),
                    resolution.LaunchValue);
            }

            return string.Format(
                T("Settings_EmulatorExecutableResolvedFormat", "Currently resolved: {0}"),
                resolution.ResolvedPath);
        }
    }

    public string EmulatorExecutableResolutionHint
    {
        get
        {
            var resolution = GetSelectedEmulatorExecutableResolution();
            if (string.IsNullOrWhiteSpace(resolution.LaunchValue))
                return string.Empty;

            return resolution.UsesPathLookup
                ? T(
                    "Settings_EmulatorExecutablePathLookupHint",
                    "Resolved through PATH. System updates or PATH changes can select a different executable.")
                : string.Empty;
        }
    }

    public bool IsEmulatorWineVersionCheckVisible
    {
        get
        {
            var resolution = GetSelectedEmulatorExecutableResolution();
            return resolution.IsAvailable &&
                   LaunchExecutablePathHelper.IsWineExecutable(resolution.ResolvedPath);
        }
    }

    public string EmulatorExecutableVersionButtonText => IsCheckingEmulatorExecutableVersion
        ? T("Settings_EmulatorExecutableVersionChecking", "Checking...")
        : T("Settings_EmulatorExecutableVersionCheck", "Check Wine version");

    public bool IsRunnerReplacementVisible => SelectedRunnerVersion?.UsedByGames > 0;
    public bool IsEmulatorRunnerSelectionEnabled => SelectedEmulator?.UsesWinePrefix == true;
    
    /// <summary>
    /// Lightweight UI row for editing a single wrapper (Path + Args) on emulator level
    /// Mirrors <see cref="LaunchWrapper"/> but keeps the model decoupled from live editing
    /// </summary>
    public sealed partial class LaunchWrapperRow : ObservableObject
    {
        [ObservableProperty] private string _path = string.Empty;
        [ObservableProperty] private string _args = string.Empty;

        public LaunchWrapperRow()
        {
        }

        public LaunchWrapperRow(LaunchWrapper wrapper)
        {
            Path = wrapper.Path ?? string.Empty;
            Args = wrapper.Args ?? string.Empty;
        }

        public LaunchWrapper ToModel()
            => new LaunchWrapper
            {
                Path = Path?.Trim() ?? string.Empty,
                Args = string.IsNullOrWhiteSpace(Args) ? null : Args
            };
    }

    /// <summary>
    /// Simple UI row for editing a single environment variable (Key/Value)
    /// on emulator profile level
    /// </summary>
    public sealed partial class EnvVarRow : ObservableObject
    {
        [ObservableProperty] private string _key = string.Empty;
        [ObservableProperty] private string _value = string.Empty;
    }

    public sealed class GeProtonReleaseOption(
        GeProtonRelease release,
        bool isInstalled,
        string displayName)
    {
        public GeProtonRelease Release { get; } = release;
        public bool IsInstalled { get; } = isInstalled;
        public string DisplayName { get; } = displayName;
        public string TagName => Release.TagName;
    }

    public sealed partial class RunnerVersionRow : ObservableObject
    {
        [ObservableProperty] private string _id = Guid.NewGuid().ToString();
        [ObservableProperty] private string _name = string.Empty;
        [ObservableProperty] private RunnerVersionKind _kind = RunnerVersionKind.Proton;
        [ObservableProperty] private RunnerVersionSourceType _sourceType = RunnerVersionSourceType.ExternalPath;
        [ObservableProperty] private string _path = string.Empty;
        [ObservableProperty] private string? _releaseTag;
        [ObservableProperty] private int _usedByGames;

        public string KindDisplay => Kind == RunnerVersionKind.Wine ? "Wine" : "Proton";
        public string SourceDisplay => SourceType == RunnerVersionSourceType.ManagedDownload ? "ManagedDownload" : "ExternalPath";

        public RunnerVersionRow()
        {
        }

        public RunnerVersionRow(RunnerVersionConfig model)
        {
            Id = model.Id;
            Name = model.Name ?? string.Empty;
            Kind = model.Kind;
            SourceType = model.SourceType;
            Path = model.Path ?? string.Empty;
            ReleaseTag = model.ReleaseTag;
        }

        public RunnerVersionConfig ToModel()
            => new()
            {
                Id = Id,
                Name = Name?.Trim() ?? string.Empty,
                Kind = Kind,
                SourceType = SourceType,
                Path = Path?.Trim() ?? string.Empty,
                ReleaseTag = string.IsNullOrWhiteSpace(ReleaseTag) ? null : ReleaseTag.Trim()
            };

        partial void OnKindChanged(RunnerVersionKind value)
        {
            OnPropertyChanged(nameof(KindDisplay));
        }

        partial void OnSourceTypeChanged(RunnerVersionSourceType value)
        {
            OnPropertyChanged(nameof(SourceDisplay));
        }
    }

    public sealed class RunnerVersionSelectionOption
    {
        public RunnerVersionSelectionOption(string? id, string name, RunnerVersionKind? kind = null)
        {
            Id = id;
            Name = name ?? string.Empty;
            Kind = kind;
        }

        public string? Id { get; }
        public string Name { get; }
        public RunnerVersionKind? Kind { get; }
    }

    public bool IsEmulatorXdgCustomSelected => SelectedEmulator?.XdgMode == EmulatorConfig.XdgOverrideMode.Custom;

    /// <summary>
    /// UI collection bound to the emulator wrapper editor
    /// This list is re-synchronized when SelectedEmulator changes
    /// </summary>
    public ObservableCollection<LaunchWrapperRow> EmulatorNativeWrappers { get; } = new();
    private readonly Dictionary<EmulatorConfig, (LaunchWrapperRow[] Wrappers, EnvVarRow[] Environment)> _emulatorEdits = new();

    /// <summary>
    /// UI collection for the environment overrides of the selected emulator
    /// Changes are synchronized back into SelectedEmulator.EnvironmentOverrides on Save()
    /// </summary>
    public ObservableCollection<EnvVarRow> EmulatorEnvironmentOverrides { get; } = new();
    
    // Commands
    public IRelayCommand AddEmulatorCommand { get; }
    public IRelayCommand RemoveEmulatorCommand { get; }
    public IRelayCommand AddScraperCommand { get; }
    public IRelayCommand RemoveScraperCommand { get; }
    public IRelayCommand AddSteamLibraryPathCommand { get; }
    public IRelayCommand RemoveSteamLibraryPathCommand { get; }
    public IAsyncRelayCommand SaveCommand { get; }
    public IAsyncRelayCommand CancelCommand { get; }
    public IAsyncRelayCommand BrowsePathCommand { get; }
    public IAsyncRelayCommand CheckEmulatorExecutableVersionCommand { get; }
    public IAsyncRelayCommand BrowseSteamLibraryPathCommand { get; }
    public IAsyncRelayCommand ConvertExistingToPortableCommand { get; }
    public IAsyncRelayCommand ChangeParentalPasswordCommand { get; }
    public IRelayCommand OpenGitHubDiscussionsCommand { get; }
    public IRelayCommand SendContactEmailCommand { get; }
    public IRelayCommand OpenHelpGuidesCommand { get; }
    public IAsyncRelayCommand CopySupportDiagnosticsCommand { get; }

    // Emulator wrapper editor commands
    public IRelayCommand AddEmulatorWrapperCommand { get; }
    public IRelayCommand<LaunchWrapperRow?> RemoveEmulatorWrapperCommand { get; }
    public IRelayCommand<LaunchWrapperRow?> MoveEmulatorWrapperUpCommand { get; }
    public IRelayCommand<LaunchWrapperRow?> MoveEmulatorWrapperDownCommand { get; }
    
    // Emulator environment editor commands
    public IRelayCommand AddEmulatorEnvVarCommand { get; }
    public IRelayCommand<EnvVarRow?> RemoveEmulatorEnvVarCommand { get; }
    public IRelayCommand ApplyPortableXdgPresetCommand { get; }
    public IRelayCommand ApplyPortableXdgAndHomePresetCommand { get; }
    public IRelayCommand AddRunnerVersionCommand { get; }
    public IAsyncRelayCommand RemoveRunnerVersionCommand { get; }
    public IAsyncRelayCommand ReplaceRunnerVersionAssignmentsCommand { get; }
    public IAsyncRelayCommand BrowseRunnerVersionPathCommand { get; }
    public IAsyncRelayCommand RefreshGeReleasesCommand { get; }
    public IAsyncRelayCommand DownloadSelectedGeReleaseCommand { get; }
    public IAsyncRelayCommand ReinstallSelectedGeReleaseCommand { get; }
    public IAsyncRelayCommand CancelGeReleaseDownloadCommand { get; }

    public event Action? RequestClose;
    public event Action? RequestSortPreviewRefresh;
    public event Action? RequestOpenHelpGuides;
    
    /// <summary>
    /// Raised when the user explicitly requests to convert existing launch
    /// file paths under the Retromind folder into portable (DataRoot-relative) paths
    /// The main window view model is responsible for performing the actual migration
    /// </summary>
    public event Func<Task>? RequestPortableMigration;
    
    /// <summary>
    /// Raised when the user requests to change the parental-control password.
    /// The main window view model owns the parental lock flow and handles this request.
    /// </summary>
    public event Func<Task>? RequestParentalPasswordChange;
    public event Func<string, Task<bool>>? RequestCopySupportDiagnostics;

    /// <summary>
    /// Raised before a configured runner is removed. The settings window owns
    /// the confirmation dialog; the view model owns the removal policy.
    /// </summary>
    public event Func<RunnerVersionRow, Task<bool>>? RequestRunnerVersionRemovalConfirmation;

    /// <summary>
    /// Raised before all references to one configured runner are remapped to another.
    /// The settings window owner is responsible for presenting the confirmation dialog.
    /// </summary>
    public event Func<RunnerVersionRow, RunnerVersionRow, Task<bool>>? RequestRunnerVersionReplacementConfirmation;

    public event Func<string, Task<bool>>? RequestGeProtonReinstallConfirmation;

    /// <summary>
    /// Persists an explicitly confirmed runner reassignment immediately without
    /// committing unrelated edits that are still open in the settings dialog.
    /// </summary>
    public event Func<Task<bool>>? RequestRunnerVersionAssignmentPersistence;

    public bool LibraryModified { get; private set; }
    public bool IsSaved { get; private set; }

    // Optional dependency injection for file dialogs (better for testing)
    public IStorageProvider? StorageProvider { get; set; }

    public SettingsViewModel(
        AppSettings settings,
        SettingsService settingsService,
        RetroAchievementsAccountService retroAchievementsAccountService,
        SteamAchievementsAccountService steamAchievementsAccountService,
        SteamAccountDiscoveryService steamAccountDiscoveryService,
        RunnerVersionService runnerVersionService,
        ObservableCollection<MediaNode>? rootNodes = null,
        GamepadService? gamepadService = null,
        ScraperCredentialService? scraperCredentialService = null)
    {
        _targetSettings = settings ?? throw new ArgumentNullException(nameof(settings));
        _initialArchiveSettings = _targetSettings.Downloads ?? new DownloadSettings();
        _appSettings = CreateWorkingCopy(_targetSettings);
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _runnerVersionService = runnerVersionService ?? throw new ArgumentNullException(nameof(runnerVersionService));
        _scraperCredentialService = scraperCredentialService;
        _gamepadService = gamepadService;
        _retroAchievementsAccountService = retroAchievementsAccountService ??
            throw new ArgumentNullException(nameof(retroAchievementsAccountService));
        _steamAchievementsAccountService = steamAchievementsAccountService ??
            throw new ArgumentNullException(nameof(steamAchievementsAccountService));
        _steamAccountDiscoveryService = steamAccountDiscoveryService ??
            throw new ArgumentNullException(nameof(steamAccountDiscoveryService));
        _rootNodes = rootNodes ?? new ObservableCollection<MediaNode>();
        InitializeShelfSettings();
        _originalIgnoreLeadingArticlesInSort = _targetSettings.IgnoreLeadingArticlesInSort;

        MediaSortHelper.SetIgnoreLeadingArticlesInTitleSort(_appSettings.IgnoreLeadingArticlesInSort);
        LoadAvailableRootBigModeThemes();
        // A displayed fallback must not overwrite a saved, temporarily unavailable
        // theme when unrelated settings are saved. Only user selection writes it.
        _selectedRootBigModeTheme = ThemeDiscovery.ResolveThemeSelection(AvailableRootBigModeThemes, _appSettings.RootBigModeThemePath);
        InitializeControllerBindings();
        InitializeKeyboardBindings();

        // Load existing emulators
        foreach (var emu in _appSettings.Emulators) 
        {
            Emulators.Add(emu);
        }

        // Load existing scrapers
        foreach (var scraper in _appSettings.Scrapers) 
        {
            Scrapers.Add(scraper);
        }

        if (_appSettings.SteamLibraryPaths != null)
        {
            foreach (var path in _appSettings.SteamLibraryPaths)
                SteamLibraryPaths.Add(path);
        }

        if (_appSettings.RunnerVersions != null)
        {
            foreach (var version in _appSettings.RunnerVersions)
            {
                if (string.IsNullOrWhiteSpace(version.Id))
                    version.Id = Guid.NewGuid().ToString();

                RunnerVersions.Add(new RunnerVersionRow(version));
            }
        }

        SortRunnerVersions();

        AddEmulatorCommand = new RelayCommand(AddEmulator);
        RemoveEmulatorCommand = new RelayCommand(RemoveEmulator, () => SelectedEmulator != null);
        
        AddScraperCommand = new RelayCommand(AddScraper);
        RemoveScraperCommand = new RelayCommand(RemoveScraper, () => SelectedScraper != null);
        
        AddSteamLibraryPathCommand = new RelayCommand(AddSteamLibraryPath);
        RemoveSteamLibraryPathCommand = new RelayCommand(RemoveSteamLibraryPath, () => SelectedSteamLibraryPath != null);
        
        SaveCommand = new AsyncRelayCommand(SaveAsync, CanSave);
        CancelCommand = new AsyncRelayCommand(CancelAsync);
        BrowsePathCommand = new AsyncRelayCommand(BrowsePathAsync, () => SelectedEmulator != null);
        CheckEmulatorExecutableVersionCommand = new AsyncRelayCommand(
            CheckEmulatorExecutableVersionAsync,
            CanCheckEmulatorExecutableVersion);
        BrowseSteamLibraryPathCommand = new AsyncRelayCommand(BrowseSteamLibraryPathAsync);
        
        // command to request migration to portable launch paths
        ConvertExistingToPortableCommand = new AsyncRelayCommand(ConvertExistingToPortableAsync);
        ChangeParentalPasswordCommand = new AsyncRelayCommand(ChangeParentalPasswordAsync);
        OpenGitHubDiscussionsCommand = new RelayCommand(() => OpenHelpUri(GitHubDiscussionsUri));
        SendContactEmailCommand = new RelayCommand(() => OpenHelpUri(ContactEmailUri));
        OpenHelpGuidesCommand = new RelayCommand(() => RequestOpenHelpGuides?.Invoke());
        CopySupportDiagnosticsCommand = new AsyncRelayCommand(CopySupportDiagnosticsAsync);
        
        // Emulator-wrapper commands
        AddEmulatorWrapperCommand = new RelayCommand(AddEmulatorWrapper);
        RemoveEmulatorWrapperCommand = new RelayCommand<LaunchWrapperRow?>(RemoveEmulatorWrapper);
        MoveEmulatorWrapperUpCommand = new RelayCommand<LaunchWrapperRow?>(
            MoveEmulatorWrapperUp,
            row => row != null && EmulatorNativeWrappers.IndexOf(row) > 0);

        MoveEmulatorWrapperDownCommand = new RelayCommand<LaunchWrapperRow?>(
            MoveEmulatorWrapperDown,
            row =>
            {
                if (row == null) return false;
                var idx = EmulatorNativeWrappers.IndexOf(row);
                return idx >= 0 && idx < EmulatorNativeWrappers.Count - 1;
            });
        
        // Emulator env-var editor commands
        AddEmulatorEnvVarCommand = new RelayCommand(AddEmulatorEnvVar);
        RemoveEmulatorEnvVarCommand = new RelayCommand<EnvVarRow?>(RemoveEmulatorEnvVar);
        ApplyPortableXdgPresetCommand = new RelayCommand(ApplyPortableXdgPreset, () => SelectedEmulator != null);
        ApplyPortableXdgAndHomePresetCommand = new RelayCommand(ApplyPortableXdgAndHomePreset, () => SelectedEmulator != null);
        AddRunnerVersionCommand = new RelayCommand(AddRunnerVersion, CanAddRunnerVersion);
        RemoveRunnerVersionCommand = new AsyncRelayCommand(RemoveRunnerVersionAsync, CanRemoveRunnerVersion);
        ReplaceRunnerVersionAssignmentsCommand = new AsyncRelayCommand(
            ReplaceRunnerVersionAssignmentsAsync,
            CanReplaceRunnerVersionAssignments);
        BrowseRunnerVersionPathCommand = new AsyncRelayCommand(BrowseRunnerVersionPathAsync);
        RefreshGeReleasesCommand = new AsyncRelayCommand(RefreshGeReleasesAsync, () => !IsGeReleaseBusy);
        DownloadSelectedGeReleaseCommand = new AsyncRelayCommand(
            () => InstallSelectedGeReleaseAsync(replaceExisting: false),
            CanDownloadSelectedGeRelease);
        ReinstallSelectedGeReleaseCommand = new AsyncRelayCommand(
            ReinstallSelectedGeReleaseAsync,
            CanReinstallSelectedGeRelease);
        CancelGeReleaseDownloadCommand = new AsyncRelayCommand(
            CancelGeReleaseDownloadAsync,
            () => IsGeReleaseDownloadActive);
        TestRetroAchievementsConnectionCommand = new AsyncRelayCommand(
            TestRetroAchievementsConnectionAsync,
            CanTestRetroAchievementsConnection);
        RemoveRetroAchievementsApiKeyCommand = new RelayCommand(
            RemoveRetroAchievementsApiKey,
            CanRemoveRetroAchievementsApiKey);
        TestSteamConnectionCommand = new AsyncRelayCommand(
            TestSteamConnectionAsync,
            CanTestSteamConnection);
        RemoveSteamApiKeyCommand = new RelayCommand(
            RemoveSteamApiKey,
            CanRemoveSteamApiKey);

        var retroAchievementsSettings = _appSettings.RetroAchievements ??= new RetroAchievementsSettings();
        RetroAchievementsEnabled = retroAchievementsSettings.Enabled;
        RetroAchievementsShowInBigMode = retroAchievementsSettings.ShowInBigMode;
        RetroAchievementsUsername = retroAchievementsSettings.Username ?? string.Empty;

        var steamAchievementsSettings = _appSettings.SteamAchievements ??= new SteamAchievementsSettings();
        SteamAchievementsEnabled = steamAchievementsSettings.Enabled;
        SteamAchievementsShowInBigMode = steamAchievementsSettings.ShowInBigMode;
        SteamAchievementsSteamId64 = steamAchievementsSettings.SteamId64 ?? string.Empty;

        foreach (var emulator in Emulators)
            emulator.PropertyChanged += OnAnyEmulatorPropertyChanged;

        RecomputeRunnerUsageCounts();
        RebuildSelectedEmulatorRunnerVersionOptions();
        RebuildRunnerReplacementOptions();
        GeReleaseStatusText = T("Settings_GeProtonStatusIdle", "Idle");
    }

    private static void OpenHelpUri(Uri uri)
    {
        if (!SystemBrowserLauncher.TryOpen(uri, out var error))
            Debug.WriteLine($"[Settings] Could not open help link '{uri}': {error?.Message}");
    }

    private async Task CopySupportDiagnosticsAsync()
    {
        var copyRequest = RequestCopySupportDiagnostics;
        if (copyRequest == null)
        {
            SupportDiagnosticStatusText = T(
                "Help.Diagnostics.CopyFailed",
                "The diagnostic information could not be copied.");
            return;
        }

        try
        {
            var diagnosticInfo = SupportDiagnosticInfoBuilder.Build(
                App.Current?.IsWaylandRequested == true,
                _appSettings.UsePortableHomeInAppImage);
            SupportDiagnosticStatusText = await copyRequest(diagnosticInfo)
                ? T("Help.Diagnostics.Copied", "Diagnostic information copied.")
                : T("Help.Diagnostics.CopyFailed", "The diagnostic information could not be copied.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Settings] Could not copy support diagnostics: {ex.Message}");
            SupportDiagnosticStatusText = T(
                "Help.Diagnostics.CopyFailed",
                "The diagnostic information could not be copied.");
        }
    }

    // --- Computed Properties for UI Hints ---
    
    public bool IsTmdbSelected => SelectedScraper?.Type == ScraperType.TMDB;
    public bool IsIgdbSelected => SelectedScraper?.Type == ScraperType.IGDB;
    public bool IsEmuMoviesSelected => SelectedScraper?.Type == ScraperType.EmuMovies;
    public bool IsTheGamesDbSelected => SelectedScraper?.Type == ScraperType.TheGamesDB;
    public bool IsSteamGridDbSelected => SelectedScraper?.Type == ScraperType.SteamGridDB;
    public bool IsGoogleBooksSelected => SelectedScraper?.Type == ScraperType.GoogleBooks;
    public bool IsComicVineSelected => SelectedScraper?.Type == ScraperType.ComicVine;
    public bool IsScreenScraperSelected => SelectedScraper?.Type == ScraperType.ScreenScraper;
    public bool IsApiKeyUsedSelected => IsTmdbSelected || IsTheGamesDbSelected || IsSteamGridDbSelected || IsComicVineSelected || IsGoogleBooksSelected;
    public bool IsApiKeyRequiredSelected => IsTmdbSelected || IsTheGamesDbSelected || IsSteamGridDbSelected || IsComicVineSelected;
    public bool IsLanguageSelectionSupported => IsTmdbSelected || IsTheGamesDbSelected || IsGoogleBooksSelected || IsScreenScraperSelected;
    public string ScreenScraperCredentialsHint => T(
        "Settings.ScreenScraper.CredentialsHint",
        "Retromind provides the application access. Without a personal ScreenScraper account, restricted anonymous access is used and may be unavailable during high server load. Enter either both account fields or neither.");
    public string ScraperCredentialsStorageHint => T(
        "Settings.Scraper.CredentialsStorageHint",
        "API keys, passwords, and client secrets are stored in this computer's system keyring. After moving a portable Retromind library to another computer, enter them again.");
    public string ScreenScraperHashRecognitionHint => T(
        "Settings.ScreenScraper.HashRecognitionHint",
        "Automatic hash identification requires a game system on the category. An individual item can override the inherited system.");
    public string ScreenScraperMemberUsernameText => T("Settings.ScreenScraper.MemberUsername", "ScreenScraper username (recommended)");
    public string ScreenScraperMemberPasswordText => T("Settings.ScreenScraper.MemberPassword", "ScreenScraper password");
    
    // Handle property changes on the selected scraper to update UI hints
    partial void OnSelectedScraperChanged(ScraperConfig? oldValue, ScraperConfig? newValue)
    {
        if (oldValue != null)
            oldValue.PropertyChanged -= OnScraperPropertyChanged;

        if (newValue != null)
            newValue.PropertyChanged += OnScraperPropertyChanged;

        RefreshHintProperties();
    }

    partial void OnSelectedEmulatorChanged(EmulatorConfig? oldValue, EmulatorConfig? newValue)
    {
        if (oldValue != null)
        {
            oldValue.PropertyChanged -= OnEmulatorPropertyChanged;
            RememberEmulatorEdits(oldValue);
        }

        if (newValue != null)
            newValue.PropertyChanged += OnEmulatorPropertyChanged;

        foreach (var row in EmulatorEnvironmentOverrides)
            row.PropertyChanged -= OnEmulatorEnvironmentRowPropertyChanged;

        EmulatorNativeWrappers.Clear();
        EmulatorEnvironmentOverrides.Clear();

        if (newValue != null)
        {
            if (!_emulatorEdits.TryGetValue(newValue, out var edits))
            {
                edits = (newValue.NativeWrappersOverride?.Select(wrapper => new LaunchWrapperRow(wrapper)).ToArray() ?? [],
                    newValue.EnvironmentOverrides.Select(pair => new EnvVarRow { Key = pair.Key, Value = pair.Value }).ToArray());
            }
            foreach (var wrapper in edits.Wrappers)
                EmulatorNativeWrappers.Add(wrapper);
            foreach (var row in edits.Environment)
            {
                row.PropertyChanged += OnEmulatorEnvironmentRowPropertyChanged;
                EmulatorEnvironmentOverrides.Add(row);
            }
        }
        
        MoveEmulatorWrapperUpCommand.NotifyCanExecuteChanged();
        MoveEmulatorWrapperDownCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsEmulatorXdgCustomSelected));
        OnPropertyChanged(nameof(IsEmulatorRunnerSelectionEnabled));
        OnPropertyChanged(nameof(IsEmulatorRunnerAutomatic));
        OnPropertyChanged(nameof(EmulatorRunnerVersionLabel));
        IsEmulatorCompatibilityExpanded = UsesWindowsCompatibility(newValue);
        RebuildSelectedEmulatorRunnerVersionOptions();
        RefreshEmulatorExecutableResolution();
    }

    private void RememberEmulatorEdits(EmulatorConfig emulator) =>
        _emulatorEdits[emulator] = (EmulatorNativeWrappers.ToArray(), EmulatorEnvironmentOverrides.ToArray());

    private bool UsesWindowsCompatibility(EmulatorConfig? emulator) =>
        emulator != null && (emulator.UsesWinePrefix || !string.IsNullOrWhiteSpace(emulator.DefaultRunnerVersionId) ||
            InferEffectiveRunnerIntent(emulator) is EmulatorConfig.RunnerIntent.Wine or EmulatorConfig.RunnerIntent.UmuProton ||
            emulator.RunnerType == EmulatorConfig.RunnerIntent.Auto && IsEmulatorWineVersionCheckVisible);

    private void OnEmulatorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EmulatorConfig.XdgMode))
            OnPropertyChanged(nameof(IsEmulatorXdgCustomSelected));

        if (e.PropertyName == nameof(EmulatorConfig.UsesWinePrefix))
            OnPropertyChanged(nameof(IsEmulatorRunnerSelectionEnabled));

        if (e.PropertyName == nameof(EmulatorConfig.Path))
            RefreshEmulatorExecutableResolution();

        if (e.PropertyName == nameof(EmulatorConfig.RunnerType))
            OnPropertyChanged(nameof(IsEmulatorRunnerAutomatic));

        if (e.PropertyName is nameof(EmulatorConfig.Path) or nameof(EmulatorConfig.RunnerType))
            OnPropertyChanged(nameof(EmulatorRunnerVersionLabel));

        if (e.PropertyName is nameof(EmulatorConfig.Path) or nameof(EmulatorConfig.RunnerType) or nameof(EmulatorConfig.UsesWinePrefix))
            IsEmulatorCompatibilityExpanded |= UsesWindowsCompatibility(SelectedEmulator);
    }

    private void OnEmulatorEnvironmentRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EnvVarRow.Key) or nameof(EnvVarRow.Value))
            RefreshEmulatorExecutableResolution();
    }

    private void OnAnyEmulatorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EmulatorConfig.RunnerType) ||
            e.PropertyName == nameof(EmulatorConfig.DefaultRunnerVersionId))
        {
            RecomputeRunnerUsageCounts();
            RebuildRunnerReplacementOptions();

            if (!ReferenceEquals(sender, SelectedEmulator))
                return;

            RebuildSelectedEmulatorRunnerVersionOptions();
        }
    }

    private void OnScraperPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScraperConfig.Type))
        {
            RefreshHintProperties();
            SaveCommand.NotifyCanExecuteChanged();
        }
    }

    partial void OnSelectedRunnerVersionChanged(RunnerVersionRow? value)
    {
        RebuildRunnerReplacementOptions();
        RemoveRunnerVersionCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsRunnerReplacementVisible));
        OnPropertyChanged(nameof(RunnerReplacementHint));
    }

    partial void OnSelectedRunnerReplacementChanged(RunnerVersionSelectionOption? value)
    {
        RemoveRunnerVersionCommand.NotifyCanExecuteChanged();
    }

    partial void OnRunnerVersionNameInputChanged(string value)
    {
        AddRunnerVersionCommand.NotifyCanExecuteChanged();
    }

    partial void OnRunnerVersionPathInputChanged(string value)
    {
        AddRunnerVersionCommand.NotifyCanExecuteChanged();
    }

    private static AppSettings CreateWorkingCopy(AppSettings source)
    {
        var json = JsonSerializer.Serialize(source);
        var clone = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();

        // Plain-text credentials are intentionally excluded from JSON. Copy them
        // explicitly so the isolated editor still shows and can edit existing values.
        foreach (var clonedScraper in clone.Scrapers)
        {
            var sourceScraper = source.Scrapers.FirstOrDefault(scraper =>
                string.Equals(scraper.Id, clonedScraper.Id, StringComparison.Ordinal));
            if (sourceScraper == null)
                continue;

            clonedScraper.ApiKey = sourceScraper.ApiKey;
            clonedScraper.Password = sourceScraper.Password;
            clonedScraper.ClientSecret = sourceScraper.ClientSecret;
        }

        return clone;
    }

    private void LoadAvailableRootBigModeThemes()
    {
        AvailableRootBigModeThemes.Clear();
        foreach (var themePath in ThemeDiscovery.GetAvailableThemePaths())
            AvailableRootBigModeThemes.Add(themePath);
    }

    partial void OnSelectedRootBigModeThemeChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            _appSettings.RootBigModeThemePath = value;
    }

    partial void OnIsGeReleaseBusyChanged(bool value)
    {
        RefreshGeReleasesCommand.NotifyCanExecuteChanged();
        DownloadSelectedGeReleaseCommand.NotifyCanExecuteChanged();
        ReinstallSelectedGeReleaseCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsGeReleaseDownloadActiveChanged(bool value)
    {
        CancelGeReleaseDownloadCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedSettingsTabIndexChanged(int value)
    {
        // Tab order in SettingsView:
        // 0 = General, 1 = Controller, 2 = Emulators, 3 = Metadata,
        // 4 = Launch/compatibility, 5 = Integrations, 6 = Backups, 7 = Download manager, 8 = Game archive, 9 = Help.
        if (value == GameArchiveTabIndex)
            RefreshArchiveConfiguration();
        else
            CancelArchiveObservation();
        if (value != 4)
            return;

        if (_hasAutoLoadedGeReleases || IsGeReleaseBusy || GeProtonReleases.Count > 0)
            return;

        _hasAutoLoadedGeReleases = true;
        _ = RefreshGeReleasesAsync();
    }

}
