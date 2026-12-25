using System;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Retromind.Views.Shelf;

internal static class ShelfDrawing
{
    private static readonly Typeface TitleTypeface = new("Inter", FontStyle.Normal, FontWeight.Bold);
    internal static readonly Rect FaceBounds = new(0, 0, 200, 200);
    private static readonly Lazy<Bitmap> Walnut = new(CreateWalnut);
    private static readonly IBrush ShadowBrush = new RadialGradientBrush
    {
        GradientStops = [new(Color.FromArgb(140, 0, 0, 0), 0), new(Color.FromArgb(84, 0, 0, 0), .42), new(Colors.Transparent, 1)]
    }.ToImmutable();
    private static readonly IBrush FaceShade = new LinearGradientBrush
    {
        StartPoint = RelativePoint.TopLeft,
        EndPoint = RelativePoint.BottomRight,
        GradientStops = [new(Color.FromArgb(28, 255, 255, 255), 0), new(Colors.Transparent, .48), new(Color.FromArgb(38, 0, 0, 0), 1)]
    }.ToImmutable();
    private static readonly Pen PlasticEdge = new(new SolidColorBrush(Color.FromArgb(155, 214, 230, 238)), 3);
    private static readonly Pen MatteEdge = new(new SolidColorBrush(Color.FromArgb(65, 255, 243, 217)), 1.15);

