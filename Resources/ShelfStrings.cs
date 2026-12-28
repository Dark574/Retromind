using Retromind.Models;

namespace Retromind.Resources;

public static class ShelfStrings
{
    internal static string Text(string name) => Strings.ResourceManager.GetString("Shelf." + name, Strings.Culture) ?? name;
    public static string Settings => Text(nameof(Settings));
    public static string Board => Text(nameof(Board));
    public static string Motion => Text(nameof(Motion));
    public static string Texture => Text(nameof(Texture));
    public static string ManageTextures => Text(nameof(ManageTextures));
    public static string ImportTexture => Text(nameof(ImportTexture));
    public static string RemoveTexture => Text(nameof(RemoveTexture));
    public static string Toggle => Text(nameof(Toggle));
    public static string Inspect => Text(nameof(Inspect));
    public static string Close => Text(nameof(Close));
    public static string Flip => Text(nameof(Flip));
    public static string Model => Text(nameof(Model));
    public static string ZoomIn => Text(nameof(ZoomIn));
    public static string ZoomOut => Text(nameof(ZoomOut));
    public static string Controls => Text(nameof(Controls));
    public static string OriginalControls => Text(nameof(OriginalControls));
    public static string AutomaticGamePackaging => Text(nameof(AutomaticGamePackaging));
    public static string ConfigureSystems => Text(nameof(ConfigureSystems));
    public static string Systems => Text(nameof(Systems));
    public static string GameSystem => Text(nameof(GameSystem));
    public static string SystemSearch => Text(nameof(SystemSearch));
    public static string NoSystems => Text(nameof(NoSystems));
    public static string PackageKind => Text(nameof(PackageKind));
    public static string PackageFormat => Text(nameof(PackageFormat));
    public static string PackageThickness => Text(nameof(PackageThickness));
    public static string PlasticColor => Text(nameof(PlasticColor));
    public static string PlasticOnly => Text(nameof(PlasticOnly));
    public static string ResetSystem => Text(nameof(ResetSystem));
    public static string ResetAllSystems => Text(nameof(ResetAllSystems));
    public static string ApplySystems => Text(nameof(ApplySystems));
    public static string MediaFiles => Text(nameof(MediaFiles));
    public static string PreferOriginal => Text(nameof(PreferOriginal));
    public static string CategoryBoard => Text(nameof(CategoryBoard));
    public static string Box3D => Text(nameof(Box3D));
    public static string CoverSpine => Text(nameof(CoverSpine));
    public static string CoverBack => Text(nameof(CoverBack));
    public static string ArtworkAdd => Text(nameof(ArtworkAdd));
    public static string ArtworkRemove => Text(nameof(ArtworkRemove));
    public static string PackagingImages => Text(nameof(PackagingImages));

    internal static string ArtworkName(AssetType type) => type switch
    {
        AssetType.Box3D => Box3D,
        AssetType.CoverSpine => CoverSpine,
        AssetType.CoverBack => CoverBack,
        _ => type.ToString()
    };
}
