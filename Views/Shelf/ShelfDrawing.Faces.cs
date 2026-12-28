using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Retromind.Models;

namespace Retromind.Views.Shelf;

internal static partial class ShelfDrawing
{
    private static readonly Pen Fold = new(Brush(96, 9, 10, 15), 1.25);
    private static readonly Pen Rim = new(Brush(84, 252, 241, 225), 1.4);
    private static readonly Pen ClearRim = new(Brush(148, 218, 237, 247), 2.4);
    private static readonly Pen PaperRule = new(Brush(68, 96, 79, 63), 1);
    private static readonly IBrush PaperEdges = Brush(255, 222, 209, 181);
    private static readonly IBrush ClearGlint = new LinearGradientBrush
    {
        StartPoint = RelativePoint.TopLeft, EndPoint = RelativePoint.BottomRight,
        GradientStops = [new(Color.FromArgb(91, 233, 246, 254), 0), new(Colors.Transparent, .32),
            new(Colors.Transparent, .72), new(Color.FromArgb(70, 127, 175, 201), 1)]
    }.ToImmutable();
    private static readonly IBrush MetalLuster = new LinearGradientBrush
    {
        StartPoint = RelativePoint.TopLeft, EndPoint = RelativePoint.BottomRight,
        GradientStops = [new(Color.FromArgb(84, 232, 238, 246), 0), new(Color.FromArgb(34, 30, 36, 44), .37),
            new(Color.FromArgb(106, 233, 244, 249), .56), new(Color.FromArgb(38, 42, 49, 61), 1)]
    }.ToImmutable();

