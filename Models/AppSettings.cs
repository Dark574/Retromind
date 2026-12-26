using System.Collections.Generic;
using System.Text.Json.Serialization;
using Retromind.Helpers;

namespace Retromind.Models;

/// <summary>
/// Represents the persistent application settings, serialized to JSON
/// Contains layout preferences, theme, last state, and configurations for emulators/scrapers
/// </summary>
public class AppSettings
{
    /// <summary>
    /// Schema version for migration purposes
    /// </summary>
    public int Version { get; set; } = 1;

    public DownloadSettings Downloads { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ShelfSettings? Shelf { get; set; }

    /// <summary>
    /// When true, newly selected launch file paths will be stored relative
    /// to the portable data root (AppPaths.DataRoot). When false, absolute
    /// paths are stored (classic behavior)
    /// </summary>
    public bool PreferPortableLaunchPaths { get; set; } = false;

    /// <summary>
    /// When true and running as AppImage, Retromind redirects HOME and XDG_* paths
    /// into a local "Home" folder next to the AppImage for full portability.
    /// Requires restart to take effect.
    /// </summary>
    public bool UsePortableHomeInAppImage { get; set; } = false;

    /// <summary>
    /// When true (and UsePortableHomeInAppImage is enabled), Retromind always overrides
    /// HOME and XDG_* variables inside the AppImage runtime, even if they are already set.
    /// </summary>
    public bool ForcePortableHomeInAppImage { get; set; } = false;

    /// <summary>
    /// the search terms that are shown in the search query and searchquery builder.
    /// </summary>
    public List<string> SavedSearchTerms { get; set; } = new();

    /// <summary>
    /// Optional favorites-only state associated with a saved search term.
    /// Kept separately so existing string-only saved searches remain compatible.
    /// </summary>
    public Dictionary<string, bool> SavedSearchOnlyFavorites { get; set; } =
        new(System.StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional manual Steam library paths (folders containing steamapps or steamapps itself).
    /// If empty, Retromind uses automatic discovery only.
    /// </summary>
    public List<string> SteamLibraryPaths { get; set; } = new();

    /// <summary>
    /// Preferred LibVLC/FFmpeg hardware decoding mode for BigMode preview videos
    /// Valid values are implementation-defined (e.g. "none", "auto", "vaapi")
    /// Default is "none" for maximum compatibility on unknown systems
    /// </summary>
    public string? VlcHardwareDecodeMode { get; set; } = "none";
    
    /// <summary>
    /// Controls whether selecting an item in the main media grid should
    /// automatically start playback of its primary music asset (if any)
    /// When false, selection never starts background music automatically
    /// </summary>
    public bool EnableSelectionMusicPreview { get; set; } = true;

    /// <summary>
    /// When true, common leading articles in the effective sort title (culture-specific,
    /// e.g. "A", "An", "The") are ignored for title-based sorting.
    /// </summary>
    public bool IgnoreLeadingArticlesInSort { get; set; } = false;

    /// <summary>
    /// Shows a small store/provider label on imported GOG, Steam, and Epic game covers.
    /// </summary>
    public bool ShowStoreBadges { get; set; } = true;

    /// <summary>
    /// Enables GOG achievement presentation, playtime synchronization, and the bundled
    /// Comet sidecar for eligible GOG-linked games so their Galaxy SDK can use supported services.
    /// This remains opt-in while platform and per-game compatibility are being validated.
    /// </summary>
    public bool EnableGogGalaxyIntegration { get; set; }

    /// <summary>
    /// BigMode theme used for the virtual library root. Unlike node themes,
    /// this setting is not inherited by top-level nodes.
    /// </summary>
    public string RootBigModeThemePath { get; set; } = ThemeDiscovery.RootFallbackThemePath;

    /// <summary>
    /// Enables the optional BigMode Home screen when the configured root theme supports it.
    /// </summary>
    public bool EnableBigModeHomeScreen { get; set; } = true;

    public bool RestoreBigModeNavigationOnStartup { get; set; } = true;

    /// <summary>
    /// User-configurable controller actions for BigMode and tracked-session stopping.
    /// </summary>
    public ControllerBindingSettings ControllerBindings { get; set; } = new();

    /// <summary>
    /// User-configurable keyboard actions for BigMode.
    /// </summary>
    public KeyboardBindingSettings KeyboardBindings { get; set; } = new();

    /// <summary>
    /// Master switch for event-driven metadata backups. Manual backups remain available.
    /// </summary>
    public bool EnableAutomaticMetadataBackups { get; set; } = true;

    public bool BackupBeforeBulkEdit { get; set; } = true;
    public bool BackupBeforeBulkScrape { get; set; } = true;
    public bool BackupOnStartup { get; set; } = false;
    public bool BackupBeforeRestore { get; set; } = true;

    /// <summary>
    /// Encrypted parental-control password (AES via SecurityHelper).
    /// Empty/null means parental lock is not configured.
    /// </summary>
    public string? ParentalLockPasswordEncrypted { get; set; }

    /// <summary>
    /// Whether the parental lock is currently unlocked for this profile.
    /// If false and a password is configured, protected media is hidden.
    /// </summary>
    public bool ParentalLockUnlocked { get; set; } = true;
    
    // --- UI Layout ---

    public double TreeColumnWidth { get; set; } = 250;
    public double DetailColumnWidth { get; set; } = 300;

    [JsonConverter(typeof(GogArchiveColumnWidthsConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double[]? GogArchiveOverviewColumnWidths { get; set; }

    [JsonConverter(typeof(GogArchiveColumnWidthsConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double[]? GogArchiveImportColumnWidths { get; set; }
    
    /// <summary>
    /// Zoom level for the media grid tiles
    /// </summary>
    public double ItemWidth { get; set; } = 150;
    public bool IsDarkTheme { get; set; } = false; 

    // --- State Persistence ---

    /// <summary>
    /// ID of the last selected tree node (to restore selection on startup)
    /// </summary>
    public string? LastSelectedNodeId { get; set; }

    /// <summary>
    /// ID of the last selected media item
    /// </summary>
    public string? LastSelectedMediaId { get; set; }

    // --- Big Mode State ---
    public BigModeNavigationBookmark? BigModeNavigation { get; set; }
    /// <summary>
    /// The navigation path of nodes that were ENTERED
    /// </summary>
    public List<string>? LastBigModeNavigationPath { get; set; }
        
    /// <summary>
    /// The ID of the last SELECTED node (can be a category or an item)
    /// </summary>
    public string? LastBigModeSelectedNodeId { get; set; }
    
    /// <summary>
    /// Flag to remember if the last view was a list of items (true) or categories (false)
    /// </summary>
    public bool LastBigModeWasItemView { get; set; }
    
    // --- Configurations ---

    /// <summary>
    /// List of configured emulator profiles
    /// </summary>
    public List<EmulatorConfig> Emulators { get; set; } = new();
    
    /// <summary>
    /// List of configured metadata scrapers (API keys, credentials)
    /// </summary>
    public List<ScraperConfig> Scrapers { get; set; } = new();

    /// <summary>
    /// Configured Wine/Proton runner versions available for emulator and per-item selection.
    /// </summary>
    public List<RunnerVersionConfig> RunnerVersions { get; set; } = new();

    /// <summary>
    /// Global scraper import behavior for manual scrape and bulk scrape.
    /// </summary>
    public ScraperImportSettings ScraperImport { get; set; } = new();

    /// <summary>
    /// Non-secret RetroAchievements integration settings. The Web API key is
    /// stored separately through the platform secret store.
    /// </summary>
    public RetroAchievementsSettings RetroAchievements { get; set; } = new();

    /// <summary>
    /// Non-secret Steam achievements settings. The Web API key is
    /// stored separately through the platform secret store.
    /// </summary>
    public SteamAchievementsSettings SteamAchievements { get; set; } = new();
}
