using System;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Retromind.Models;
using Retromind.ViewModels;

namespace Retromind.Views.Shelf;

/// <summary>Optional presentation data supplied by the prototype fixture, outside the library format.</summary>
internal sealed record ShelfArtwork(ShelfPackageKind Kind, string? Side = null, string? Back = null, string? Box = null,
    Color? PlasticColor = null, double? Thickness = null, int? Pages = null,
    ShelfPackageFormat Format = ShelfPackageFormat.Default)
{
    private static readonly ConditionalWeakTable<MediaItem, ShelfArtwork> Overrides = new();
    private static readonly ShelfArtwork Standard = new(ShelfPackageKind.Carton);

    internal static ShelfArtwork For(MediaItem item) => Overrides.TryGetValue(item, out var artwork) ? artwork : Standard;

    internal static ShelfArtwork For(MediaItem item, DesktopShelfPreferences? preferences, bool detail)
    {
        var artwork = For(item);
        if (preferences == null)
            return artwork;

        return artwork.WithResolution(preferences.PackagingFor(item, artwork.Kind), detail);
    }

    internal ShelfArtwork WithResolution(ShelfPackagingResolution resolved, bool detail) => this with
        {
            Kind = resolved.Kind ?? Kind,
            Format = resolved.Format ?? Format,
            PlasticColor = resolved.UseModelColor ? null : resolved.PlasticColor is { } color ? Color.Parse(color) : PlasticColor,
            Thickness = resolved.UseModelThickness ? null : resolved.Thickness ?? Thickness,
            Box = detail || resolved.PreferOriginal ? Box : null
        };

    internal static void SetPreview(MediaItem item, ShelfArtwork artwork)
    {
        ArgumentNullException.ThrowIfNull(artwork);
        Overrides.AddOrUpdate(item, artwork);
    }
}
