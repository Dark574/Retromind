using System.Runtime.CompilerServices;
using Retromind.Models;
using Retromind.Services;
using Retromind.ViewModels;

namespace Retromind.Views.Shelf;

/// <summary>Session-only presentation used by the private shelf fixture.</summary>
internal sealed record ShelfBoardStyle(ShelfBoardKind Kind = ShelfBoardKind.Walnut, string? Texture = null)
{
    internal static ShelfBoardStyle Default { get; } = new();
    private static readonly ConditionalWeakTable<MediaNode, ShelfBoardStyle> Previews = new();

    internal static ShelfBoardStyle For(MediaNode node) =>
        Previews.TryGetValue(node, out var style) ? style : Default;

    internal static ShelfBoardStyle For(MediaNode? node, DesktopShelfPreferences? preferences)
    {
        if (node != null && Previews.TryGetValue(node, out var style))
            return style;

        var value = preferences?.BoardFor(node);
        if (ShelfIds.Parse<ShelfBoardKind>(value?.Kind) is not { } kind)
            return Default;
        var texture = kind == ShelfBoardKind.Texture ? ShelfTextureStore.Resolve(value?.Texture) : null;
        return new(kind, texture);
    }

    internal static void SetPreview(MediaNode node, ShelfBoardStyle style) => Previews.AddOrUpdate(node, style);

    internal ShelfBoardKind EffectiveKind(bool hasTexture) =>
        Kind == ShelfBoardKind.Texture && !hasTexture ? ShelfBoardKind.Walnut : Kind;
}
