using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.GameSystems;

namespace Retromind.ViewModels;

/// <summary>
/// ViewModel for configuring a <see cref="MediaNode"/>.
/// Supports editing metadata, default emulator selection, theme binding, and node-level assets (cover/logo/wallpaper/video).
/// </summary>
public partial class NodeSettingsViewModel : ViewModelBase
{
    // Sentinel: "inherit / no default emulator".
    // We avoid null-suppression on Id by using an empty string.
    private const string InheritEmulatorId = "";

    private readonly MediaNode _node;
    private readonly ObservableCollection<MediaNode> _rootNodes;
    private readonly AppSettings _settings;
    private string? _inheritedWrappersSourceName;
    private string? _inheritedEnvironmentOverridesSourceName;

    /// <summary>
    /// Central file management service used to import/copy node artwork
    /// into the portable library structure (same conventions as media items).
    /// </summary>
    private readonly FileManagementService _fileService;
    private readonly IErrorService _errorService;
    internal NodeAssetOperationResult? LastNodeAssetOperation { get; private set; }
    internal NodeAssetFileOperations? AssetFileOperations { get; set; }
    private bool _nodeAssetRecoveryRequired;
    private readonly Func<string, Task<bool>>? _confirmDialogAsync;
    private readonly Dictionary<AssetType, string?> _initialNodeAssetPaths = new();
    private readonly Dictionary<AssetType, string> _pendingNodeImports = new();
    private bool _isInitializing = true;

    private enum NodeAssetEditKind
    {
        Preserve,
        Clear,
        Reference,
        Import
    }

    private sealed record NodeAssetEdit(
        AssetType Type,
        NodeAssetEditKind Kind,
        string? Value);

    /// <summary>
    /// Logical path from the root node down to this node.
    /// Used by FileManagementService to determine the target folder
    /// for node-level assets (e.g. ["Games", "SNES"]).
    /// </summary>
    private readonly List<string> _nodePath;
    
    public ObservableCollection<SystemThemeOption> AvailableSystemThemes { get; } = new();
    
    [ObservableProperty]
    private SystemThemeOption? _selectedSystemTheme;
    private bool _systemThemeChanged;
    
    public ObservableCollection<EmulatorConfig> AvailableEmulators { get; } = new();
    public ObservableCollection<string> AvailableThemes { get; } = new();
    public ObservableCollection<GameSystemSelectionOption> AvailableGameSystems { get; } = new();

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _description = string.Empty;

