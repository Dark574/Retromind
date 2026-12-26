using System;
using System.Numerics;
using Avalonia.Media;
using Retromind.Models;

namespace Retromind.Views.Shelf;

internal enum ShelfMaterial { Carton, Sleeve, ClearPlastic, Plastic, Metal, Cloth, Paper, Leather, Collection }
internal enum ShelfMediaGroup { Film, Series, Documentary, Book, Comic, Manga }

internal readonly record struct ShelfPackageModel(Vector3 Size, ShelfMaterial Material, Color Shell,
    bool Pages = false, float MinimumBookDepth = .035f, float MaximumBookDepth = .24f)
{
    internal static ShelfPackageModel Resolve(ShelfArtwork artwork)
    {
        var model = For(artwork.Kind).WithFormat(artwork.Format);
        var depth = model.Size.Z;
        if (artwork.Thickness is > 0 and { } chosen && double.IsFinite(chosen))
            depth = (float)Math.Clamp(chosen, .02, .38);
        else if (model.Pages && artwork.Pages is > 0 and { } pages)
            depth = Math.Clamp(model.MinimumBookDepth + pages * .00028f, model.MinimumBookDepth, model.MaximumBookDepth);
        return model with
        {
            Size = new(model.Size.X, model.Size.Y, depth),
            Shell = model.Material is ShelfMaterial.Plastic or ShelfMaterial.ClearPlastic
                ? artwork.PlasticColor ?? model.Shell : model.Shell
        };
    }

    internal ShelfPackageModel WithFormat(ShelfPackageFormat format)
    {
        var shorter = Math.Min(Size.X, Size.Y);
        var longer = Math.Max(Size.X, Size.Y);
        var square = MathF.Sqrt(Size.X * Size.Y);
        return format switch
        {
            ShelfPackageFormat.Portrait => this with { Size = new(shorter, longer, Size.Z) },
            ShelfPackageFormat.Landscape => this with { Size = new(longer, shorter, Size.Z) },
            ShelfPackageFormat.Square => this with { Size = new(square, square, Size.Z) },
            _ => this
        };
    }

    internal static ShelfPackageKind DefaultFor(ShelfMediaGroup media) => media switch
    {
        ShelfMediaGroup.Film => ShelfPackageKind.BluRay,
        ShelfMediaGroup.Series => ShelfPackageKind.Collection,
        ShelfMediaGroup.Documentary => ShelfPackageKind.Dvd,
        ShelfMediaGroup.Comic => ShelfPackageKind.ComicAlbum,
        ShelfMediaGroup.Manga => ShelfPackageKind.Manga,
        _ => ShelfPackageKind.Hardcover
    };

    internal static ShelfPackageModel For(ShelfPackageKind kind) => kind switch
    {
        ShelfPackageKind.BigBox       => Make(.72f, .92f, .21f, ShelfMaterial.Carton),
        ShelfPackageKind.Landscape    => Make(.85f, .53f, .137f, ShelfMaterial.Carton),
        ShelfPackageKind.Jewel        => Make(.615f, .575f, .066f, ShelfMaterial.ClearPlastic, 0xC4D8E0),
        ShelfPackageKind.DoubleJewel  => Make(.615f, .575f, .125f, ShelfMaterial.ClearPlastic, 0xC4D8E0),
        ShelfPackageKind.Dvd          => Make(.525f, .77f, .095f, ShelfMaterial.Plastic, 0x414653),
        ShelfPackageKind.BluRay       => Make(.553f, .692f, .093f, ShelfMaterial.Plastic, 0x2367AB),
        ShelfPackageKind.SmallPlastic => Make(.44f, .58f, .10f, ShelfMaterial.Plastic, 0x555B69),
        ShelfPackageKind.SlimPlastic  => Make(.442f, .708f, .049f, ShelfMaterial.Plastic, 0x555B69),
        ShelfPackageKind.Cassette     => Make(.61f, .423f, .117f, ShelfMaterial.ClearPlastic, 0xBEC8D0),
        ShelfPackageKind.Universal    => Make(.641f, .736f, .123f, ShelfMaterial.Carton),
        ShelfPackageKind.VhsSleeve    => Make(.498f, .805f, .155f, ShelfMaterial.Sleeve),
        ShelfPackageKind.VhsCase      => Make(.535f, .824f, .183f, ShelfMaterial.Plastic, 0x474454),
        ShelfPackageKind.Uhd          => Make(.553f, .692f, .105f, ShelfMaterial.Plastic, 0x282B32),
        ShelfPackageKind.Steelbook    => Make(.555f, .706f, .113f, ShelfMaterial.Metal, 0x9CA8B1),
        ShelfPackageKind.Mediabook    => Make(.568f, .744f, .156f, ShelfMaterial.Cloth, pages: true),
        ShelfPackageKind.Collection   => Make(.696f, .843f, .335f, ShelfMaterial.Collection),
        ShelfPackageKind.Hardcover    => Make(.6f, .846f, .171f, ShelfMaterial.Cloth, pages: true),
        ShelfPackageKind.Paperback    => Make(.514f, .733f, .107f, ShelfMaterial.Paper, pages: true),
        ShelfPackageKind.Leather      => Make(.626f, .844f, .19f, ShelfMaterial.Leather, pages: true),
        ShelfPackageKind.ComicIssue   => Make(.655f, .878f, .035f, ShelfMaterial.Paper, pages: true, min: .023f, max: .068f),
        ShelfPackageKind.ComicAlbum   => Make(.702f, .91f, .09f, ShelfMaterial.Cloth, pages: true, max: .15f),
        ShelfPackageKind.Manga        => Make(.474f, .664f, .112f, ShelfMaterial.Paper, pages: true),
        ShelfPackageKind.BookSlipcase => Make(.67f, .851f, .31f, ShelfMaterial.Collection),
        _                             => Make(.61f, .77f, .16f, ShelfMaterial.Carton)
    };

    private static ShelfPackageModel Make(float width, float height, float depth, ShelfMaterial material,
        int shell = 0x56545B, bool pages = false, float min = .035f, float max = .24f) =>
        new(new(width, height, depth), material, Color.FromRgb((byte)(shell >> 16), (byte)(shell >> 8), (byte)shell),
            pages, min, max);
}
