using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Retromind.Helpers;

namespace Retromind.Models;

/// <summary>
/// Represents a single media entry (Game, Movie, Book, etc.) in the library.
/// Contains all metadata, file references, launch configuration, and statistics
/// </summary>
public partial class MediaItem : ObservableObject
{
    // --- Identification ---

    /// <summary>
    /// Native wrapper override for this item
    /// null = inherit, empty list = explicit "no wrappers", non-empty list = override
    /// </summary>
    public List<LaunchWrapper>? NativeWrappersOverride { get; set; }

    /// <summary>
    /// Per-item environment variable overrides for the launched process.
    /// Keys are variable names (e.g. "PROTONPATH"), values are the desired contents.
    /// These are applied on top of the inherited environment and can be used to tweak
    /// Proton/Wine runners or emulators on a per-game basis
    /// </summary>
    public Dictionary<string, string> EnvironmentOverrides { get; init; } = new();
    
    /// <summary>
    /// Unique identifier for this item
    /// </summary>
    [ObservableProperty]
    private string _id = Guid.NewGuid().ToString();

    /// <summary>
    /// The display title of the item
    /// </summary>
    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private ShelfPackaging? _shelfPackaging;

    // --- Core Data ---

    /// <summary>
    /// File references for this item (multi-disc, multi-part, etc.).
    /// For now we primarily support Absolute paths (portable Retromind, external media)
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StoreProviderId))]
    [NotifyPropertyChangedFor(nameof(StorePresentationState))]
    private List<MediaFileRef> _files = new();

    /// <summary>
    /// Type of the media, determining how it is launched
    /// </summary>
    [ObservableProperty]
    private MediaType _mediaType = MediaType.Native;

    // --- Metadata ---

    [ObservableProperty] private string _description = string.Empty;
    [ObservableProperty] private string? _developer;
    [ObservableProperty] private string? _publisher;
    [ObservableProperty] private string? _platform;

    /// <summary>
    /// Optional provider-neutral game-system override used for game-file identification.
    /// Null means inherit from the containing node. This is intentionally separate
    /// from the free-text Platform metadata shown to the user.
    /// </summary>
    [ObservableProperty] private string? _gameSystemId;

    /// <summary>
    /// Optional identity created by hashing the game file and resolving it against
    /// the RetroAchievements catalog.
    /// </summary>
    [ObservableProperty] private RetroAchievementsGameIdentity? _retroAchievementsGame;

    [ObservableProperty] private string? _source;
    [ObservableProperty] private string? _genre;
    [ObservableProperty] private string? _series;
    [ObservableProperty] private string? _releaseType;
    [ObservableProperty] private string? _sortTitle;
    [ObservableProperty] private string? _playMode;
    [ObservableProperty] private string? _maxPlayers;

    /// <summary>
    /// Original release date of the media
    /// </summary>
    [ObservableProperty] private DateTime? _releaseDate;

    /// <summary>
    /// User rating (normalized 0-100)
    /// </summary>
    [ObservableProperty] private double _rating;

    /// <summary>
    /// Current play status (e.g. Completed, Abandoned)
    /// </summary>
    [ObservableProperty] private PlayStatus _status = PlayStatus.Incomplete;

    /// <summary>
    /// Gets or sets a value indicating whether this item is marked as a favorite
    /// </summary>
    [ObservableProperty] private bool _isFavorite;

    /// <summary>
    /// Marks the item as protected by parental controls.
    /// Protected items are hidden while the parental lock is active.
    /// </summary>
    [ObservableProperty] private bool _isProtected;

    [ObservableProperty]
    private ObservableCollection<string> _tags = new();

    [ObservableProperty]
    private Dictionary<string, string> _customFields = new(StringComparer.Ordinal);

    /// <summary>
    /// DLCs installed for this GOG item through Retromind. Only successful
    /// installations are persisted; the remote DLC catalog is loaded on demand.
    /// </summary>
    [ObservableProperty]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private List<GogDlcInstallationState>? _gogDlcInstallations;

    private ObservableCollection<MediaAsset> _assets = new();

    // Explicit editor removals must survive even if a managed file remains on disk.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? DismissedPackagingPaths { get; set; }

    public ObservableCollection<MediaAsset> Assets
    {
        get => _assets;
        set
        {
            if (_assets == value) return;

            // Unsubscribe old collection
            _assets.CollectionChanged -= OnAssetsChanged;

            _assets = value ?? throw new ArgumentNullException(nameof(value));

            // Subscribe new collection
            _assets.CollectionChanged += OnAssetsChanged;

            OnPropertyChanged();
        }
    }

    // Temporary storage for randomization (not persisted)
    private readonly Dictionary<AssetType, string> _activeAssets = new();
    private readonly Dictionary<AssetType, string?> _transientAssetPreviewPaths = new();

    [JsonIgnore]
    public bool HasTransientAssetPreviews => _transientAssetPreviewPaths.Count > 0;

    internal string? GetActiveAssetPath(AssetType type) => _activeAssets.GetValueOrDefault(type);

    // Helper for internal logic (returns RELATIVE path)
    public string? GetPrimaryAssetPath(AssetType type)
    {
        // 1) Check if an override is set (randomization)
        if (_activeAssets.TryGetValue(type, out var path))
        {
            return path;
        }

        // 2) Fallback: first asset in the list
        return Assets.FirstOrDefault(a => a.Type == type)?.RelativePath;
    }

    // Helper for UI binding (returns ABSOLUTE path)
    private string? GetPrimaryAssetAbsolutePath(AssetType type)
    {
        if (_transientAssetPreviewPaths.TryGetValue(type, out var previewPath))
            return previewPath;

        var relPath = GetPrimaryAssetPath(type);
        if (string.IsNullOrEmpty(relPath))
            return null;

        var fullPath = AppPaths.ResolveDataPathInsideRootOrEmpty(relPath);
        return string.IsNullOrWhiteSpace(fullPath) ? null : fullPath;
    }

    public void SetTransientAssetPreview(AssetType type, string? absolutePath)
    {
        var normalizedPath = string.IsNullOrWhiteSpace(absolutePath)
            ? null
            : absolutePath;

        if (_transientAssetPreviewPaths.TryGetValue(type, out var currentPath) &&
            string.Equals(currentPath, normalizedPath, StringComparison.Ordinal))
        {
            return;
        }

        var wasActive = _transientAssetPreviewPaths.Count > 0;
        _transientAssetPreviewPaths[type] = normalizedPath;

        NotifyPrimaryAssetPathChanged(type);

        if (!wasActive)
            OnPropertyChanged(nameof(HasTransientAssetPreviews));
    }

    public void ClearTransientAssetPreviews()
    {
        if (_transientAssetPreviewPaths.Count == 0)
            return;

        _transientAssetPreviewPaths.Clear();
        NotifyAssetPathsChanged();
        OnPropertyChanged(nameof(HasTransientAssetPreviews));
    }

    /// <summary>
    /// Returns all manual/document assets associated with this item.
    /// Each entry is a MediaAsset with Type = Manual and a library-relative path
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<MediaAsset> ManualAssets =>
        Assets.Where(a => a.Type == AssetType.Manual).ToList();

    /// <summary>
    /// Returns user-defined custom fields that have both a non-empty key and a non-empty value.
    /// Internal provider metadata remains persisted but is not presented as user metadata.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<KeyValuePair<string, string>> VisibleCustomFields =>
        CustomFields
            .Where(kv =>
                !CustomFieldKeyHelper.IsInternal(kv.Key) &&
                !string.IsNullOrWhiteSpace(kv.Key) &&
                !string.IsNullOrWhiteSpace(kv.Value))
            .ToList();

    [JsonIgnore]
    public bool HasCustomFields =>
        CustomFields.Any(kv =>
            !CustomFieldKeyHelper.IsInternal(kv.Key) &&
            !string.IsNullOrWhiteSpace(kv.Key) &&
            !string.IsNullOrWhiteSpace(kv.Value));

    [JsonIgnore]
    public string? StoreProviderId =>
    StoreProviderBadgeHelper.GetProviderId(this);

    /// <summary>
    /// Provides an explicitly observable binding source for UI elements whose
    /// state is derived from multiple store-related properties on this item.
    /// </summary>
    [JsonIgnore]
    public MediaItem StorePresentationState => this;

    /// <summary>
    /// Refreshes store actions after installed files change without changing the stored launch configuration.
    /// </summary>
    public void NotifyStorePresentationChanged() =>
        OnPropertyChanged(nameof(StorePresentationState));

    /// <summary>
    /// Sets an asset explicitly as "active" for display (used by randomization)
    /// </summary>
    public void SetActiveAsset(AssetType type, string relativePath)
    {
        _activeAssets[type] = relativePath;
        NotifyPrimaryAssetPathChanged(type);
    }

    /// <summary>
    /// Clears all forced overrides (random images) and reverts back to defaults
    /// </summary>
    public void ResetActiveAssets()
    {
        if (_activeAssets.Count > 0)
        {
            _activeAssets.Clear();
            NotifyAssetPathsChanged();
        }
    }

    /// <summary>
    /// Clears a single active asset override (if present).
    /// </summary>
    public void ClearActiveAsset(AssetType type)
    {
        if (!_activeAssets.Remove(type))
            return;

        NotifyPrimaryAssetPathChanged(type);
    }

    // --- UI Properties (Binding Sources) ---
    public string? PrimaryCoverPath => GetPrimaryAssetAbsolutePath(AssetType.Cover);
    [JsonIgnore] public string? PrimaryBox3DPath => GetPrimaryAssetAbsolutePath(AssetType.Box3D);
    [JsonIgnore] public string? PrimaryCoverSpinePath => GetPrimaryAssetAbsolutePath(AssetType.CoverSpine);
    [JsonIgnore] public string? PrimaryCoverBackPath => GetPrimaryAssetAbsolutePath(AssetType.CoverBack);
    public string? PrimaryWallpaperPath => GetPrimaryAssetAbsolutePath(AssetType.Wallpaper);
    public string? PrimaryScreenshotPath => GetPrimaryAssetAbsolutePath(AssetType.Screenshot);
    public string? PrimaryLogoPath => GetPrimaryAssetAbsolutePath(AssetType.Logo);
    public string? PrimaryVideoPath => GetPrimaryAssetAbsolutePath(AssetType.Video);
    public string? PrimaryMarqueePath => GetPrimaryAssetAbsolutePath(AssetType.Marquee);
    public string? PrimaryBannerPath => GetPrimaryAssetAbsolutePath(AssetType.Banner);
    /// <summary>
    /// Primary bezel artwork for this item, resolved to an absolute path
    /// Used by arcade-style themes to decorate the game screen
    /// </summary>
    public string? PrimaryBezelPath => GetPrimaryAssetAbsolutePath(AssetType.Bezel);
    /// <summary>
    /// Primary control panel artwork for this item, resolved to an absolute path
    /// Used by arcade-style themes to show joysticks/buttons layout
    /// </summary>
    public string? PrimaryControlPanelPath => GetPrimaryAssetAbsolutePath(AssetType.ControlPanel);

    /// <summary>
    /// Returns the item's own logo asset path (relative), ignoring active overrides.
    /// Useful for theme logic that needs to distinguish between item logos and fallbacks.
    /// </summary>
    public string? ItemLogoPath => Assets.FirstOrDefault(a => a.Type == AssetType.Logo)?.RelativePath;


    // --- Launch: Multi-file helpers ---

    /// <summary>
    /// Returns the primary file reference used for default launching (Disc 1 / first entry)
    /// </summary>
    public MediaFileRef? GetPrimaryFile()
    {
        if (Files is not { Count: > 0 })
            return null;

        // Prefer Index=1, then smallest Index, then first.
        var byIndex = Files
            .Where(f => f.Index is > 0)
            .OrderBy(f => f.Index)
            .ToList();

        var disc1 = byIndex.FirstOrDefault(f => f.Index == 1);
        if (disc1 != null) return disc1;

        if (byIndex.Count > 0) return byIndex[0];

        return Files[0];
    }

    /// <summary>
    /// Resolves the primary file to a full path for launching.
    /// Supports:
    /// - Absolute paths (as stored)
    /// - Library-relative paths (relative to AppPaths.DataRoot / portable AppImage folder)
    /// Future kinds can be added without changing callers
    /// </summary>
    public string? GetPrimaryLaunchPath()
    {
        var primary = GetPrimaryFile();
        if (primary == null) return null;

        if (string.IsNullOrWhiteSpace(primary.Path))
            return null;

        switch (primary.Kind)
        {
            case MediaFileKind.LibraryRelative:
                // Path is stored relative to the portable DataRoot (AppImage folder)
                // Resolve it to an absolute path for launching
                var resolved = AppPaths.ResolveDataPathInsideRootOrEmpty(primary.Path);
                return string.IsNullOrWhiteSpace(resolved) ? null : resolved;

            case MediaFileKind.Absolute:
                // Return the stored absolute path as-is.
                return primary.Path;

            default:
                return primary.Path;
        }
    }

    // --- Launch Configuration ---

    [ObservableProperty]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    private bool _pauseDownloadsWhilePlaying;

    /// <summary>
    /// Link to a specific Emulator Profile ID (if MediaType is Emulator)
    /// If null, manual configuration below is used
    /// </summary>
    [ObservableProperty] private string? _emulatorId;

    /// <summary>
    /// Custom path to the executable launcher (if not using a profile)
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StoreProviderId))]
    [NotifyPropertyChangedFor(nameof(StorePresentationState))]
    private string? _launcherPath;

    /// <summary>
    /// Command line arguments. Placeholder {file} is replaced by the primary launch file
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StoreProviderId))]
    [NotifyPropertyChangedFor(nameof(StorePresentationState))]
    private string? _launcherArgs;

    /// <summary>
    /// Optional: Working directory override for the launched process (relative to DataRoot or absolute).
    /// </summary>
    [ObservableProperty] private string? _workingDirectory;

    /// <summary>
    /// Optional: XDG config/data/cache overrides for native launches.
    /// Relative paths are resolved against AppPaths.DataRoot.
    /// </summary>
    [ObservableProperty] private string? _xdgConfigPath;
    [ObservableProperty] private string? _xdgDataPath;
    [ObservableProperty] private string? _xdgCachePath;
    [ObservableProperty] private string? _xdgStatePath;
    [ObservableProperty] private string? _xdgBasePath;

    /// <summary>
    /// Optional: Path to a WINE prefix directory (relative to library root or absolute)
    /// </summary>
    [ObservableProperty] private string? _prefixPath;

    /// <summary>
    /// Optional per-item runtime version override (Wine/Proton).
    /// When set, this takes precedence over emulator-level runner selection.
    /// </summary>
    [ObservableProperty] private string? _runnerVersionId;

    /// <summary>
    /// Optional: Name of the process to watch for playtime tracking (e.g. "hl2_linux")
    /// Useful if the launcher exits immediately (like Steam)
    /// </summary>
    [ObservableProperty] private string? _overrideWatchProcess;

    // --- Statistics ---

    [ObservableProperty] private DateTime? _lastPlayed;
    [ObservableProperty] private int _playCount;
    [ObservableProperty] private TimeSpan _totalPlayTime = TimeSpan.Zero;

    internal bool HasPlayedForSearch => MediaPlayStateHelper.HasPlayEvidence(this);

    partial void OnLastPlayedChanged(DateTime? oldValue, DateTime? newValue)
    {
        if (oldValue.HasValue != newValue.HasValue && PlayCount <= 0 && TotalPlayTime <= TimeSpan.Zero)
            OnPropertyChanged(nameof(HasPlayedForSearch));
    }

    partial void OnPlayCountChanged(int oldValue, int newValue)
    {
        if ((oldValue > 0) != (newValue > 0) && !LastPlayed.HasValue && TotalPlayTime <= TimeSpan.Zero)
            OnPropertyChanged(nameof(HasPlayedForSearch));
    }

    partial void OnTotalPlayTimeChanged(TimeSpan oldValue, TimeSpan newValue)
    {
        if ((oldValue > TimeSpan.Zero) != (newValue > TimeSpan.Zero) && PlayCount <= 0 && !LastPlayed.HasValue)
            OnPropertyChanged(nameof(HasPlayedForSearch));
    }

    // --- Constructors ---

    public MediaItem(string title)
    {
        Title = title;
        Assets.CollectionChanged += OnAssetsChanged;
    }

    public MediaItem()
    {
        Assets.CollectionChanged += OnAssetsChanged;
    }

    private void OnAssetsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Model layer must be UI-agnostic:
        // Ensure the caller modifies Assets on the UI thread if the UI is bound to this collection

        var keysToRemove = new List<AssetType>();
        foreach (var kvp in _activeAssets)
        {
            bool stillExists = Assets.Any(a => a.RelativePath == kvp.Value && a.Type == kvp.Key);
            if (!stillExists)
            {
                keysToRemove.Add(kvp.Key);
            }
        }

        foreach (var key in keysToRemove)
        {
            _activeAssets.Remove(key);
        }

        NotifyAssetPathsChanged();
    }

    /// <summary>
    /// Forces UI bindings to refresh asset path-dependent properties
    /// after in-place path updates (RelativePath changes without collection updates).
    /// </summary>
    public void NotifyAssetPathsChanged()
    {
        OnPropertyChanged(nameof(PrimaryCoverPath));
        NotifyPackagingPathsChanged();
        OnPropertyChanged(nameof(PrimaryWallpaperPath));
        OnPropertyChanged(nameof(PrimaryScreenshotPath));
        OnPropertyChanged(nameof(PrimaryLogoPath));
        OnPropertyChanged(nameof(PrimaryVideoPath));
        OnPropertyChanged(nameof(PrimaryMarqueePath));
        OnPropertyChanged(nameof(PrimaryBannerPath));
        OnPropertyChanged(nameof(PrimaryBezelPath));
        OnPropertyChanged(nameof(PrimaryControlPanelPath));
        OnPropertyChanged(nameof(ItemLogoPath));
        OnPropertyChanged(nameof(ManualAssets));
    }

    internal void NotifyPackagingPathsChanged()
    {
        OnPropertyChanged(nameof(PrimaryBox3DPath));
        OnPropertyChanged(nameof(PrimaryCoverSpinePath));
        OnPropertyChanged(nameof(PrimaryCoverBackPath));
    }

    private void NotifyPrimaryAssetPathChanged(AssetType type)
    {
        var propertyName = type switch
        {
            AssetType.Cover => nameof(PrimaryCoverPath),
            AssetType.Box3D => nameof(PrimaryBox3DPath),
            AssetType.CoverSpine => nameof(PrimaryCoverSpinePath),
            AssetType.CoverBack => nameof(PrimaryCoverBackPath),
            AssetType.Wallpaper => nameof(PrimaryWallpaperPath),
            AssetType.Screenshot => nameof(PrimaryScreenshotPath),
            AssetType.Logo => nameof(PrimaryLogoPath),
            AssetType.Video => nameof(PrimaryVideoPath),
            AssetType.Marquee => nameof(PrimaryMarqueePath),
            AssetType.Banner => nameof(PrimaryBannerPath),
            AssetType.Bezel => nameof(PrimaryBezelPath),
            AssetType.ControlPanel => nameof(PrimaryControlPanelPath),
            _ => null
        };

        if (propertyName != null)
            OnPropertyChanged(propertyName);
    }

    internal (bool IsGog, bool HasUpdate) GogUpdateSearchState => GogMediaItemStateHelper.GetSearchState(CustomFields);

    partial void OnCustomFieldsChanged(Dictionary<string, string>? oldValue, Dictionary<string, string> newValue)
    {
        OnPropertyChanged(nameof(VisibleCustomFields));
        OnPropertyChanged(nameof(HasCustomFields));
        OnPropertyChanged(nameof(StoreProviderId));
        OnPropertyChanged(nameof(StorePresentationState));
        if (GogMediaItemStateHelper.GetSearchState(oldValue) != GogUpdateSearchState)
            OnPropertyChanged(nameof(GogUpdateSearchState));
    }
}

/// <summary>
/// Defines how the media item is launched
/// </summary>
public enum MediaType
{
    /// <summary>
    /// Directly executable (Binary, Shell Script)
    /// </summary>
    Native,
    /// <summary>
    /// Launched via an emulator core/executable.
    /// </summary>
    Emulator,
    /// <summary>
    /// External command or URL Protocol (e.g. steam://, heroic://).
    /// </summary>
    Command
}

/// <summary>
/// Completion status of the item
/// </summary>
public enum PlayStatus
{
    Incomplete,
    Completed,
    Abandoned
}
