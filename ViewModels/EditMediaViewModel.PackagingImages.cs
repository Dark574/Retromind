using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;

namespace Retromind.ViewModels;

public sealed record PackagingImageGroup(AssetType Type, string Label, IReadOnlyList<MediaAsset> Assets)
{
    public string AddLabel => Type == AssetType.Box3D ? ShelfStrings.Text("ImportBox3D") : ShelfStrings.ArtworkAdd;
}

public partial class EditMediaViewModel
{
    private static readonly AssetType[] PackagingImageTypes = [AssetType.Box3D, AssetType.CoverSpine, AssetType.CoverBack];

    public IReadOnlyList<PackagingImageGroup> PackagingImages => PackagingImageTypes.Select(type =>
        new PackagingImageGroup(type, ShelfStrings.ArtworkName(type), _editedAssets.Where(asset => asset.Type == type).ToArray())).ToArray();

    public bool CanShowEditorImages => ShelfEditor?.IsPreviewProtected != true;

    internal void ConfigureShelfEditor(DesktopShelfPreferences preferences, bool previewProtected)
    {
        if (ShelfEditor?.ArtworkItem is { } previous)
            previous.Assets = new();
        var preview = new MediaItem(Title) { Id = _originalItem.Id, Assets = _editedAssets };
        foreach (var type in new[] { AssetType.Cover, AssetType.Box3D, AssetType.CoverSpine, AssetType.CoverBack })
            if (_originalItem.GetActiveAssetPath(type) is { } path)
                preview.SetActiveAsset(type, path);

        ShelfEditor = new(preferences, item: _originalItem, systemId: () => SelectedGameSystem?.Id,
            previewProtected: previewProtected) { ArtworkItem = preview };
        OnPropertyChanged(nameof(ShelfEditor));
        OnPropertyChanged(nameof(CanShowEditorImages));
    }

    private void ResetShelfEditorAfterFailure()
    {
        if (ShelfEditor is { } current)
            ConfigureShelfEditor(current.Preferences, current.IsPreviewProtected);
    }

    [RelayCommand]
    private void RemovePackagingImage(MediaAsset? asset)
    {
        if (!IsEditorBusy && CanShowEditorImages && asset != null && PackagingImageTypes.Contains(asset.Type))
            RemoveEditedAsset(asset);
    }

    private void OnEditedAssetsChanged()
    {
        OnPropertyChanged(nameof(PackagingImages));
        ShelfEditor?.Refresh();
        ScheduleSortAssets();
    }
}
