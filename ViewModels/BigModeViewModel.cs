using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibVLCSharp.Shared;
using Retromind.Helpers;
using Retromind.Extensions;
using Retromind.Helpers.Video;
using Retromind.Models;
using Retromind.Services.BigMode;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Achievements;
using Retromind.Services.RetroAchievements;
using Retromind.Services.SteamAchievements;
using Retromind.Services.Stores.Gog.Achievements;

namespace Retromind.ViewModels;

/// <summary>
/// Root ViewModel for BigMode.
/// Theme authors bind to properties exposed by this type.
/// </summary>
public partial class BigModeViewModel : ViewModelBase, IDisposable
{
    // --- Dependencies (constructor-injected / core) ---
    private readonly LibVLC? _libVlc;
    private readonly LibVLC? _secondaryLibVlc;
    private readonly IBigModePreviewOutput? _previewOutput;
    private readonly AppSettings _settings;
    private Theme _theme;
    private readonly SoundEffectService _soundEffectService;
    private readonly GamepadService _gamepadService;
    private readonly IErrorService _errorService;

    // --- Lifecycle / safety ---
    private int _disposed;

    // --- Navigation state ---
    private readonly ObservableCollection<MediaNode> _rootNodes;
    private bool _parentalFilterActive;

    private bool _isLaunching;
    private bool _isCloseRequestInProgress;

    // --- Video (VLC + surfaces + players) ---
    private readonly LibVlcVideoSurface _videoSurfaceA;
    private readonly LibVlcVideoSurface _videoSurfaceB;
    private readonly LibVlcVideoSurface? _secondaryVideoSurface;
    private MediaPlayer? _mediaPlayerA;
    private MediaPlayer? _mediaPlayerB;
    private MediaPlayer? _secondaryPlayer;
    private Media? _secondaryBackgroundMedia;

    private bool _isViewReady;

    // --- Index helpers ---
    [ObservableProperty]
    private int _selectedItemIndex = -1;

    [ObservableProperty]
    private int _selectedCategoryIndex = -1;

    // --- Theme context / selection ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveMarqueePath))]
    [NotifyPropertyChangedFor(nameof(ActiveControlPanelPath))]
    private MediaNode? _themeContextNode;

    [ObservableProperty]
    private ObservableCollection<MediaNode> _currentCategories = new();

