using System.Runtime.CompilerServices;
using Retromind.Models;

namespace Retromind.Views.Shelf;

internal enum ShelfBoardKind { Walnut, Oak, Anthracite, Black, White, None, Texture }

/// <summary>Session-only presentation used by the private shelf fixture.</summary>
internal sealed record ShelfBoardStyle(ShelfBoardKind Kind = ShelfBoardKind.Walnut, string? Texture = null)
{
    internal static ShelfBoardStyle Default { get; } = new();
    private static readonly ConditionalWeakTable<MediaNode, ShelfBoardStyle> Previews = new();

    internal static ShelfBoardStyle For(MediaNode node) =>
        Previews.TryGetValue(node, out var style) ? style : Default;

    internal static void SetPreview(MediaNode node, ShelfBoardStyle style) => Previews.AddOrUpdate(node, style);

    internal ShelfBoardKind EffectiveKind(bool hasTexture) =>
        Kind == ShelfBoardKind.Texture && !hasTexture ? ShelfBoardKind.Walnut : Kind;
}