    internal static void DrawBoard(DrawingContext dc, Size size, bool dark)
    {
        if (size.Width < 1 || size.Height < 1)
            return;
        var line = ShelfGeometry.StandLine(size.Height - 14) + 7;
        var depth = Math.Clamp(size.Height * .087, 9, 28);
        var lip = Math.Clamp(size.Height * .035, 4, 10);
        var board = new Rect(0, line - depth * .44, size.Width, depth + lip);
        var wood = Walnut.Value;
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            var bevel = Math.Min(12, size.Width * .1);
            path.BeginFigure(new(bevel, board.Top), true);
            path.LineTo(new(board.Right - bevel, board.Top));
            path.LineTo(new(board.Right, board.Top + depth));
            path.LineTo(new(board.Right, board.Bottom));
            path.LineTo(new(0, board.Bottom));
            path.LineTo(new(0, board.Top + depth));
            path.EndFigure(true);
        }
        using (dc.PushGeometryClip(geometry))
        {
            dc.DrawImage(wood, new Rect(wood.Size), board);
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(dark ? (byte)43 : (byte)19, 21, 12, 9)), null, board);
            var rim = board.Top + depth;
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(71, 20, 7, 4)), null, new(0, rim, size.Width, lip));
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(103, 255, 195, 139)), 1), new(0, rim), new(size.Width, rim));
            dc.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(77, 20, 10, 4)), 1), new(0, board.Bottom - .5), new(size.Width, board.Bottom - .5));
        }
    }

    internal static void Shadow(DrawingContext dc, Size size, ShelfPackageKind kind, bool boxImage)
    {
        var width = (boxImage ? .64 : ShelfGeometry.Dimensions(kind).X * .87) * size.Width;
        var thickness = Math.Clamp(size.Height * .040, 5, 14);
        dc.DrawEllipse(ShadowBrush, null, new(size.Width * .5, ShelfGeometry.StandLine(size.Height) + 1), width / 2, thickness);
    }

    internal static Rect Fit(Size source, Rect destination)
    {
        if (source.Width <= 0 || source.Height <= 0 || destination.Width <= 0 || destination.Height <= 0)
            return default;
        var scale = Math.Min(destination.Width / source.Width, destination.Height / source.Height);
        var width = source.Width * scale;
        var height = source.Height * scale;
        return new(destination.X + (destination.Width - width) / 2, destination.Y + (destination.Height - height) / 2, width, height);
    }

    internal static Color Surface(string title)
    {
        var hash = 17;
        foreach (var character in title)
            hash = unchecked(hash * 31 + character);
        var hue = (uint)hash % 360;
        return HsvColor.FromHsv(hue, .38, .36).ToRgb();
    }

    internal static FormattedText Text(string text, double size, double width, double height, bool bold = true) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            bold ? TitleTypeface : Typeface.Default, size, Brushes.WhiteSmoke)
        {
            MaxTextWidth = width,
            MaxTextHeight = height,
            Trimming = TextTrimming.CharacterEllipsis
        };

    internal static void DrawFace(DrawingContext dc, ShelfGeometry.Face face, ShelfPackageKind kind, Color color,
        Bitmap? bitmap, Bitmap? screenshot, Bitmap? logo, FormattedText title, FormattedText? description)
    {
        var jewel = kind == ShelfPackageKind.Jewel;
        var regular = face.Side is ShelfFace.Front or ShelfFace.Back;
        using var transform = dc.PushTransform(Matrix.CreateScale(1d / 200, 1d / 200) * face.Projection);
        var surface = jewel ? Color.FromArgb(154, color.R, color.G, color.B) : color;
        dc.DrawRectangle(new SolidColorBrush(surface), null, FaceBounds);
        var margin = jewel ? (regular ? 10 : 4) : regular ? 2 : 3;
        var inner = FaceBounds.Deflate(margin);
        if (bitmap != null)
        {
            // UV coordinates stay in the model's plane. Compensate for the face's
            // non-square physical dimensions before fitting the source artwork.
            var package = ShelfGeometry.Dimensions(kind);
            var physicalWidth = regular ? package.X : package.Z;
            var fit = Fit(new Size(bitmap.Size.Width * package.Y / physicalWidth, bitmap.Size.Height), inner);
            dc.DrawImage(bitmap, new Rect(bitmap.Size), fit);
        }
        else if (face.Side == ShelfFace.Front)
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(50, 255, 255, 255)), null, new(13, 14, 174, 3));
            dc.DrawText(title, new(12, 75));
        }
        else if (face.Side == ShelfFace.Back)
        {
            var y = 16d;
            var supportingArt = screenshot ?? logo;
            if (supportingArt != null)
            {
                var fit = Fit(supportingArt.Size, new(12, 12, 176, description == null ? 160 : 82));
                dc.DrawImage(supportingArt, new Rect(supportingArt.Size), fit);
                y = 105;
            }
            if (description != null)
                dc.DrawText(description, new(12, y));
        }
        else if (face.Side is ShelfFace.Left or ShelfFace.Right &&
                 Math.Abs(face.Projection.Transform(new(1, .5)).X - face.Projection.Transform(new(0, .5)).X) >= 11)
        {
            using var clip = dc.PushClip(inner);
            using var vertical = dc.PushTransform(new Matrix(0, 1, -3.1, 0, 129, 10));
            dc.DrawText(title, new(0, 0));
        }
        dc.DrawRectangle(FaceShade, null, FaceBounds);
        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb((byte)((1 - face.Light) * 114), 5, 5, 11)), null, FaceBounds);
        dc.DrawRectangle(null, jewel ? PlasticEdge : MatteEdge, FaceBounds.Deflate(1.5));
        if (jewel)
        {
            dc.DrawLine(PlasticEdge, new(8, 3), new(8, 195));
            dc.DrawLine(MatteEdge, new(4, 4), new(195, 4));
        }
    }

    private static Bitmap CreateWalnut()
    {
        using var texture = new SKBitmap(768, 48, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(texture);
        canvas.Clear(new SKColor(119, 70, 43));
        var random = new Random(614);
        using var stroke = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };
        for (var index = 0; index < 88; index++)
        {
            var y = random.NextSingle() * 48;
            var wave = random.NextSingle() * 7 - 3.5f;
            stroke.Color = index % 4 == 0 ? new SKColor(231, 153, 85, 34) : new SKColor(53, 26, 13, 33);
            stroke.StrokeWidth = .26f + random.NextSingle() * .94f;
            using var grain = new SKPath();
            grain.MoveTo(0, y);
            grain.CubicTo(143, y + wave, 233, y - wave, 382, y + wave * .6f);
            grain.CubicTo(551, y + wave * .53f, 634, y - wave, 768, y + wave * .12f);
            canvas.DrawPath(grain, stroke);
        }
        using var image = SKImage.FromBitmap(texture);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        using var stream = new MemoryStream(png.ToArray(), writable: false);
        return new Bitmap(stream);
    }
}