    [ObservableProperty] private bool? _randomizeCovers;
    [ObservableProperty] private bool? _randomizeMusic;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaveError))]
    private string? _saveErrorMessage;

    public bool HasSaveError => !string.IsNullOrWhiteSpace(SaveErrorMessage);

    [ObservableProperty]
    private bool _isSaving;

    [ObservableProperty] private string _nameValidationMessage = string.Empty;
    [ObservableProperty] private string _nameSuggestion = string.Empty;
    [ObservableProperty] private bool _isNameValid = true;

    public bool HasNameValidationMessage => !string.IsNullOrWhiteSpace(NameValidationMessage);
    public bool HasNameSuggestion => !string.IsNullOrWhiteSpace(NameSuggestion);
    public string NameSuggestionText =>
        string.IsNullOrWhiteSpace(NameSuggestion)
            ? string.Empty
            : string.Format(Strings.Dialog_NamePrompt_SuggestionFormat, NameSuggestion);

    [ObservableProperty] private EmulatorConfig? _selectedEmulator;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGameSystemInherited))]
    private GameSystemSelectionOption? _selectedGameSystem;

    [ObservableProperty] private string? _selectedTheme;
    private string? _initialThemeSelection;

    [ObservableProperty] private bool _applyDefaultEmulatorToExistingItems;
    [ObservableProperty] private bool _applyDefaultEmulatorIncludeChildren;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasApplyDefaultEmulatorMessage))]
    private string? _applyDefaultEmulatorMessage;

    public bool IsNonDefaultThemeSelected =>
        !string.IsNullOrWhiteSpace(SelectedTheme) &&
        !string.Equals(
            SelectedTheme,
            ThemeDiscovery.DefaultThemePath,
            StringComparison.OrdinalIgnoreCase);

    private string? _inheritedEmulatorName;
    private string? _inheritedEmulatorSourceName;

    public bool IsEmulatorInherited => SelectedEmulator?.Id == InheritEmulatorId;
    public bool IsGameSystemInherited => SelectedGameSystem?.Id == null;

    public string GameSystemLabel =>
        T("GameSystem_NodeLabel", "Game system for game identification");

    public string LaunchOptionsTabTitle =>
        T("EditMedia.Tab_LaunchOptions", "Launch options");

    public string GameSystemHint => T(
        "GameSystem_Hint",
        "Technical assignment for integrations such as RetroAchievements and ScreenScraper. It does not change Platform metadata or the configured emulator.");

    public string SystemThemeAssignmentHint => T(
        "NodeSettings.SystemThemeAssignmentHint",
        "The BigMode theme controls the view when you open this category. The system theme controls its preview when the parent level uses System Navigator or System Showcase.");

    public string InheritedGameSystemInfo { get; private set; } = string.Empty;

    public string InheritedEmulatorInfo
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_inheritedEmulatorName))
                return Strings.NodeSettings_InheritedEmulatorNone;

            return string.Format(
                Strings.NodeSettings_InheritedEmulatorInfoFormat,
                _inheritedEmulatorName,
                _inheritedEmulatorSourceName);
        }
    }
    
    // Node-level artwork for BigMode / System themes
    [ObservableProperty] private string? _nodeLogoPath;
    [ObservableProperty] private string? _nodeWallpaperPath;
    [ObservableProperty] private string? _nodeVideoPath;
    [ObservableProperty] private string? _nodeMarqueePath;

    [ObservableProperty] private bool _nodeLogoFallbackEnabled = false;
    [ObservableProperty] private bool _nodeWallpaperFallbackEnabled = false;
    [ObservableProperty] private bool _nodeVideoFallbackEnabled = false;
    [ObservableProperty] private bool _nodeMarqueeFallbackEnabled = false;
    [ObservableProperty] private bool _parentalProtectionEnabled;
    private bool _initialParentalProtectionEnabled;

    public string? NodeLogoPreviewPath => ResolvePreviewPath(AssetType.Logo, NodeLogoPath);
    public string? NodeWallpaperPreviewPath => ResolvePreviewPath(AssetType.Wallpaper, NodeWallpaperPath);
    public string? NodeMarqueePreviewPath => ResolvePreviewPath(AssetType.Marquee, NodeMarqueePath);
    public string ParentalProtectionSectionTitle => T("NodeSettings_Parental_Title", "Parental control");
    public string ParentalProtectionHint => T("NodeSettings_Parental_Hint", "If enabled, all items in this node and child nodes are protected.");
    public string ParentalProtectionToggleText =>
        ParentalProtectionEnabled
            ? T("NodeSettings_Parental_StateOn", "Parental protection is enabled")
            : T("NodeSettings_Parental_StateOff", "Parental protection is disabled");
    partial void OnSelectedThemeChanged(string? value)
    {
        OnPropertyChanged(nameof(IsNonDefaultThemeSelected));
    }

    partial void OnSelectedEmulatorChanged(EmulatorConfig? value)
    {
        OnPropertyChanged(nameof(IsEmulatorInherited));
        OnPropertyChanged(nameof(InheritedEmulatorInfo));
        OnPropertyChanged(nameof(CanApplyDefaultEmulator));

        if (!CanApplyDefaultEmulator)
            ApplyDefaultEmulatorToExistingItems = false;

        ApplyDefaultEmulatorMessage = null;
    }

    partial void OnApplyDefaultEmulatorToExistingItemsChanged(bool value)
    {
        if (!value)
            ApplyDefaultEmulatorIncludeChildren = false;

        ApplyDefaultEmulatorMessage = null;
    }

    partial void OnApplyDefaultEmulatorIncludeChildrenChanged(bool value)
    {
        ApplyDefaultEmulatorMessage = null;
    }

    partial void OnNodeLogoPathChanged(string? value)
        => OnPropertyChanged(nameof(NodeLogoPreviewPath));

    partial void OnNodeWallpaperPathChanged(string? value)
        => OnPropertyChanged(nameof(NodeWallpaperPreviewPath));

    partial void OnNodeMarqueePathChanged(string? value)
        => OnPropertyChanged(nameof(NodeMarqueePreviewPath));

    partial void OnParentalProtectionEnabledChanged(bool value)
        => OnPropertyChanged(nameof(ParentalProtectionToggleText));

    partial void OnNameChanged(string value)
    {
        if (_isInitializing)
            return;

        ValidateName();
    }

    partial void OnNameValidationMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasNameValidationMessage));
    }

    partial void OnNameSuggestionChanged(string value)
    {
        OnPropertyChanged(nameof(HasNameSuggestion));
        OnPropertyChanged(nameof(NameSuggestionText));
        UseNameSuggestionCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsNameValidChanged(bool value)
    {
        SaveCommand.NotifyCanExecuteChanged();
    }

    
    public IAsyncRelayCommand SaveCommand { get; }
    public ShelfPackagingEditor? ShelfEditor { get; internal set; }

    partial void OnSelectedGameSystemChanged(GameSystemSelectionOption? value) => ShelfEditor?.Refresh();
    public IRelayCommand CancelCommand { get; }
    public IRelayCommand ClearThemeCommand { get; }
    public IRelayCommand UseNameSuggestionCommand { get; }

    /// <summary>
    /// Signals the view to close (true = saved, false = cancelled).
    /// </summary>
    public event Action<bool>? RequestClose;

    public enum WrapperMode
    {
        Inherit,
        None,
        Override
    }

    public enum EnvironmentOverrideState
    {
        Inherit,
        None,
        Override
    }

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
            => new LaunchWrapper { Path = Path?.Trim() ?? string.Empty, Args = string.IsNullOrWhiteSpace(Args) ? null : Args };
    }

    public sealed partial class EnvVarRow : ObservableObject
    {
        [ObservableProperty] private string _key = string.Empty;
        [ObservableProperty] private string _value = string.Empty;
    }

    [ObservableProperty]
    private WrapperMode _nativeWrapperMode = WrapperMode.Inherit;

    public ObservableCollection<LaunchWrapperRow> NativeWrappers { get; } = new();
    public ObservableCollection<LaunchWrapperRow> InheritedWrappers { get; } = new();

    [ObservableProperty]
    private EnvironmentOverrideState _environmentOverrideMode = EnvironmentOverrideState.Inherit;

    public ObservableCollection<EnvVarRow> EnvironmentOverrides { get; } = new();
    public ObservableCollection<EnvVarRow> InheritedEnvironmentOverrides { get; } = new();

    public bool HasInheritedWrappers => InheritedWrappers.Count > 0;

    public string InheritedWrappersInfo
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_inheritedWrappersSourceName))
                return Strings.NodeSettings_InheritedWrappersNone;

            if (InheritedWrappers.Count == 0)
                return string.Format(Strings.NodeSettings_InheritedWrappersEmptyFormat, _inheritedWrappersSourceName);

            return string.Format(
                Strings.NodeSettings_InheritedWrappersInfoFormat,
                _inheritedWrappersSourceName,
                InheritedWrappers.Count);
        }
    }

    public bool HasInheritedEnvironmentOverrides => InheritedEnvironmentOverrides.Count > 0;

    public bool CanApplyDefaultEmulator => ResolveEffectiveDefaultEmulatorId() != null;

    public bool HasApplyDefaultEmulatorMessage => !string.IsNullOrWhiteSpace(ApplyDefaultEmulatorMessage);

    public string InheritedEnvironmentOverridesInfo
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_inheritedEnvironmentOverridesSourceName))
                return Strings.NodeSettings_InheritedEnvNone;

            if (InheritedEnvironmentOverrides.Count == 0)
                return string.Format(Strings.NodeSettings_InheritedEnvEmptyFormat, _inheritedEnvironmentOverridesSourceName);

            return string.Format(Strings.NodeSettings_InheritedEnvInfoFormat,
                _inheritedEnvironmentOverridesSourceName,
                InheritedEnvironmentOverrides.Count);
        }
    }

    public IRelayCommand AddNativeWrapperCommand { get; }
    public IRelayCommand<LaunchWrapperRow?> RemoveNativeWrapperCommand { get; }
    public IRelayCommand<LaunchWrapperRow?> MoveNativeWrapperUpCommand { get; }
    public IRelayCommand<LaunchWrapperRow?> MoveNativeWrapperDownCommand { get; }

    public IRelayCommand AddEnvironmentOverrideCommand { get; }
    public IRelayCommand<EnvVarRow?> RemoveEnvironmentOverrideCommand { get; }

    public NodeSettingsViewModel(
        MediaNode node,
        ObservableCollection<MediaNode> rootNodes,
        AppSettings settings,
        FileManagementService fileService,
        List<string> nodePath,
        IErrorService errorService,
        Func<string, Task<bool>>? confirmDialogAsync = null)
    {
        _node = node ?? throw new ArgumentNullException(nameof(node));
        _rootNodes = rootNodes ?? throw new ArgumentNullException(nameof(rootNodes));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _fileService = fileService ?? throw new ArgumentNullException(nameof(fileService));
        _errorService = errorService ?? throw new ArgumentNullException(nameof(errorService));
        _nodePath = nodePath ?? throw new ArgumentNullException(nameof(nodePath));
        _confirmDialogAsync = confirmDialogAsync;

        InitializeFromNode();
        InitializeEmulators();
        ResolveInheritedEmulatorInfo();
        InitializeGameSystems();
        ResolveInheritedGameSystemInfo();
        ResolveInheritedWrappers();
        ResolveInheritedEnvironmentOverrides();
        LoadAvailableThemes();
        LoadSystemThemes();
        InitializeSystemThemeSelection();

        _initialThemeSelection = ThemeDiscovery.ResolveThemeSelection(AvailableThemes, _node.ThemePath);
        SelectedTheme = _initialThemeSelection;

        SaveCommand = new AsyncRelayCommand(SaveAsync, CanSave);
        CancelCommand = new RelayCommand(() => RequestClose?.Invoke(false));
        ClearThemeCommand = new RelayCommand(() => SelectedTheme = ThemeDiscovery.DefaultThemePath);
        UseNameSuggestionCommand = new RelayCommand(ApplyNameSuggestion, () => HasNameSuggestion);

        AddNativeWrapperCommand = new RelayCommand(AddNativeWrapper);
        RemoveNativeWrapperCommand = new RelayCommand<LaunchWrapperRow?>(RemoveNativeWrapper);
        MoveNativeWrapperUpCommand = new RelayCommand<LaunchWrapperRow?>(
            MoveNativeWrapperUp,
            row => row != null && NativeWrappers.IndexOf(row) > 0);

        MoveNativeWrapperDownCommand = new RelayCommand<LaunchWrapperRow?>(
            MoveNativeWrapperDown,
            row => row != null && NativeWrappers.IndexOf(row) >= 0 && NativeWrappers.IndexOf(row) < NativeWrappers.Count - 1);

        NativeWrappers.CollectionChanged += (_, __) =>
        {
            MoveNativeWrapperUpCommand.NotifyCanExecuteChanged();
            MoveNativeWrapperDownCommand.NotifyCanExecuteChanged();
        };

        AddEnvironmentOverrideCommand = new RelayCommand(AddEnvironmentOverride);
        RemoveEnvironmentOverrideCommand = new RelayCommand<EnvVarRow?>(RemoveEnvironmentOverride);

        InitializeNativeWrapperUiFromNode();
        InitializeEnvironmentOverridesFromNode();
        
        // Update once after initialization
        MoveNativeWrapperUpCommand.NotifyCanExecuteChanged();
        MoveNativeWrapperDownCommand.NotifyCanExecuteChanged();

        _isInitializing = false;
        ValidateName();
    }

    /// <summary>
    /// Stages a node-level asset (Logo/Wallpaper/Video) for import on Save.
    /// Returns its source path for immediate preview, or null when the source is unavailable.
    /// </summary>
    public Task<string?> ImportNodeAssetAsync(string sourceFilePath, AssetType type)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
            return Task.FromResult<string?>(null);

        _pendingNodeImports[type] = sourceFilePath;
        return Task.FromResult<string?>(sourceFilePath);
    }
    
    private void LoadSystemThemes()
    {
        AvailableSystemThemes.Clear();
        foreach (var opt in SystemThemeDiscovery.GetAvailableSystemThemes())
        {
            AvailableSystemThemes.Add(opt);
        }
    }

    private void InitializeSystemThemeSelection()
    {
        var id = _node.SystemPreviewThemeId;

        if (string.IsNullOrWhiteSpace(id))
        {
            SelectedSystemTheme = AvailableSystemThemes.FirstOrDefault(o =>
                FileSystemPathIdentity.Equals(o.Id, SystemThemeDiscovery.DefaultThemeId));
            return;
        }

        SelectedSystemTheme = AvailableSystemThemes.FirstOrDefault(o => FileSystemPathIdentity.Equals(o.Id, id));
        if (SelectedSystemTheme == null)
        {
            // A portable theme directory may be temporarily unavailable.
            // Keep the unresolved selection available until the user replaces it.
            var unavailable = new SystemThemeOption { Id = id, DisplayName = id };
            AvailableSystemThemes.Add(unavailable);
            SelectedSystemTheme = unavailable;
        }
    }

    partial void OnSelectedSystemThemeChanged(SystemThemeOption? value)
    {
        if (!_isInitializing && value != null)
            _systemThemeChanged = true;
    }

    public bool IsNativeWrapperInherit
    {
        get => NativeWrapperMode == WrapperMode.Inherit;
        set
        {
            if (!value) return;
            NativeWrapperMode = WrapperMode.Inherit;
        }
    }

    public bool IsNativeWrapperNone
    {
        get => NativeWrapperMode == WrapperMode.None;
        set
        {
            if (!value) return;
            NativeWrapperMode = WrapperMode.None;
        }
    }

    public bool IsNativeWrapperOverride
    {
        get => NativeWrapperMode == WrapperMode.Override;
        set
        {
            if (!value) return;
            NativeWrapperMode = WrapperMode.Override;
        }
    }

    public bool IsEnvironmentOverrideInherit
    {
        get => EnvironmentOverrideMode == EnvironmentOverrideState.Inherit;
        set
        {
            if (!value) return;
            EnvironmentOverrideMode = EnvironmentOverrideState.Inherit;
        }
    }

    public bool IsEnvironmentOverrideNone
    {
        get => EnvironmentOverrideMode == EnvironmentOverrideState.None;
        set
        {
            if (!value) return;
            EnvironmentOverrideMode = EnvironmentOverrideState.None;
        }
    }

    public bool IsEnvironmentOverrideOverride
    {
        get => EnvironmentOverrideMode == EnvironmentOverrideState.Override;
        set
        {
            if (!value) return;
            EnvironmentOverrideMode = EnvironmentOverrideState.Override;
        }
    }
    
    private void InitializeNativeWrapperUiFromNode()
    {
        NativeWrappers.Clear();

        if (_node.NativeWrappersOverride == null)
        {
            NativeWrapperMode = WrapperMode.Inherit;
            return;
        }

        if (_node.NativeWrappersOverride.Count == 0)
        {
            NativeWrapperMode = WrapperMode.None;
            return;
        }

        NativeWrapperMode = WrapperMode.Override;
        foreach (var w in _node.NativeWrappersOverride)
            NativeWrappers.Add(new LaunchWrapperRow(w));
    }

    private void ResolveInheritedWrappers()
    {
        InheritedWrappers.Clear();
        _inheritedWrappersSourceName = null;

        var chain = PathHelper.GetNodeChain(_node, _rootNodes);
        if (chain.Count <= 1)
        {
            OnPropertyChanged(nameof(HasInheritedWrappers));
            OnPropertyChanged(nameof(InheritedWrappersInfo));
            return;
        }

        for (var i = chain.Count - 2; i >= 0; i--)
        {
            var parent = chain[i];
            if (parent.NativeWrappersOverride == null)
                continue;

            _inheritedWrappersSourceName = parent.Name;

            foreach (var wrapper in parent.NativeWrappersOverride)
                InheritedWrappers.Add(new LaunchWrapperRow(wrapper));

            break;
        }

        OnPropertyChanged(nameof(HasInheritedWrappers));
        OnPropertyChanged(nameof(InheritedWrappersInfo));
    }

    // Keep RadioButtons and IsVisible in sync if NativeWrapperMode changes in code (e.g. InitializeNativeWrapperUiFromNode)
    partial void OnNativeWrapperModeChanged(WrapperMode value)
    {
        OnPropertyChanged(nameof(IsNativeWrapperInherit));
        OnPropertyChanged(nameof(IsNativeWrapperNone));
        OnPropertyChanged(nameof(IsNativeWrapperOverride));

        if (value == WrapperMode.Override &&
            NativeWrappers.Count == 0 &&
            InheritedWrappers.Count > 0)
        {
            foreach (var wrapper in InheritedWrappers)
                NativeWrappers.Add(new LaunchWrapperRow(wrapper.ToModel()));
        }
    }
    
    private void AddNativeWrapper()
    {
        NativeWrappers.Add(new LaunchWrapperRow());
        MoveNativeWrapperUpCommand.NotifyCanExecuteChanged();
        MoveNativeWrapperDownCommand.NotifyCanExecuteChanged();
    }

    private void RemoveNativeWrapper(LaunchWrapperRow? row)
    {
        if (row == null) return;
        NativeWrappers.Remove(row);
        MoveNativeWrapperUpCommand.NotifyCanExecuteChanged();
        MoveNativeWrapperDownCommand.NotifyCanExecuteChanged();
    }

    private void MoveNativeWrapperUp(LaunchWrapperRow? row)
    {
        if (row == null) return;
        var idx = NativeWrappers.IndexOf(row);
        if (idx <= 0) return;
        NativeWrappers.Move(idx, idx - 1);
        MoveNativeWrapperUpCommand.NotifyCanExecuteChanged();
        MoveNativeWrapperDownCommand.NotifyCanExecuteChanged();
    }

    private void MoveNativeWrapperDown(LaunchWrapperRow? row)
    {
        if (row == null) return;
        var idx = NativeWrappers.IndexOf(row);
        if (idx < 0 || idx >= NativeWrappers.Count - 1) return;
        NativeWrappers.Move(idx, idx + 1);
        MoveNativeWrapperUpCommand.NotifyCanExecuteChanged();
        MoveNativeWrapperDownCommand.NotifyCanExecuteChanged();
    }

    private void InitializeEnvironmentOverridesFromNode()
    {
        EnvironmentOverrides.Clear();

        if (_node.EnvironmentOverrides == null)
        {
            EnvironmentOverrideMode = EnvironmentOverrideState.Inherit;
            return;
        }

        if (_node.EnvironmentOverrides.Count == 0)
        {
            EnvironmentOverrideMode = EnvironmentOverrideState.None;
            return;
        }

        EnvironmentOverrideMode = EnvironmentOverrideState.Override;
        foreach (var kv in _node.EnvironmentOverrides)
        {
            EnvironmentOverrides.Add(new EnvVarRow
            {
                Key = kv.Key,
                Value = kv.Value
            });
        }
    }

    private void ResolveInheritedEnvironmentOverrides()
    {
        InheritedEnvironmentOverrides.Clear();
        _inheritedEnvironmentOverridesSourceName = null;

        var chain = PathHelper.GetNodeChain(_node, _rootNodes);
        if (chain.Count <= 1)
        {
            OnPropertyChanged(nameof(HasInheritedEnvironmentOverrides));
            OnPropertyChanged(nameof(InheritedEnvironmentOverridesInfo));
            return;
        }

        for (var i = chain.Count - 2; i >= 0; i--)
        {
            var parent = chain[i];
            if (parent.EnvironmentOverrides == null)
                continue;

            _inheritedEnvironmentOverridesSourceName = parent.Name;

            foreach (var kv in parent.EnvironmentOverrides)
            {
                InheritedEnvironmentOverrides.Add(new EnvVarRow
                {
                    Key = kv.Key,
                    Value = kv.Value
                });
            }

            break;
        }

        OnPropertyChanged(nameof(HasInheritedEnvironmentOverrides));
        OnPropertyChanged(nameof(InheritedEnvironmentOverridesInfo));
    }

    partial void OnEnvironmentOverrideModeChanged(EnvironmentOverrideState value)
    {
        OnPropertyChanged(nameof(IsEnvironmentOverrideInherit));
        OnPropertyChanged(nameof(IsEnvironmentOverrideNone));
        OnPropertyChanged(nameof(IsEnvironmentOverrideOverride));

        if (value == EnvironmentOverrideState.Override &&
            EnvironmentOverrides.Count == 0 &&
            InheritedEnvironmentOverrides.Count > 0)
        {
            foreach (var row in InheritedEnvironmentOverrides)
            {
                EnvironmentOverrides.Add(new EnvVarRow
                {
                    Key = row.Key,
                    Value = row.Value
                });
            }
        }
    }

    private void AddEnvironmentOverride()
    {
        EnvironmentOverrides.Add(new EnvVarRow());
    }

    private void RemoveEnvironmentOverride(EnvVarRow? row)
    {
        if (row == null) return;
        EnvironmentOverrides.Remove(row);
    }
    
    private void InitializeFromNode()
    {
        Name = _node.Name;
        Description = _node.Description;

        RandomizeCovers = _node.RandomizeCovers;
        RandomizeMusic = _node.RandomizeMusic;
        
        // Initialize node-level artwork from existing assets (if any)
        NodeLogoPath = _node.PrimaryLogoPath;
        NodeWallpaperPath = _node.PrimaryWallpaperPath;
        NodeVideoPath = _node.PrimaryVideoPath;
        NodeMarqueePath = _node.PrimaryMarqueePath;

        _initialNodeAssetPaths[AssetType.Logo] = NodeLogoPath;
        _initialNodeAssetPaths[AssetType.Wallpaper] = NodeWallpaperPath;
        _initialNodeAssetPaths[AssetType.Video] = NodeVideoPath;
        _initialNodeAssetPaths[AssetType.Marquee] = NodeMarqueePath;

        NodeLogoFallbackEnabled = _node.LogoFallbackEnabled;
        NodeWallpaperFallbackEnabled = _node.WallpaperFallbackEnabled;
        NodeVideoFallbackEnabled = _node.VideoFallbackEnabled;
        NodeMarqueeFallbackEnabled = _node.MarqueeFallbackEnabled;

        ParentalProtectionEnabled = ParentalControlHelper.IsNodeEffectivelyProtected(_node);
        _initialParentalProtectionEnabled = ParentalProtectionEnabled;
    }

    private void InitializeEmulators()
    {
        AvailableEmulators.Clear();

        AvailableEmulators.Add(new EmulatorConfig
        {
            Id = InheritEmulatorId,
            Name = Strings.Profile_NoDefaultInherit
        });

        foreach (var emu in _settings.Emulators)
            AvailableEmulators.Add(emu);

        if (!string.IsNullOrWhiteSpace(_node.DefaultEmulatorId))
        {
            SelectedEmulator = AvailableEmulators.FirstOrDefault(e => e.Id == _node.DefaultEmulatorId);
        }

        SelectedEmulator ??= AvailableEmulators.FirstOrDefault();
    }

    private void InitializeGameSystems()
    {
        AvailableGameSystems.Clear();
        foreach (var option in GameSystemSelectionOption.Create(
                     T("GameSystem_InheritFromParent", "Inherit from parent folder"),
                     _node.GameSystemId))
        {
            AvailableGameSystems.Add(option);
        }

        SelectedGameSystem = GameSystemSelectionOption.Find(
                                 AvailableGameSystems,
                                 _node.GameSystemId)
                             ?? AvailableGameSystems.FirstOrDefault();
    }

    private void ResolveInheritedGameSystemInfo()
    {
        var chain = PathHelper.GetNodeChain(_node, _rootNodes, matchById: true);
        for (var i = chain.Count - 2; i >= 0; i--)
        {
            var systemId = GameSystemCatalog.NormalizeId(chain[i].GameSystemId);
            if (systemId == null)
                continue;

            var systemName = GameSystemCatalog.Find(systemId)?.DisplayName ?? systemId;
            InheritedGameSystemInfo = string.Format(
                T("GameSystem_InheritedFormat", "Inherited: {0} (from {1})"),
                systemName,
                chain[i].Name);
            OnPropertyChanged(nameof(InheritedGameSystemInfo));
            return;
        }

        InheritedGameSystemInfo = T(
            "GameSystem_InheritedNone",
            "No game system is inherited.");
        OnPropertyChanged(nameof(InheritedGameSystemInfo));
    }

    private void ResolveInheritedEmulatorInfo()
    {
        _inheritedEmulatorName = null;
        _inheritedEmulatorSourceName = null;

        var chain = PathHelper.GetNodeChain(_node, _rootNodes);
        if (chain.Count <= 1)
            return;

        for (var i = chain.Count - 2; i >= 0; i--)
        {
            var parent = chain[i];
            if (string.IsNullOrWhiteSpace(parent.DefaultEmulatorId))
                continue;

            var emulator = _settings.Emulators.FirstOrDefault(e => e.Id == parent.DefaultEmulatorId);
            _inheritedEmulatorName = emulator?.Name ?? parent.DefaultEmulatorId;
            _inheritedEmulatorSourceName = parent.Name;
            break;
        }

        OnPropertyChanged(nameof(InheritedEmulatorInfo));
    }

    private string? ResolveEffectiveDefaultEmulatorId()
    {
        if (SelectedEmulator != null &&
            !string.IsNullOrWhiteSpace(SelectedEmulator.Id) &&
            SelectedEmulator.Id != InheritEmulatorId)
        {
            return SelectedEmulator.Id;
        }

        var chain = PathHelper.GetNodeChain(_node, _rootNodes);
        if (chain.Count <= 1)
            return null;

        for (var i = chain.Count - 2; i >= 0; i--)
        {
            var parent = chain[i];
            if (!string.IsNullOrWhiteSpace(parent.DefaultEmulatorId))
                return parent.DefaultEmulatorId;
        }

        return null;
    }

    private static bool IsEligibleForDefaultEmulatorApply(MediaItem item)
    {
        if (item.MediaType != MediaType.Native)
            return false;

        if (!string.IsNullOrWhiteSpace(item.EmulatorId))
            return false;

        if (!string.IsNullOrWhiteSpace(item.LauncherPath))
            return false;

        if (!string.IsNullOrWhiteSpace(item.LauncherArgs))
            return false;

        return true;
    }

    private static void ApplyDefaultEmulatorToItem(MediaItem item)
    {
        item.MediaType = MediaType.Emulator;
        item.EmulatorId = null;
        item.LauncherPath = null;
    }

    private static List<MediaItem> CollectEligibleItemsForDefaultEmulator(
        MediaNode node,
        bool includeChildren)
    {
        var items = new List<MediaItem>();

        void Walk(MediaNode current)
        {
            foreach (var item in current.Items)
            {
                if (IsEligibleForDefaultEmulatorApply(item))
                    items.Add(item);
            }

            if (!includeChildren)
                return;

            foreach (var child in current.Children)
                Walk(child);
        }

        Walk(node);
        return items;
    }

    private void LoadAvailableThemes()
    {
        AvailableThemes.Clear();
        foreach (var themePath in ThemeDiscovery.GetAvailableThemePaths())
            AvailableThemes.Add(themePath);
    }

    private string? ResolvePreviewPath(AssetType type, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        if (_pendingNodeImports.TryGetValue(type, out var pendingSource) &&
            string.Equals(path, pendingSource, StringComparison.Ordinal) &&
            File.Exists(pendingSource))
        {
            return pendingSource;
        }

        var fullPath = AppPaths.ResolveDataPathInsideRootOrEmpty(path);
        return string.IsNullOrWhiteSpace(fullPath) ? null : fullPath;
    }

    private List<NodeAssetEdit> CaptureNodeAssetEdits()
    {
        return new List<NodeAssetEdit>
        {
            CaptureNodeAssetEdit(AssetType.Logo, NodeLogoPath),
            CaptureNodeAssetEdit(AssetType.Wallpaper, NodeWallpaperPath),
            CaptureNodeAssetEdit(AssetType.Video, NodeVideoPath),
            CaptureNodeAssetEdit(AssetType.Marquee, NodeMarqueePath)
        };
    }

    private NodeAssetEdit CaptureNodeAssetEdit(AssetType type, string? currentPath)
    {
        if (_pendingNodeImports.TryGetValue(type, out var pendingSource) &&
            string.Equals(currentPath, pendingSource, StringComparison.Ordinal))
        {
            return new NodeAssetEdit(type, NodeAssetEditKind.Import, pendingSource);
        }

        _initialNodeAssetPaths.TryGetValue(type, out var initialPath);
        if (string.Equals(currentPath, initialPath, StringComparison.Ordinal))
            return new NodeAssetEdit(type, NodeAssetEditKind.Preserve, initialPath);

        if (string.IsNullOrWhiteSpace(currentPath))
            return new NodeAssetEdit(type, NodeAssetEditKind.Clear, null);

        return new NodeAssetEdit(type, NodeAssetEditKind.Reference, currentPath.Trim());
    }

    private void ApplyPreparedNodeAssetEdits(
        IReadOnlyList<NodeAssetEdit> edits,
        IReadOnlyList<MediaAsset> importedAssets)
    {
        var importedQueue = new Queue<MediaAsset>(importedAssets);

        foreach (var edit in edits)
        {
            switch (edit.Kind)
            {
                case NodeAssetEditKind.Preserve:
                    break;

                case NodeAssetEditKind.Clear:
                    UpdateNodeAsset(edit.Type, null);
                    break;

                case NodeAssetEditKind.Reference:
                    UpdateNodeAsset(edit.Type, edit.Value);
                    break;

                case NodeAssetEditKind.Import:
                    UpdateNodeAsset(edit.Type, importedQueue.Dequeue().RelativePath);
                    break;
            }
        }
    }

    private void RestoreNodeAssets(IReadOnlyList<MediaAsset> originalAssets)
    {
        _node.Assets.Clear();
        foreach (var asset in originalAssets)
            _node.Assets.Add(asset);

        _pendingNodeImports.Clear();
        RefreshNodeAssetPathsFromModel();
    }

    private void RefreshNodeAssetPathsFromModel()
    {
        NodeLogoPath = _node.PrimaryLogoPath;
        NodeWallpaperPath = _node.PrimaryWallpaperPath;
        NodeVideoPath = _node.PrimaryVideoPath;
        NodeMarqueePath = _node.PrimaryMarqueePath;
    }
    
    private async Task SaveAsync()
    {
        if (IsSaving)
            return;

        IsSaving = true;
        try
        {
            await SaveCoreAsync();
        }
        finally
        {
            IsSaving = false;
        }
    }

    private async Task SaveCoreAsync()
    {
        if (ShelfEditor is { IsValid: false } shelf)
        {
            SaveErrorMessage = shelf.ValidationMessage;
            return;
        }
        var traversal = NodeAssetFolderHelper.ValidateTraversal(_rootNodes);
        if (!traversal.Success)
        {
            LastNodeAssetOperation = traversal;
            NodeAssetDiagnostics.Report(_errorService, traversal, "Rename", _node.Id);
            SaveErrorMessage = Strings.NodeSettings_RenameFailed;
            return;
        }
        if (string.IsNullOrWhiteSpace(Name))
            return;

        if (!IsNameValid)
            return;

        var eligibleItemsForDefaultEmulator = new List<MediaItem>();
        if (ApplyDefaultEmulatorToExistingItems)
        {
            ApplyDefaultEmulatorMessage = null;

            if (!CanApplyDefaultEmulator)
            {
                ApplyDefaultEmulatorMessage = Strings.NodeSettings_ApplyEmulatorNoDefault;
                return;
            }

            eligibleItemsForDefaultEmulator = CollectEligibleItemsForDefaultEmulator(
                _node,
                includeChildren: ApplyDefaultEmulatorIncludeChildren);

            if (eligibleItemsForDefaultEmulator.Count == 0)
            {
                ApplyDefaultEmulatorMessage = Strings.NodeSettings_ApplyEmulatorNoItems;
                return;
            }

            if (_confirmDialogAsync != null)
            {
                var scopeSuffix = ApplyDefaultEmulatorIncludeChildren
                    ? Strings.NodeSettings_ApplyEmulatorScopeChildren
                    : string.Empty;
                var confirmMessage = string.Format(
                    Strings.NodeSettings_ApplyEmulatorConfirmFormat,
                    eligibleItemsForDefaultEmulator.Count,
                    scopeSuffix);

                if (!await _confirmDialogAsync(confirmMessage))
                    eligibleItemsForDefaultEmulator.Clear();
            }
        }

        var oldName = _node.Name;
        var newName = Name.Trim();
        var assetEdits = CaptureNodeAssetEdits();
        var originalNodeAssets = _node.Assets.ToList();
        FileManagementService.PreparedAssetTransaction? assetTransaction = null;

        try
        {
            var importRequests = assetEdits
                .Where(edit => edit.Kind == NodeAssetEditKind.Import)
                .Select(edit => new FileManagementService.AssetImportRequest(edit.Value!, edit.Type))
                .ToList();

            assetTransaction = await _fileService.PrepareAssetTransactionAsync(
                _node,
                _nodePath,
                importRequests,
                Array.Empty<MediaAsset>());

            ApplyPreparedNodeAssetEdits(assetEdits, assetTransaction.ImportedAssets);
        }
        catch (Exception)
        {
            // FileManagementService has already diagnosed the failed preparation.
            RestoreNodeAssets(originalNodeAssets);
            assetTransaction?.Dispose();
            SaveErrorMessage = T(
                "AssetEdit.SaveFailed",
                "Media changes could not be saved. Existing files and assignments were preserved.");
            return;
        }

        var (renamed, canceled) = await TryRenameNodeFolderIfNeededAsync(oldName, newName);
        if (!renamed)
        {
            if (LastNodeAssetOperation is { RollbackComplete: false } recovery)
            {
                // These imports may now be the sole remaining copies at recovery locations. Do not let
                // the editor transaction delete them after the category rollback could not finish.
                assetTransaction.Commit();
                assetTransaction.Dispose();
                _nodeAssetRecoveryRequired = true;
                SaveErrorMessage = Strings.NodeSettings_RenameFailed + "\n" + string.Format(
                    T("NodeAssets.RecoveryRequired", "Manual recovery is required. Preserve files at: {0}"),
                    recovery.RecoveryManifest ?? recovery.StagingDirectory ?? recovery.TargetPrefix);
                SaveCommand.NotifyCanExecuteChanged();
                return;
            }
            RestoreNodeAssets(originalNodeAssets);
            try
            {
                assetTransaction.Rollback();
            }
            catch (Exception)
            {
                // The editor transaction has already diagnosed its failed rollback.
            }
            finally
            {
                assetTransaction.Dispose();
            }

            newName = oldName;
            Name = oldName;
            if (!canceled)
                SaveErrorMessage = Strings.NodeSettings_RenameFailed;
            return;
        }

        assetTransaction.Commit();
        assetTransaction.Dispose();
        _pendingNodeImports.Clear();
        RefreshNodeAssetPathsFromModel();

        SaveErrorMessage = null;
        _node.Name = newName;
        _node.Description = Description;
        _node.RandomizeCovers = RandomizeCovers;
        _node.RandomizeMusic = RandomizeMusic;
        _node.GameSystemId = GameSystemCatalog.NormalizeId(SelectedGameSystem?.Id);

        if (SelectedTheme is { Length: > 0 } theme && !FileSystemPathIdentity.Equals(theme, _initialThemeSelection))
        {
            _node.ThemePath = theme;
            _initialThemeSelection = theme;
        }

        // Persist selected system preview theme (used by the BigMode system browser).
        // Convention: Id matches the folder name under Themes/System (e.g. "Default", "C64").
        if (_systemThemeChanged && SelectedSystemTheme != null)
            _node.SystemPreviewThemeId = SelectedSystemTheme.Id;
        
        if (SelectedEmulator != null && !string.IsNullOrWhiteSpace(SelectedEmulator.Id) && SelectedEmulator.Id != InheritEmulatorId)
        {
            _node.DefaultEmulatorId = SelectedEmulator.Id;
        }
        else
        {
            _node.DefaultEmulatorId = null;
        }

        if (ParentalProtectionEnabled != _initialParentalProtectionEnabled)
        {
            ParentalControlHelper.ApplyNodeProtectionRecursive(_node, ParentalProtectionEnabled);
            ParentalControlHelper.RecalculateAutoProtectStates(_rootNodes);
            _initialParentalProtectionEnabled = ParentalProtectionEnabled;
        }

        foreach (var item in eligibleItemsForDefaultEmulator)
            ApplyDefaultEmulatorToItem(item);
        
        _node.LogoFallbackEnabled = NodeLogoFallbackEnabled;
        _node.WallpaperFallbackEnabled = NodeWallpaperFallbackEnabled;
        _node.VideoFallbackEnabled = NodeVideoFallbackEnabled;
        _node.MarqueeFallbackEnabled = NodeMarqueeFallbackEnabled;
        
        // persist wrapper override with tri-state semantics
        switch (NativeWrapperMode)
        {
            case WrapperMode.Inherit:
                _node.NativeWrappersOverride = null;
                break;

            case WrapperMode.None:
                _node.NativeWrappersOverride = new List<LaunchWrapper>();
                break;

            case WrapperMode.Override:
                var wrapperOverrides = NativeWrappers
                    .Select(x => x.ToModel())
                    .Where(x => !string.IsNullOrWhiteSpace(x.Path))
                    .ToList();

                if (_settings.PreferPortableLaunchPaths)
                    PortablePathHelper.ConvertWrapperPathsToPortable(wrapperOverrides);

                _node.NativeWrappersOverride = wrapperOverrides;
                break;
        }

        switch (EnvironmentOverrideMode)
        {
            case EnvironmentOverrideState.Inherit:
                _node.EnvironmentOverrides = null;
                break;

            case EnvironmentOverrideState.None:
                _node.EnvironmentOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
                break;

            case EnvironmentOverrideState.Override:
                var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var row in EnvironmentOverrides)
                {
                    if (string.IsNullOrWhiteSpace(row.Key))
                        continue;

                    overrides[row.Key.Trim()] = row.Value ?? string.Empty;
                }

                if (_settings.PreferPortableLaunchPaths)
                    EnvironmentPathHelper.ConvertDataRootPathsToPortable(overrides);

                _node.EnvironmentOverrides = overrides;
                break;
        }

        IsSaving = false;
        RequestClose?.Invoke(true);
    }

    private bool CanSave()
        => !_nodeAssetRecoveryRequired && IsNameValid && !string.IsNullOrWhiteSpace(Name);

    private void ApplyNameSuggestion()
    {
        if (!string.IsNullOrWhiteSpace(NameSuggestion))
            Name = NameSuggestion;
    }

    private void ValidateName()
    {
        var trimmed = Name?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            IsNameValid = false;
            NameValidationMessage = Strings.Dialog_NamePrompt_EmptyName;
            NameSuggestion = string.Empty;
            return;
        }

        if (string.Equals(trimmed, _node.Name, StringComparison.Ordinal))
        {
            IsNameValid = true;
            NameValidationMessage = string.Empty;
            NameSuggestion = string.Empty;
            return;
        }

        var (existingRaw, existingSanitized) = BuildSiblingNameSets();
        var sanitized = PathHelper.SanitizePathSegment(trimmed);
        var hasCollision = existingRaw.Contains(trimmed) || existingSanitized.Contains(sanitized);

        if (!hasCollision)
        {
            IsNameValid = true;
            NameValidationMessage = string.Empty;
            NameSuggestion = string.Empty;
            return;
        }

        IsNameValid = false;
        NameValidationMessage = Strings.Dialog_NamePrompt_DuplicateOrCollision;
        NameSuggestion = PathHelper.BuildUniqueNodeNameSuggestion(trimmed, existingRaw, existingSanitized);
    }

    private (HashSet<string> Raw, HashSet<string> Sanitized) BuildSiblingNameSets()
    {
        var raw = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sanitized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sibling in GetSiblingNodes())
        {
            var name = sibling.Name?.Trim();
            if (string.IsNullOrWhiteSpace(name))
                continue;

            raw.Add(name);
            sanitized.Add(PathHelper.SanitizePathSegment(name));
        }

        return (raw, sanitized);
    }

    private IEnumerable<MediaNode> GetSiblingNodes()
    {
        var chain = PathHelper.GetNodeChain(_node, _rootNodes);
        if (chain.Count > 1)
        {
            var parent = chain[^2];
            return parent.Children.Where(n => !ReferenceEquals(n, _node));
        }

        return _rootNodes.Where(n => !ReferenceEquals(n, _node));
    }

    private async Task<(bool Success, bool Canceled)> TryRenameNodeFolderIfNeededAsync(
        string oldName,
        string newName)
    {
        if (string.Equals(oldName, newName, StringComparison.Ordinal) ||
            _nodePath.Count == 0)
        {
            return (true, false);
        }

        var oldSegments = new List<string>(_nodePath);
        var newSegments = new List<string>(oldSegments);
        newSegments[^1] = newName;

        var oldFolder = PathHelper.ResolveNodeFolder(oldSegments, AppPaths.LibraryRoot);
        var newFolder = PathHelper.ResolveNodeFolder(newSegments, AppPaths.LibraryRoot);

        try
        {
            var hasAssets = NodeAssetFolderHelper.HasAnyAssetFolders(oldFolder);
            if (hasAssets && Directory.Exists(newFolder) && _confirmDialogAsync is not null)
            {
                var mergeMessage = string.Format(Strings.Dialog_ConfirmMergeNodeAssetsFormat, newName);
                if (!await _confirmDialogAsync(mergeMessage)) return (false, true);
            }

            void RefreshPaths()
            {
                NodeLogoPath = _node.PrimaryLogoPath;
                NodeWallpaperPath = _node.PrimaryWallpaperPath;
                NodeVideoPath = _node.PrimaryVideoPath;
                NodeMarqueePath = _node.PrimaryMarqueePath;
            }
            LastNodeAssetOperation = NodeAssetFolderHelper.MoveAndUpdateAssetPaths(_node, oldSegments, newSegments,
                () => { _node.Name = newName; RefreshPaths(); },
                () => { _node.Name = oldName; RefreshPaths(); },
                AssetFileOperations ?? new NodeAssetFileOperations(),
                retainedSourcePaths: FileManagementService.GetAssetPathsOutsideCategory(_rootNodes, _node));
            NodeAssetDiagnostics.Report(_errorService, LastNodeAssetOperation, "Rename", _node.Id);
            return (LastNodeAssetOperation.Success, false);
        }
        catch (Exception ex)
        {
            LastNodeAssetOperation = new NodeAssetOperationResult();
            LastNodeAssetOperation.Fail("NodeAssets.MoveFailed", ex);
            NodeAssetDiagnostics.Report(_errorService, LastNodeAssetOperation, "Rename", _node.Id);
            return (false, false);
        }
    }

    /// <summary>
    /// Updates the node's MediaAsset list for a given asset type.
    /// Removes existing assets of that type and, if a non-empty path is provided,
    /// creates/activates a new asset entry.
    /// The path is expected to be relative to the Retromind data directory.
    /// </summary>
    private void UpdateNodeAsset(AssetType type, string? relativePath)
    {
        // Remove all existing assets of this type
        var existing = _node.Assets.Where(a => a.Type == type).ToList();
        foreach (var asset in existing)
            _node.Assets.Remove(asset);

        if (string.IsNullOrWhiteSpace(relativePath))
            return;

        // Add a new asset entry and mark it as active
        var trimmed = relativePath.Trim();
        if (trimmed.Length == 0)
            return;

        var assetModel = new MediaAsset
        {
            Type = type,
            RelativePath = trimmed
        };

        _node.Assets.Add(assetModel);
        _node.SetActiveAsset(type, trimmed);
    }

}