    internal static void DrawFace(DrawingContext dc, ShelfGeometry.Face face, ShelfPackageModel model,
        Color color, IImage? artwork, FormattedText title, double frontAspect, double assembly = 1,
        Bitmap? spineLogo = null, Rect logoSource = default, ShelfSpineTitle? spineTitle = null,
        ShelfSpineEdges? spineEdges = null, ShelfFrontKind? frontKind = null)
    {
        var material = model.Material;
        var regular = face.Side is ShelfFace.Front or ShelfFace.Back;
        var plastic = material is ShelfMaterial.Plastic or ShelfMaterial.ClearPlastic;
        var paperBlock = model.Pages && face.Side is ShelfFace.Top or ShelfFace.Bottom or ShelfFace.Right;
        double radius = material switch
        {
            ShelfMaterial.Plastic or ShelfMaterial.ClearPlastic => 8,
            ShelfMaterial.Metal => 10,
            ShelfMaterial.Leather or ShelfMaterial.Cloth => 4,
            _ => 0
        };
        radius *= assembly;
        var rounded = new RoundedRect(FaceBounds, radius);
        using var transform = dc.PushTransform(Matrix.CreateScale(1d / 200, 1d / 200) * face.Projection);
        using var clip = radius > 0 ? dc.PushClip(rounded) : default;

        var margin = FaceMargin(material, regular);
        var inner = FaceBounds.Deflate(margin * assembly);
        var source = artwork?.Size ?? default;
        var aspect = regular ? frontAspect : model.Size.Z / model.Size.Y;
        var fit = default(Rect);
        if (artwork != null)
            fit = face.Side == ShelfFace.Front && frontKind == ShelfFrontKind.Original
                ? inner
                : Fit(new Size(source.Width / aspect, source.Height), inner);
        var coverColor = material switch
        {
            ShelfMaterial.ClearPlastic => Color.FromArgb(130, model.Shell.R, model.Shell.G, model.Shell.B),
            ShelfMaterial.Plastic or ShelfMaterial.Metal => model.Shell,
            ShelfMaterial.Leather => ShelfPalette.Tint(color, .72),
            _ => color
        };
        if (assembly > 0)
        {
            using var shade = assembly < 1 ? dc.PushOpacity(assembly) : default;
            dc.FillRectangle(paperBlock ? new SolidColorBrush(coverColor) :
                new SolidColorBrush(face.Side == ShelfFace.Top ? ShelfPalette.Tint(coverColor, 1.18) : coverColor), FaceBounds);
            if (face.Side == ShelfFace.Front && FrontBands(inner, fit) is { } bands)
            {
                var inlay = new SolidColorBrush(ShelfPalette.Tint(color, .8));
                dc.FillRectangle(inlay, bands.First);
                dc.FillRectangle(inlay, bands.Second);
            }
            if (face.Side == ShelfFace.Left && spineEdges != null && FrontBands(inner, fit) is { } spineBands)
            {
                var sides = fit.X > inner.X + .001;
                if ((sides ? spineEdges.Left : spineEdges.Top) is { } first)
                    dc.FillRectangle(first, spineBands.First);
                if ((sides ? spineEdges.Right : spineEdges.Bottom) is { } second)
                    dc.FillRectangle(second, spineBands.Second);
            }
            if (material == ShelfMaterial.Metal)
                dc.FillRectangle(MetalLuster, FaceBounds);
            else if (material == ShelfMaterial.ClearPlastic)
                dc.FillRectangle(ClearGlint, FaceBounds);
        }

        if (artwork != null)
            dc.DrawImage(artwork, new Rect(source), fit);
        else if (face.Side == ShelfFace.Front)
        {
            dc.DrawText(title, new(13, 69));
        }
        else if (face.Side == ShelfFace.Left && AssemblyTitleVisible(face.Projection) &&
                 (spineLogo != null || spineTitle != null))
        {
            var safe = SpineInner(material);
            var slot = ShelfSpineArtwork.Slot(safe, aspect);
            using var titleClip = dc.PushClip(safe);
            using var vertical = dc.PushTransform(new Matrix(0, 1, -1 / aspect, 0, safe.Center.X, safe.Center.Y));
            if (spineLogo != null)
                dc.DrawImage(spineLogo, logoSource, Fit(logoSource.Size, slot));
            else if (spineTitle is { Text: var text })
                dc.DrawText(text, new(-text.Width / 2, -text.Height / 2));
        }

        if (assembly <= 0)
            return;
        using var lighting = assembly < 1 ? dc.PushOpacity(assembly) : default;
        if (paperBlock)
            DrawPaperBlock(dc, face.Side == ShelfFace.Right);
        else if (material == ShelfMaterial.Collection && face.Side is ShelfFace.Right or ShelfFace.Top)
            DrawCollectedCases(dc, color, face.Side == ShelfFace.Right);
        else if (material == ShelfMaterial.Sleeve && face.Side == ShelfFace.Top)
        {
            // The open carton reveals the cassette shell and its recessed label.
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(32, 32, 36)), Fold, new(8, 8, 184, 184), 5, 5);
            dc.DrawRectangle(new SolidColorBrush(ShelfPalette.Tint(color, 1.25)), Rim, new(26, 45, 148, 106), 3, 3);
            dc.DrawLine(Fold, new(49, 79), new(151, 79));
            dc.DrawLine(Fold, new(49, 115), new(151, 115));
        }
        else if (plastic)
            DrawHinges(dc, face.Side);

        // A neutral low-opacity highlight keeps the ink and artwork colors intact.
        dc.FillRectangle(FaceShade, FaceBounds);
        if (!regular)
            dc.FillRectangle(new SolidColorBrush(Color.FromArgb((byte)((1 - face.Light) * 92), 5, 6, 12)), FaceBounds);
        var rim = material == ShelfMaterial.ClearPlastic ? ClearRim : Rim;
        dc.DrawRectangle(null, rim, FaceBounds.Deflate(2.4), radius, radius);
        if (material is ShelfMaterial.Carton or ShelfMaterial.Sleeve or ShelfMaterial.Cloth or ShelfMaterial.Leather or ShelfMaterial.Paper)
        {
            dc.DrawLine(Fold, new(4, 192), new(196, 192));
            if (!regular || artwork == null)
                dc.DrawLine(Rim, new(7, 8), new(193, 8));
        }
    }

    private static double FaceMargin(ShelfMaterial material, bool regular) =>
        material is ShelfMaterial.Plastic or ShelfMaterial.ClearPlastic ? 10 :
        material == ShelfMaterial.Metal ? 8 : regular ? 2 : 5;

    private static Rect SpineInner(ShelfMaterial material) => FaceBounds.Deflate(FaceMargin(material, regular: false) + 6);

    internal static ShelfSpineTitle SpineTitle(string title, ShelfPackageModel model) =>
        ShelfSpineTitle.Fit(title, ShelfSpineArtwork.Slot(SpineInner(model.Material), model.Size.Z / model.Size.Y).Size, TitleTypeface);

    // Fit centres the image. Leave the shell visible through transparent parts of the artwork.
    internal static (Rect First, Rect Second)? FrontBands(Rect inner, Rect fit)
    {
        if (fit.Width <= 0 || fit.Height <= 0)
            return null;

        const double epsilon = .001;
        if (fit.X - inner.X > epsilon)
            return (new Rect(inner.X, inner.Y, fit.X - inner.X, inner.Height),
                new Rect(fit.Right, inner.Y, inner.Right - fit.Right, inner.Height));
        if (fit.Y - inner.Y > epsilon)
            return (new Rect(inner.X, inner.Y, inner.Width, fit.Y - inner.Y),
                new Rect(inner.X, fit.Bottom, inner.Width, inner.Bottom - fit.Bottom));
        return null;
    }

    internal static bool AssemblyTitleVisible(Matrix projection)
    {
        var left = projection.Transform(new(0, .5));
        var right = projection.Transform(new(1, .5));
        return new Vector(right.X - left.X, right.Y - left.Y).Length >= 2;
    }

    private static void DrawHinges(DrawingContext dc, ShelfFace side)
    {
        if (side is ShelfFace.Front or ShelfFace.Back)
        {
            var x = side == ShelfFace.Front ? 8d : 192;
            dc.DrawLine(ClearRim, new(x, 12), new(x, 188));
            dc.DrawLine(Fold, new(x + 2, 20), new(x + 2, 180));
            dc.DrawLine(ClearRim, new(x - 3, 37), new(x + 3, 37));
            dc.DrawLine(ClearRim, new(x - 3, 163), new(x + 3, 163));
        }
        else if (side == ShelfFace.Left)
        {
            dc.DrawRectangle(null, Fold, new(8, 24, 21, 33), 3, 3);
            dc.DrawRectangle(null, Fold, new(8, 143, 21, 33), 3, 3);
        }
    }

    private static void DrawPaperBlock(DrawingContext dc, bool side)
    {
        dc.FillRectangle(PaperEdges, FaceBounds.Deflate(8));
        for (var i = 13; i < 188; i += 9)
        {
            if (side)
                dc.DrawLine(PaperRule, new(i, 9), new(i, 191));
            else
                dc.DrawLine(PaperRule, new(9, i), new(191, i + (i % 3 - 1)));
        }
        dc.DrawRectangle(null, Fold, FaceBounds.Deflate(8));
    }

    private static void DrawCollectedCases(DrawingContext dc, Color color, bool side)
    {
        for (var i = 0; i < 4; i++)
        {
            var offset = 12 + i * 44;
            var rect = side ? new Rect(offset, 10, 38, 180) : new Rect(10, offset, 180, 38);
            dc.DrawRectangle(new SolidColorBrush(ShelfPalette.Tint(color, .62 + .18 * i)), Rim, rect, 3, 3);
            var (x, y) = (rect.X + 8, rect.Y + 9);
            dc.DrawLine(Rim, new(x, y), side ? new(x, y + 97) : new(x + 97, y));
        }
    }

    internal static IImage DrawBack(MediaItem item, Color color, IImage? logo, IReadOnlyList<IImage> screenshots)
    {
        var bounds = new Rect(0, 0, 300, 410);
        var background = new SolidColorBrush(ShelfPalette.Tint(color, .73)).ToImmutable();
        var synopsis = item.Description?.Trim();
        var hasText = !string.IsNullOrEmpty(synopsis);
        var credits = string.Join(" · ", new[] { item.Developer, item.Publisher,
                item.ReleaseDate?.Year.ToString(CultureInfo.CurrentUICulture), item.Genre, item.Platform }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!.Trim())
            .Distinct(StringComparer.CurrentCultureIgnoreCase));
        var metadata = credits.Length != 0 && (hasText || screenshots.Count > 0) ? Text(credits, 14, 248, 45, bold: false) : null;
        var bottom = metadata != null ? 324 : 376;
        var y = logo == null ? 31d : 99d;
        var imageHeight = screenshots.Count == 0 ? 0 : hasText ? Math.Min(120, (bottom - y) * .44) : bottom - y;
        var textY = y + (imageHeight > 0 ? imageHeight + 12 : 0);
        var description = hasText ? Text(synopsis!, 17, 248, Math.Max(20, bottom - textY), bold: false) : null;
        return new ShelfComposedImage(bounds.Size, dc =>
        {
            dc.FillRectangle(background, bounds);
            dc.DrawRectangle(null, Rim, bounds.Deflate(13));
            if (logo != null)
                dc.DrawImage(logo, new Rect(logo.Size), Fit(logo.Size, new(26, 19, 248, 66)));
            for (var i = 0; i < screenshots.Count; i++)
            {
                var screen = screenshots[i];
                var rect = Fit(screen.Size, new(26 + i * 129, y, screenshots.Count > 1 ? 119 : 248, imageHeight));
                dc.DrawImage(screen, new Rect(screen.Size), rect);
                dc.DrawRectangle(null, Rim, rect.Inflate(2));
            }
            if (description != null)
                dc.DrawText(description, new(26, textY));
            if (metadata != null)
            {
                dc.DrawLine(Rim, new(26, 336), new(274, 336));
                dc.DrawText(metadata, new(26, 348));
            }
        });
    }
}
