using Retromind.Models;

namespace Retromind.Helpers;

public enum ShelfFieldAction { Keep, Inherit, ModelDefault, Set }

public readonly record struct ShelfFieldPatch<T>(ShelfFieldAction Action, T Value = default!);

public sealed record ShelfPackagingPatch(
    ShelfFieldPatch<string?> Kind = default,
    ShelfFieldPatch<string?> Format = default,
    ShelfFieldPatch<string?> Color = default,
    ShelfFieldPatch<double> Thickness = default)
{
    internal bool HasChanges => Kind.Action != ShelfFieldAction.Keep || Format.Action != ShelfFieldAction.Keep ||
                                Color.Action != ShelfFieldAction.Keep || Thickness.Action != ShelfFieldAction.Keep;

    public ShelfPackaging? ApplyTo(ShelfPackaging? previous)
    {
        if (!HasChanges)
            return previous;

        var current = previous ?? new();
        var result = new ShelfPackaging(
            Apply(Kind, current.Kind),
            Apply(Color, current.PlasticColor),
            Thickness.Action switch
            {
                ShelfFieldAction.Keep => current.Thickness,
                ShelfFieldAction.Set => Thickness.Value,
                _ => null
            },
            Format.Action == ShelfFieldAction.ModelDefault ? "default" : Apply(Format, current.Orientation),
            Color.Action == ShelfFieldAction.ModelDefault || Color.Action == ShelfFieldAction.Keep && current.UseModelColor,
            Thickness.Action == ShelfFieldAction.ModelDefault || Thickness.Action == ShelfFieldAction.Keep && current.UseModelThickness);

        if (result == current)
            return previous;
        return result == new ShelfPackaging() ? null : result;
    }

    private static string? Apply(ShelfFieldPatch<string?> edit, string? current) => edit.Action switch
    {
        ShelfFieldAction.Keep => current,
        ShelfFieldAction.Set => edit.Value,
        _ => null
    };
}
