using System.Collections.Generic;
using Retromind.Models;

namespace Retromind.Services;

internal sealed record ShelfCategoryEdit(MediaNode Node, ShelfPackaging? Packaging, ShelfBoardPreference? Board, bool? PreferOriginal);

/// <summary>Changes to overlay on the library snapshot and publish only after its atomic write.</summary>
internal sealed record ShelfLibraryEdit(
    IReadOnlyDictionary<MediaItem, ShelfPackaging?> Items,
    ShelfCategoryEdit? Category = null)
{
    internal bool HasChanges => Items.Count != 0 || Category != null;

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
    }
}
