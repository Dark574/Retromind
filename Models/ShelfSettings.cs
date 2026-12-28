using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Retromind.Models;

internal enum ShelfPackageKind
{
    Carton, BigBox, Jewel, Landscape, DoubleJewel, Dvd, BluRay, SmallPlastic, SlimPlastic, Cassette, Universal,
    VhsSleeve, VhsCase, Uhd, Steelbook, Mediabook, Collection,
    Hardcover, Paperback, Leather, ComicIssue, ComicAlbum, Manga, BookSlipcase
}

internal enum ShelfBoardKind { Walnut, Oak, Anthracite, Black, White, None, Texture }
internal enum ShelfMotionKind { Full, Reduced, Off }
internal enum ShelfPackageFormat { Default, Portrait, Landscape, Square }

public sealed record ShelfPackaging(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PlasticColor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Thickness = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Orientation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UseModelColor = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UseModelThickness = false);

public sealed record ShelfSystemPackagingOverride(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Orientation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PlasticColor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Thickness = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UseModelColor = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UseModelThickness = false);

public sealed record ShelfBoardPreference(string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Texture = null);

public sealed record ShelfTexture(string Path, string Name);

public sealed record ShelfSettings
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ShelfBoardPreference? Board { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Motion { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ShelfTexture>? Textures { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutomaticGamePackaging { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, ShelfSystemPackagingOverride>? SystemPackaging { get; init; }
}

internal static class ShelfIds
{
    internal const string Flat = "2d";
    internal const string Shelf = "3d";

    internal static T? Parse<T>(string? value) where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var result) &&
        string.Equals(Enum.GetName(result), value, StringComparison.OrdinalIgnoreCase) ? result : null;

    internal static string Store<T>(T value) where T : Enum => value.ToString().ToLowerInvariant();

    internal static bool IsPlasticColor(string? color) =>
        color is { Length: 7 } && color[0] == '#' &&
        uint.TryParse(color.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier,
            System.Globalization.CultureInfo.InvariantCulture, out _);
}
