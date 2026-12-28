using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.IO;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Scrapers;

namespace Retromind.Services;

internal sealed class ArtworkLibraryRecoveryException(Exception writeFailure, Exception recoveryFailure)
    : IOException("The library write could not be rolled back.", new AggregateException(writeFailure, recoveryFailure));

internal sealed record ShelfCategoryEdit(MediaNode Node, ShelfPackaging? Packaging, ShelfBoardPreference? Board, bool? PreferOriginal);

internal sealed record MediaArtworkEdit(MediaItem Item, IReadOnlyList<MediaAsset> Assets, ShelfPackaging? Packaging,
    Action<MediaItem> ApplyMetadata, List<string>? DismissedPackagingPaths = null)
{
    internal void Apply(MediaItem target)
    {
        var active = target.Assets.Where(asset => AssetNameHelper.IsPackagingImage(asset.Type) &&
            asset.RelativePath == target.GetActiveAssetPath(asset.Type)).Select(asset => asset.Id).ToHashSet();
        ApplyMetadata(target);
        target.ShelfPackaging = Packaging;
        target.DismissedPackagingPaths = DismissedPackagingPaths?.ToList();
        target.Assets = new ObservableCollection<MediaAsset>(Assets.Select(asset => new MediaAsset
        {
            Id = asset.Id, Type = asset.Type, RelativePath = asset.RelativePath
        }));
        target.ResetActiveAssets();
        foreach (var asset in target.Assets)
            if (active.Contains(asset.Id))
                target.SetActiveAsset(asset.Type, asset.RelativePath);
        target.NotifyAssetPathsChanged();
    }

    internal void Publish()
    {
        InvalidateImages(Item.Assets.Concat(Assets));
        Apply(Item);
    }

    internal static void InvalidateImages(IEnumerable<MediaAsset> assets)
    {
        foreach (var path in assets.Select(asset => asset.ImagePreviewPath)
                     .OfType<string>().Where(path => path.Length != 0).Distinct(StringComparer.Ordinal))
            FileManagementService.TryInvalidateImageCache(path);
    }
}

internal sealed record ScrapedMediaEdit(MediaItem Item, IReadOnlyList<MediaAsset> Additions,
    ScraperSearchResult Result, ScraperImportSettings Settings)
{
    internal void Apply(MediaItem target)
    {
        ScrapedMetadataApplier.Apply(target, Result, Settings);
        foreach (var asset in Additions)
            target.Assets.Add(new MediaAsset { Id = asset.Id, Type = asset.Type, RelativePath = asset.RelativePath });
    }
}

/// <summary>Changes to overlay on the library snapshot and publish only after its atomic write.</summary>
internal sealed record ShelfLibraryEdit(
    IReadOnlyDictionary<MediaItem, ShelfPackaging?> Items,
    ShelfCategoryEdit? Category = null,
    MediaArtworkEdit? Artwork = null,
    ScrapedMediaEdit? Scrape = null)
{
    internal bool HasChanges => Items.Count != 0 || Category != null || Artwork != null || Scrape != null;

    internal void Apply(MediaNode original, MediaNode snapshot)
    {
        if (Category is { } category && ReferenceEquals(category.Node, original))
        {
            snapshot.ShelfPackaging = category.Packaging;
            snapshot.ShelfBoard = category.Board;
            snapshot.ShelfPreferOriginal = category.PreferOriginal;
        }
    }

    internal void Apply(MediaItem original, MediaItem snapshot)
    {
        if (Items.TryGetValue(original, out var packaging))
            snapshot.ShelfPackaging = packaging;
        if (Artwork is { } artwork && ReferenceEquals(artwork.Item, original))
            artwork.Apply(snapshot);
        if (Scrape is { } scrape && ReferenceEquals(scrape.Item, original))
            scrape.Apply(snapshot);
    }
}
