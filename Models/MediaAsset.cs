using System;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Retromind.Helpers;

namespace Retromind.Models;

/// <summary>
/// Enum representing types of media assets used in the application
/// </summary>
public enum AssetType
{
    Unknown = 0,
    Cover,
    Wallpaper,
    Logo,
    Video,
    Marquee,
    Music,
    Banner,
    /// <summary>
    /// Artwork used as decorative frame around the game screen (arcade bezel)
    /// </summary>
    Bezel,
    /// <summary>
    /// Artwork used for the arcade control panel (joysticks, buttons, etc.)
    /// </summary>
    ControlPanel,
    /// <summary>
    /// Game-related documents such as manuals, maps, guides, readme files, etc.
    /// Stored as generic file references (e.g. PDF, TXT, HTML)
    /// </summary>
    Manual,
    /// <summary>
    /// Additional in-game or scene screenshots.
    /// Can be used as secondary background artwork when no wallpaper exists.
    /// </summary>
    Screenshot,
    Box3D,
    CoverSpine,
    CoverBack
}

/// <summary>
/// Represents a media asset with type and path information.
/// Uses relative paths for portability across systems (e.g., Linux)
/// </summary>
public partial class MediaAsset : ObservableObject
{
    /// <summary>
    /// Unique identifier for the asset. Generated automatically if not set
    /// </summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    
    /// <summary>
    /// Type of the media asset
    /// </summary>
    public AssetType Type { get; set; }
    
    private string? _absolutePath; // Cache for computed absolute path
    private string? _transientPreviewPath;

    [JsonIgnore]
    public string? ImagePreviewPath => Type is
        AssetType.Cover or AssetType.Wallpaper or AssetType.Logo or
        AssetType.Marquee or AssetType.Banner or AssetType.Bezel or
        AssetType.ControlPanel or AssetType.Screenshot or
        AssetType.Box3D or AssetType.CoverSpine or AssetType.CoverBack
            ? AbsolutePath
            : null;

    [JsonIgnore]
    public bool HasTransientPreview => !string.IsNullOrWhiteSpace(TransientPreviewPath);

    /// <summary>
    /// Optional non-persisted source path used while an asset import is still staged in an editor.
    /// </summary>
    [JsonIgnore]
    public string? TransientPreviewPath
    {
        get => _transientPreviewPath;
        set
        {
            if (!SetProperty(ref _transientPreviewPath, value))
                return;

            OnPropertyChanged(nameof(AbsolutePath));
            OnPropertyChanged(nameof(HasTransientPreview));
            OnPropertyChanged(nameof(ImagePreviewPath));
        }
    }
    
    /// <summary>
    /// Gets the absolute path by combining the app's base directory with the relative path.
    /// Cached for performance in large collections
    /// </summary>
    public string AbsolutePath
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(TransientPreviewPath))
                return TransientPreviewPath;

            if (_absolutePath == null)
            {
                _absolutePath = AppPaths.ResolveDataPathInsideRootOrEmpty(RelativePath);
            }
            return _absolutePath;
        }
    }
    
    /// <summary>
    /// Stores the RELATIVE path (e.g., "Games/SNES/Cover/Mario_Cover_01.jpg")
    /// </summary>
    private string _relativePath = string.Empty;

    public string RelativePath
    {
        get => _relativePath;
        set
        {
            var normalized = value ?? string.Empty;
            if (!SetProperty(ref _relativePath, normalized))
                return;

            _absolutePath = null;
            OnPropertyChanged(nameof(AbsolutePath));
            OnPropertyChanged(nameof(DisplayLabel));
            OnPropertyChanged(nameof(ImagePreviewPath));
        }
    }

    public string DisplayLabel => AssetNameHelper.GetDisplayLabel(Type, RelativePath);
}