    private MediaNode? _selectedCategory;
    public MediaNode? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (!_synchronizingNavigation && !IsHomeActive && _navigation != null)
            {
                if (value != null) _navigation.TrySelect(new BigModeNavigationKey(BigModeNavigationEntryKind.Node, value.Id));
                return;
            }
            if (!SetProperty(ref _selectedCategory, value)) return;
            OnSelectedCategoryChanged(value);
            OnPropertyChanged(nameof(ActiveCategoryLogoPath));
            OnPropertyChanged(nameof(ActiveCategoryWallpaperPath));
        }
    }

    [ObservableProperty]
    private MediaNode? _currentNode;

    [ObservableProperty]
    private ObservableCollection<MediaItem> _items = new();

    private const int DefaultCircularWindowSize = 9;
    private const int MinimumRepeatingWheelItemCount = 5;
    private int _circularWindowSize = DefaultCircularWindowSize;
    private int _circularLogoPreloadCount;
    private CancellationTokenSource? _circularLogoPreloadCts;
    private readonly RangeObservableCollection<MediaItem> _circularItems = new();
    private readonly RangeObservableCollection<MediaItem> _wheelItems = new();
    private readonly RangeObservableCollection<MediaNode> _wheelCategories = new();

    private bool _usesCircularItems;
    private bool _usesWheelItems;
    private bool _usesWheelCategories;

    // Existing theme bindings opt in simply by reading a property. Do not require
    // theme metadata or inspect XAML: third-party and dynamically bound themes work too.
    public ObservableCollection<MediaItem> CircularItems
    {
        get
        {
            if (!_usesCircularItems)
            {
                _usesCircularItems = true;
                UpdateCircularItems();
            }
            return _circularItems;
        }
    }

    public ObservableCollection<MediaItem> WheelItems
    {
        get
        {
            EnsureWheelItemsRequested();
            return _wheelItems;
        }
    }

    public ObservableCollection<MediaNode> WheelCategories
    {
        get
        {
            EnsureWheelCategoriesRequested();
            return _wheelCategories;
        }
    }

    private int _wheelSelectedItemIndex = -1;
    private int _wheelSelectedCategoryIndex = -1;

    public int WheelSelectedItemIndex
    {
        get { EnsureWheelItemsRequested(); return _wheelSelectedItemIndex; }
        set => SetProperty(ref _wheelSelectedItemIndex, value);
    }

    public int WheelSelectedCategoryIndex
    {
        get { EnsureWheelCategoriesRequested(); return _wheelSelectedCategoryIndex; }
        set => SetProperty(ref _wheelSelectedCategoryIndex, value);
    }

    private void EnsureWheelItemsRequested()
    {
        if (_usesWheelItems) return;
        _usesWheelItems = true;
        UpdateWheelItems();
    }

    private void EnsureWheelCategoriesRequested()
    {
        if (_usesWheelCategories) return;
        _usesWheelCategories = true;
        UpdateWheelCategories();
    }

    internal void ResetThemeWindowUsage()
    {
        CancelCircularLogoPreloads();
        _usesCircularItems = false;
        _usesWheelItems = false;
        _usesWheelCategories = false;
        _usesWheelEntries = false;
    }

    public int CircularWindowSize
    {
        get => _circularWindowSize;
        set
        {
            var normalized = value;
            if (normalized < 0)
                normalized = 0;

            if (SetProperty(ref _circularWindowSize, normalized))
            {
                UpdateCircularItems();
                UpdateWheelItems();
                UpdateWheelCategories();
                UpdateNavigationWheel();
            }
        }
    }

    public int CircularLogoPreloadCount
    {
        get => _circularLogoPreloadCount;
        set
        {
            var normalized = Math.Max(0, value);
            if (SetProperty(ref _circularLogoPreloadCount, normalized))
                PreloadCircularLogos();
        }
    }

    private MediaItem? _selectedItem;
    public MediaItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (!_synchronizingNavigation && !IsHomeActive && _navigation != null)
            {
                if (value != null) _navigation.TrySelect(new BigModeNavigationKey(BigModeNavigationEntryKind.MediaItem, value.Id));
                return;
            }
            if (!SetProperty(ref _selectedItem, value)) return;
            OnSelectedItemChanged(value);
            OnPropertyChanged(nameof(ActiveMarqueePath));
            OnPropertyChanged(nameof(ActiveControlPanelPath));
        }
    }

    // --- Video UI flags (theme bindings) ---
    [ObservableProperty]
    private bool _isVideoVisible;

    [ObservableProperty]
    private bool _isVideoOverlayVisible;

    [ObservableProperty]
    private bool _canShowVideo = true;

    [ObservableProperty]
    private bool _mainVideoHasContent;

    [ObservableProperty]
    private int _mainVideoFrameRevision;

    [ObservableProperty]
    private bool _mainVideoIsPlaying;

    [ObservableProperty]
    private bool _secondaryVideoHasContent;

    [ObservableProperty]
    private bool _secondaryVideoIsPlaying;

    [ObservableProperty]
    private int _mainVideoActiveSurfaceIndex = -1;

    [ObservableProperty]
    private int _videoFadeDurationMs = 250;

    // --- Misc UI state ---
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCategorySelectionActive))]
    [NotifyPropertyChangedFor(nameof(LibrarySelectionHintText))]
    [NotifyPropertyChangedFor(nameof(ActiveCategoryLogoPath))]
    [NotifyPropertyChangedFor(nameof(ActiveCategoryWallpaperPath))]
    [NotifyPropertyChangedFor(nameof(ActiveMarqueePath))]
    [NotifyPropertyChangedFor(nameof(ActiveControlPanelPath))]
    private bool _isGameListActive;

    // True while BigMode runs the System Host theme (category-centric system browser).
    // In this mode, category preview video should always come from the selected node,
    // independent of item fallback toggles.
    [ObservableProperty]
    private bool _isSystemViewActive;

    public bool IsCategorySelectionActive => !IsGameListActive;
    
    [ObservableProperty]
    private MediaPlayer? _mediaPlayer;

    [ObservableProperty]
    private string _categoryTitle = "";

    [ObservableProperty]
    private int _totalGames;

    [ObservableProperty]
    private int _currentGameNumber;

    /// <summary>
    /// Main channel A for video previews (used for crossfades).
    /// </summary>
    public IVideoSurface MainVideoSurfaceA => _videoSurfaceA;

    /// <summary>
    /// Main channel B for video previews (used for crossfades).
    /// </summary>
    public IVideoSurface MainVideoSurfaceB => _videoSurfaceB;

    /// <summary>
    /// Secondary video surface for theme background loops and B-roll.
    /// </summary>
    public IVideoSurface? SecondaryVideoSurface => _secondaryVideoSurface;
    
    /// <summary>
    /// Release year of the currently selected game, or null if unknown or
    /// no game is selected. Intended for use in BigMode themes (bottom info bar)
    /// </summary>
    public int? SelectedYear => SelectedItem?.ReleaseDate?.Year;

    /// <summary>
    /// Developer of the currently selected game, or null/empty if unknown or
    /// no game is selected. Intended for use in BigMode themes (bottom info bar)
    /// </summary>
    public string? SelectedDeveloper => SelectedItem?.Developer;

    /// <summary>
    /// Resolved marquee artwork path for the currently selected item in context of the
    /// active node. Resolution order: item → node. Does not apply theme defaults
    /// </summary>
    public string? ActiveMarqueePath =>
        ResolveArtworkForSelection(AssetType.Marquee);

    /// <summary>
    /// Resolved logo path for the currently selected item in context of the
    /// active node. Resolution order: item → node. Does not apply theme defaults
    /// </summary>
    public string? ActiveLogoPath =>
        ResolveArtworkForSelection(AssetType.Logo);

    /// <summary>
    /// Artwork used by the opt-in dynamic theme-accent pipeline. Item artwork is
    /// preferred over inherited node artwork so colors can change per game.
    /// </summary>
    public string? DynamicAccentArtworkPath
    {
        get
        {
            if (IsHomeActive)
            {
                return SelectedHomeEntry?.Item != null
                    ? FirstNonBlank(
                        SelectedHomeEntry.Item.PrimaryWallpaperPath,
                        SelectedHomeEntry.Item.PrimaryScreenshotPath,
                        SelectedHomeEntry.Item.PrimaryCoverPath,
                        ActiveWallpaperPath)
                    : FirstNonBlank(
                        SelectedHomeEntry?.Node?.PrimaryWallpaperAbsolutePath,
                        SelectedHomeEntry?.Node?.PrimaryCoverAbsolutePath);
            }

            if (IsGameListActive)
            {
                return FirstNonBlank(
                    SelectedItem?.PrimaryWallpaperPath,
                    SelectedItem?.PrimaryScreenshotPath,
                    SelectedItem?.PrimaryCoverPath,
                    ActiveWallpaperPath);
            }

            return FirstNonBlank(
                SelectedCategory?.PrimaryWallpaperAbsolutePath,
                SelectedCategory?.PrimaryCoverAbsolutePath);
        }
    }

    private static string? FirstNonBlank(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate;
        }

        return null;
    }

    /// <summary>
    /// Resolved logo path for category selection view.
    /// Node-level logo is only used when logo fallback is enabled on the node.
    /// </summary>
    public string? ActiveCategoryLogoPath =>
        IsHomeActive
            ? SelectedHomeEntry?.Node?.PrimaryLogoAbsolutePath
            : IsCategorySelectionActive && SelectedCategory?.LogoFallbackEnabled == true
            ? SelectedCategory.PrimaryLogoAbsolutePath
            : null;

    /// <summary>
    /// True if the current selection can display any logo (item or fallback).
    /// Used by themes to collapse empty logo slots.
    /// </summary>
    public bool HasDisplayLogo =>
        !string.IsNullOrWhiteSpace(SelectedItem?.ItemLogoPath) ||
        !string.IsNullOrWhiteSpace(ActiveLogoPath);

    /// <summary>
    /// Resolved wallpaper path for the currently selected item in context of the
    /// active node. Resolution order: item → node. Does not apply theme defaults
    /// </summary>
    public string? ActiveWallpaperPath =>
        ResolveArtworkForSelection(AssetType.Wallpaper);

    /// <summary>
    /// Item screenshot used only when the active game selection has no item or
    /// inherited wallpaper. This lets themes provide a screenshot fallback
    /// without decoding it underneath an already available wallpaper.
    /// </summary>
    public string? ActiveScreenshotFallbackPath =>
        (IsGameListActive || IsHomeActive) && string.IsNullOrWhiteSpace(ActiveWallpaperPath)
            ? SelectedItem?.PrimaryScreenshotPath
            : null;

    /// <summary>
    /// Resolved wallpaper path for category selection view.
    /// Node-level wallpaper is only used when wallpaper fallback is enabled on the node.
    /// </summary>
    public string? ActiveCategoryWallpaperPath =>
        IsHomeActive
            ? SelectedHomeEntry?.Node?.PrimaryWallpaperAbsolutePath
            : IsCategorySelectionActive && SelectedCategory?.WallpaperFallbackEnabled == true
            ? SelectedCategory.PrimaryWallpaperAbsolutePath
            : null;

    /// <summary>
    /// Resolved video path for the currently selected item in context of the
    /// active node. Resolution order: item → node. Does not apply theme defaults
    /// </summary>
    public string? ActiveVideoPath =>
        ResolveArtworkForSelection(AssetType.Video);

    /// <summary>
    /// Resolved bezel artwork path for the currently selected item in context of the
    /// active node. Resolution order: item → node. Does not apply theme defaults.
    /// Updated with a short debounce to keep rapid list navigation smooth.
    /// </summary>
    public string? ActiveBezelPath { get; private set; }

    /// <summary>
    /// Resolved control panel artwork path for the currently selected item in context of the
    /// active node. Resolution order: item → node. Does not apply theme defaults
    /// </summary>
    public string? ActiveControlPanelPath =>
        ResolveArtworkForSelection(AssetType.ControlPanel);

    /// <summary>
    /// Helper that resolves artwork for the currently selected item using the standard
    /// item → node fallback order. Returns null if no game list or selection is active
    /// Theme-level defaults are intentionally not applied here to keep this ViewModel
    /// theme-agnostic. Themes can use ThemeProperties for additional fallbacks
    /// </summary>
    private string? ResolveArtworkForSelection(AssetType type)
    {
        if (IsHomeActive && SelectedHomeEntry?.Node is { } homeNode)
        {
            var relativePath = homeNode.GetPrimaryAssetPath(type);
            if (string.IsNullOrWhiteSpace(relativePath))
                return null;

            var absolutePath = AppPaths.ResolveDataPathInsideRootOrEmpty(relativePath);
            return string.IsNullOrWhiteSpace(absolutePath) ? null : absolutePath;
        }

        if ((!IsGameListActive && !IsHomeActive) || SelectedItem is null)
            return null;

        var node = GetActiveItemSourceNode();

        return AssetResolver.ResolveAssetPath(
            SelectedItem,
            node,
            type);
    }

    private static readonly AssetType[] NodeFallbackTypes =
    [
        AssetType.Logo,
        AssetType.Marquee
    ];

    private void ApplyNodeFallbackOverrides()
    {
        if (Items.Count == 0)
            return;

        var node = ThemeContextNode ?? CurrentNode;
        var fallbackByType = new Dictionary<AssetType, string?>(NodeFallbackTypes.Length);
        foreach (var type in NodeFallbackTypes)
        {
            var rel = node != null && node.IsFallbackEnabled(type)
                ? node.GetPrimaryAssetPath(type)
                : null;
            fallbackByType[type] = rel;
        }

        foreach (var item in Items)
        {
            foreach (var type in NodeFallbackTypes)
            {
                var hasItemAsset = item.Assets.Any(a => a.Type == type);
                var fallbackRel = fallbackByType[type];

                if (!hasItemAsset && !string.IsNullOrWhiteSpace(fallbackRel))
                {
                    item.SetActiveAsset(type, fallbackRel);
                }
                else
                {
                    item.ClearActiveAsset(type);
                }
            }
        }
    }

    private void ClearNodeFallbackOverrides(IEnumerable<MediaItem>? items)
    {
        if (items == null)
            return;

        foreach (var item in items)
        {
            foreach (var type in NodeFallbackTypes)
                item.ClearActiveAsset(type);
        }
    }
    
    public ICommand ForceExitCommand { get; }

    // Older themes use this name for the step-by-step Back action.
    public ICommand ExitBigModeCommand => BackCommand;

    public event Func<Task>? RequestClose;
    public event Func<MediaItem, Task>? RequestPlay;

    public BigModeViewModel(
        ObservableCollection<MediaNode> rootNodes,
        AppSettings settings,
        Theme theme,
        SoundEffectService soundEffectService,
        GamepadService gamepadService,
        IRetroAchievementsProgressService retroAchievementsProgressService,
        IRetroAchievementsBadgeService retroAchievementsBadgeService,
        ISteamAchievementsProgressService steamAchievementsProgressService,
        IErrorService errorService,
        bool parentalFilterActive = false,
        bool startOnHome = false,
        IGogAchievementsProgressService? gogAchievementsProgressService = null,
        IStoreAchievementImageCacheService? storeAchievementImageCacheService = null)
        : this(null, rootNodes, settings, theme, soundEffectService, gamepadService,
            retroAchievementsProgressService, retroAchievementsBadgeService, steamAchievementsProgressService,
            errorService, parentalFilterActive, startOnHome, gogAchievementsProgressService, storeAchievementImageCacheService)
    {
    }

    internal BigModeViewModel(
        IBigModePreviewOutput? previewOutput,
        ObservableCollection<MediaNode> rootNodes,
        AppSettings settings,
        Theme theme,
        SoundEffectService soundEffectService,
        GamepadService gamepadService,
        IRetroAchievementsProgressService retroAchievementsProgressService,
        IRetroAchievementsBadgeService retroAchievementsBadgeService,
        ISteamAchievementsProgressService steamAchievementsProgressService,
        IErrorService errorService,
        bool parentalFilterActive,
        bool startOnHome,
        IGogAchievementsProgressService? gogAchievementsProgressService,
        IStoreAchievementImageCacheService? storeAchievementImageCacheService,
        Action<BigModeViewModel>? takeOwnership = null)
    {
        _previewOutput = previewOutput;
        _rootNodes = rootNodes ?? throw new ArgumentNullException(nameof(rootNodes));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settings.KeyboardBindings ??= new KeyboardBindingSettings();
        _theme = theme ?? throw new ArgumentNullException(nameof(theme));
        _soundEffectService = soundEffectService ?? throw new ArgumentNullException(nameof(soundEffectService));
        _gamepadService = gamepadService ?? throw new ArgumentNullException(nameof(gamepadService));
        _errorService = errorService ?? throw new ArgumentNullException(nameof(errorService));
        _parentalFilterActive = parentalFilterActive;
        RetroAchievementsProgress = new RetroAchievementsProgressViewModel(
            _settings,
            retroAchievementsProgressService,
            retroAchievementsBadgeService,
            steamAchievementsProgressService,
            gogAchievementsProgressService,
            storeAchievementImageCacheService);
        // A constructor that throws cannot return its VM to the caller. The desktop
        // takes responsibility here, before the first event or native acquisition.
        takeOwnership?.Invoke(this);
        try
        {
            InitializeRetroAchievementsOverlay();
            InitializeSystemMenu();

            // Root = no node context -> default/root theme selection logic
            ThemeContextNode = null;

            // Keep some theme metadata available for bindings/debug overlays

            // Main preview capability based on the loaded theme (the host may further restrict this).
            CanShowVideo = _theme.PrimaryVideoEnabled;

            CategoryTitle = Strings.BigMode_MainMenu;

            // Determine the effective hardware decode mode from settings
            // Accepted values are implementation-defined; typical values are:
            //  - "none"  : always use software decoding (safest default)
            //  - "auto"  : let VLC/FFmpeg pick a suitable hardware backend
            //  - "vaapi" : force VAAPI on compatible Linux systems
            var hwMode = (_settings.VlcHardwareDecodeMode ?? "none").Trim().ToLowerInvariant();
            if (hwMode is not ("none" or "auto" or "vaapi"))
            {
                // Fallback for unknown/typo values to keep startup stable
                hwMode = "none";
            }

            // Linux-friendly VLC options:
            // --no-osd         : disable VLC overlays (file name, volume, etc.)
            // --avcodec-hw=...: hardware decode mode from settings (see above)
            // --quiet          : reduce console noise for normal runtime
            //
            // For detailed troubleshooting you can temporarily replace "--quiet" with
            // e.g. "--verbose=2" and/or set enableDebugLogs: true.
            string[] vlcOptions =
            [
                "--no-osd",
                $"--avcodec-hw={hwMode}",
                "--quiet"
            ];

            // Secondary channel uses an isolated LibVLC instance to avoid cross-player interference.
            string[] secondaryVlcOptions =
            [
                "--no-osd",
                "--no-audio",
                $"--avcodec-hw={hwMode}",
                "--quiet"
            ];

            // Video surfaces for callback rendering – main channel (A/B crossfade)
            _videoSurfaceA = CreateSurface(0);
            _videoSurfaceA.FrameReady += OnMainVideoFrameReadyA;

            _videoSurfaceB = CreateSurface(1);
            _videoSurfaceB.FrameReady += OnMainVideoFrameReadyB;

            // Second video channel
            _secondaryVideoSurface = CreateSurface(2);

            if (_previewOutput == null)
            {
                _libVlc = new LibVLC(enableDebugLogs: false, vlcOptions);
                _secondaryLibVlc = new LibVLC(enableDebugLogs: false, secondaryVlcOptions);
                InitializePlayer(out _mediaPlayerA, _libVlc, _videoSurfaceA, index: 0);
                InitializePlayer(out _mediaPlayerB, _libVlc, _videoSurfaceB, index: 1);
                InitializePlayer(out _secondaryPlayer, _secondaryLibVlc, _secondaryVideoSurface, index: 2);
                MediaPlayer = _mediaPlayerA;
            }

            ForceExitCommand = new AsyncRelayCommand(HardExitBigMode);

            // Subscribe to gamepad events (raised on SDL thread; handler methods must marshal if they touch UI state)
            _gamepadService.OnDirectionStateChanged += OnGamepadDirectionStateChanged;
            _gamepadService.OnSelect += OnGamepadSelect;
            _gamepadService.OnBack += OnGamepadBack;
            _gamepadService.OnDetails += OnGamepadDetails;
            _gamepadService.OnHome += OnGamepadHome;
            _gamepadService.OnSystemMenu += OnGamepadSystemMenu;
            _gamepadService.OnPageStateChanged += OnGamepadPageStateChanged;
            _gamepadService.OnAlphabet += OnGamepadAlphabet;
            _gamepadService.OnSearch += OnGamepadSearch;

            InitializeNavigation();

            InitializeHome(startOnHome);

            // Ensure counters are in a known state even if the restored state
            // did not activate a game list yet
            UpdateGameCounters();

            // After construction: prepare a possible background channel based on the current theme
            UpdateSecondaryBackgroundVideo();

            // Start attract-mode timer (if configured by the theme)
            InitializeAttractModeTimer();
        }
        catch when (takeOwnership == null)
        {
            // Standalone callers have no presentation owner to roll back construction.
            Dispose();
            throw;
        }
    }

    private LibVlcVideoSurface CreateSurface(int index)
    {
        void Report(ErrorReport report) => OnVideoSurfaceError(index, report);
        return _previewOutput?.CreateSurface(index, Report) ?? new LibVlcVideoSurface(Report, index);
    }

    private void ApplyRandomizedMedia(
        MediaNode node,
        IEnumerable<MediaItem> items)
    {
        var randomizeMedia = IsRandomizeMediaActive(node);

        foreach (var item in items)
        {
            ApplyRandomizedAsset(item, AssetType.Cover, randomizeMedia);
            ApplyRandomizedAsset(item, AssetType.Wallpaper, randomizeMedia);
            ApplyRandomizedAsset(item, AssetType.Video, randomizeMedia);
        }
    }

    private bool IsRandomizeMediaActive(MediaNode targetNode)
    {
        // The opened-node path is already indexed by the navigation session.
        var nodes = _navigation.EnteredNodes;
        for (var i = nodes.Count - 1; i >= 0; i--)
            if (nodes[i].RandomizeCovers is { } enabled) return enabled;
        return false;
    }

    private static void ApplyRandomizedAsset(
        MediaItem item,
        AssetType type,
        bool randomize)
    {
        // Eine möglicherweise ältere Auswahl aus Desktop oder BigMode entfernen.
        item.ClearActiveAsset(type);

        if (!randomize)
            return;

        var candidates = item.Assets
            .Where(asset =>
                asset.Type == type &&
                !string.IsNullOrWhiteSpace(asset.RelativePath))
            .ToList();

        // Bei null oder nur einer Variante ist kein Override erforderlich.
        if (candidates.Count <= 1)
            return;

        var selected = RandomHelper.PickRandom(candidates);
        if (selected != null)
            item.SetActiveAsset(type, selected.RelativePath);
    }

    // Assign the session slot before setup can fail. The normal worker teardown
    // also owns a partially configured player and its registered callbacks.
    private void InitializePlayer(out MediaPlayer slot, LibVLC libVlc, LibVlcVideoSurface surface, int index)
    {
        var player = new VlcPreviewPlayer(libVlc);
        slot = player;
        player.Volume = index == 2 ? 0 : 100;
        player.Scale = 0f; // Scale to fill the control.
        player.SetVideoFormatCallbacks(surface.VideoFormat, surface.VideoCleanup);
        player.SetVideoCallbacks(surface.VideoLock, surface.VideoUnlock, surface.VideoDisplay);
        player.AttachEvents(
            index == 2 ? () => OnSecondaryBackgroundEndReached(player) : () => OnPreviewEndReached(index, player),
            () => OnVideoEncounteredError(index, player));
    }

    private MediaPlayer CreateMediaPlayerForSurface(LibVLC libVlc, LibVlcVideoSurface surface, int index)
    {
        MediaPlayer? player = null;
        try
        {
            InitializePlayer(out player, libVlc, surface, index);
            return player;
        }
        catch
        {
            if (player != null)
                ReleaseVideoPlayer(index, player, null, "OnSetupFailure", disposePlayer: true);
            throw;
        }
    }

    /// <summary>
    /// Loads/updates the optional theme background video (secondary channel),
    /// using <see cref="Theme.SecondaryBackgroundVideoPath"/> resolved against <see cref="Theme.BasePath"/>
    /// </summary>
    private void UpdateSecondaryBackgroundVideo()
    {
        if (_disposed != 0)
            return;

        ExpectVideoStop(2);
        var player = _secondaryPlayer;
        var previousMedia = _secondaryBackgroundMedia;
        _secondaryBackgroundMedia = null;
        var stopped = previousMedia == null || ReleaseVideoPlayer(2, player, previousMedia, "SecondaryForUpdate");

        SecondaryVideoHasContent = false;
        SecondaryVideoIsPlaying = false;

        if (!stopped || !_theme.SecondaryVideoEnabled || player == null || _secondaryVideoSurface == null || _secondaryLibVlc == null)
            return;

        // Resolve theme folder + theme-defined relative path for background video
        try
        {
            var basePath = _theme.BasePath;
            var relative = _theme.SecondaryBackgroundVideoPath;

            if (string.IsNullOrWhiteSpace(basePath) || string.IsNullOrWhiteSpace(relative))
                return;

            if (!ThemePathResolver.TryResolveThemeAssetPath(basePath, relative, out var candidate))
                return;

            _secondaryVideoSurface.VideoPath = candidate;
            var media = new Media(_secondaryLibVlc, new Uri(candidate));
            _secondaryBackgroundMedia = media;
            player.Media = media;

            SecondaryVideoHasContent = true;

            // Do not start yet; only start once the view is marked as ready
        }
        catch (Exception ex)
        {
            var media = _secondaryBackgroundMedia;
            _secondaryBackgroundMedia = null;
            if (media != null)
                ReleaseVideoPlayer(2, player, media, "SecondaryForUpdate");
            _ = ReportVideoIssueAsync("Video.PlaybackFailed", "PrepareSecondary", 2, ex);
        }
    }

    /// <summary>
    /// Starts the prepared background video, if available and the view is ready
    /// </summary>
    private void EnsureSecondaryBackgroundPlayingIfReady()
    {
        if (_disposed != 0 || IsHomeActive || !_theme.SecondaryVideoEnabled || !_isViewReady || _isLaunching)
            return;

        if (!SecondaryVideoHasContent || _secondaryPlayer == null || _secondaryBackgroundMedia == null)
            return;

        try
        {
            if (!_secondaryPlayer.IsPlaying)
            {
                BeginVideoPlayback(2, _secondaryVideoSurface?.VideoPath,
                    System.Threading.Interlocked.Increment(ref _secondaryPlaybackGeneration));
                if (!_secondaryPlayer.Play())
                    _ = ReportVideoPlaybackFailureAsync(2, "PlaySecondary");
            }

            SecondaryVideoIsPlaying = true;
        }
        catch (Exception ex)
        {
            SecondaryVideoIsPlaying = false;
            _ = ReportVideoPlaybackFailureAsync(2, "StartSecondary", ex, requirePlaybackExpected: false);
        }
    }

    private void StopSecondaryBackgroundVideo()
    {
        ExpectVideoStop(2);
        try
        {
            // Keep the prepared Media assigned so playback can resume cheaply
            // after Home transitions or a tracked game session.
            _secondaryPlayer?.Stop();
        }
        catch (Exception ex)
        {
            // Background playback is best effort and must not block navigation or launching.
            _ = ReportVideoIssueAsync("Video.StopFailed", "StopSecondary", 2, ex);
        }

        SecondaryVideoIsPlaying = false;
    }

    private void OnSecondaryBackgroundEndReached(MediaPlayer player)
    {
        var generation = Volatile.Read(ref _videoPlaybackGenerations[2]);
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrentVideoCallback(2, player, generation) || IsHomeActive || !SecondaryVideoHasContent)
                return;

            var operation = "StopSecondaryLoop";
            ExpectVideoStop(2);
            try
            {
                player.Stop();
                operation = "LoopSecondary";
                BeginVideoPlayback(2, _secondaryVideoSurface?.VideoPath,
                    System.Threading.Interlocked.Increment(ref _secondaryPlaybackGeneration));
                if (!player.Play())
                    _ = ReportVideoPlaybackFailureAsync(2, operation);
                SecondaryVideoIsPlaying = true;
            }
            catch (Exception ex)
            {
                SecondaryVideoIsPlaying = false;
                if (operation == "StopSecondaryLoop")
                    _ = ReportVideoIssueAsync("Video.StopFailed", operation, 2, ex);
                else
                    _ = ReportVideoPlaybackFailureAsync(2, operation, ex);
            }
        }, DispatcherPriority.Background);
    }
    
    /// <summary>
    /// Updates game counters (TotalGames, CurrentGameNumber) based on the current
    /// game list and selection. Safe to call from any place that changes Items
    /// or SelectedItem, or toggles between category and game view
    /// </summary>
    private void UpdateGameCounters()
    {
        if (!IsGameListActive || Items.Count == 0)
        {
            TotalGames = 0;
            CurrentGameNumber = 0;
            return;
        }

        TotalGames = Items.Count;

        if (SelectedItem == null)
        {
            CurrentGameNumber = 0;
            return;
        }

        var index = SelectionIndexHelper.Resolve(Items, SelectedItem, SelectedItemIndex);
        CurrentGameNumber = index >= 0 ? index + 1 : 0;
    }

    private void UpdateCircularItems()
    {
        if (!_usesCircularItems) return;

        if (!IsGameListActive || Items.Count == 0)
        {
            CancelCircularLogoPreloads();
            if (_circularItems.Count > 0)
                _circularItems.ReplaceAll(Array.Empty<MediaItem>());
            return;
        }

        // Begin decoding the next edge logos before the collection change makes
        // a new item visible. Arcade can opt into this without adding background
        // image work to themes that do not use the circular logo rail.
        PreloadCircularLogos();

        CircularWindowHelper.SynchronizeCircularWindow(
            Items,
            SelectedItem,
            _circularWindowSize,
            _circularItems,
            SelectedItemIndex);
    }

    private void PreloadCircularLogos()
    {
        if (_disposed != 0 || IsHomeActive || !_usesCircularItems || _circularLogoPreloadCount <= 0 || !IsGameListActive || Items.Count == 0)
        {
            CancelCircularLogoPreloads();
            return;
        }

        var lookaheadItems = new List<MediaItem>(_circularLogoPreloadCount * 2);
        CircularWindowHelper.BuildCircularLookahead(
            Items,
            SelectedItem,
            _circularWindowSize,
            _circularLogoPreloadCount,
            lookaheadItems,
            SelectedItemIndex);

        var previous = _circularLogoPreloadCts;
        var current = new CancellationTokenSource();
        _circularLogoPreloadCts = current;
        foreach (var item in lookaheadItems)
            _ = AsyncImageHelper.PreloadLocalAsync(
                item.PrimaryLogoPath,
                decodeWidth: 256,
                useSerialDecode: true,
                cancellationToken: current.Token);
        // Join overlapping requests first, so cancellation never abandons a
        // shared decode that the new lookahead (or a visible image) still needs.
        previous?.Cancel();
        previous?.Dispose();
    }

    private void CancelCircularLogoPreloads()
    {
        _circularLogoPreloadCts?.Cancel();
        _circularLogoPreloadCts?.Dispose();
        _circularLogoPreloadCts = null;
    }

    private void UpdateWheelItems()
    {
        if (!_usesWheelItems) return;

        var selectedIndex = CircularWindowHelper.SynchronizeRepeatingCircularWindow(
            Items,
            SelectedItem,
            _circularWindowSize,
            MinimumRepeatingWheelItemCount,
            _wheelItems,
            SelectedItemIndex);

        if (_wheelSelectedItemIndex == selectedIndex)
            OnPropertyChanged(nameof(WheelSelectedItemIndex));
        else
            WheelSelectedItemIndex = selectedIndex;
    }

    private void UpdateWheelCategories()
    {
        if (!_usesWheelCategories) return;

        var selectedIndex = CircularWindowHelper.SynchronizeRepeatingCircularWindow(
            CurrentCategories,
            SelectedCategory,
            _circularWindowSize,
            MinimumRepeatingWheelItemCount,
            _wheelCategories,
            SelectedCategoryIndex);

        if (_wheelSelectedCategoryIndex == selectedIndex)
            OnPropertyChanged(nameof(WheelSelectedCategoryIndex));
        else
            WheelSelectedCategoryIndex = selectedIndex;
    }
    
    /// <summary>
    /// Updates the active theme at runtime
    /// The host is responsible for swapping the view and calling NotifyViewReady() afterwards
    /// </summary>
    public void UpdateTheme(Theme newTheme)
    {
        if (_disposed != 0)
            return;

        _theme = newTheme ?? throw new ArgumentNullException(nameof(newTheme));
        ClearGridNavigation(owner: null);
        ResetThemeWindowUsage();
        OnPropertyChanged(nameof(NavigationPresentation));
        OnPropertyChanged(nameof(ShowHostNavigation));

        // When a new theme view is loaded, the VideoView attachment state becomes invalid
        // Wait for the next NotifyViewReady() call before starting preview playback
        _isViewReady = false;

        StopVideo();

        // Update main preview capability (host may still disable it).
        CanShowVideo = _theme.PrimaryVideoEnabled;
        
        // Theme swap may change how many items are visible or how they are
        // interpreted by the theme; keep counters consistent
        UpdateGameCounters();
        
        // Background video for the new theme
        UpdateSecondaryBackgroundVideo();
        
        // Re-evaluate attract-mode configuration for the new theme
        InitializeAttractModeTimer();
    }
}
