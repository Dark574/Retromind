using System;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Retromind.Models;

namespace Retromind.Views.Shelf;

/// <summary>Optional presentation data supplied by the prototype fixture, outside the library format.</summary>
internal sealed record ShelfArtwork(ShelfPackageKind Kind, string? Side = null, string? Back = null, string? Box = null,
    Color? PlasticColor = null, double? Thickness = null, int? Pages = null)
{
    private static readonly ConditionalWeakTable<MediaItem, ShelfArtwork> Overrides = new();
    private static readonly ShelfArtwork Standard = new(ShelfPackageKind.Carton);

    internal static ShelfArtwork For(MediaItem item) => Overrides.TryGetValue(item, out var artwork) ? artwork : Standard;

    internal static void SetPreview(MediaItem item, ShelfArtwork artwork)
    {
        ArgumentNullException.ThrowIfNull(artwork);
        Overrides.AddOrUpdate(item, artwork);
    }
}
