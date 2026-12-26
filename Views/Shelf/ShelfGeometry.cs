using System;
using System.Collections.Generic;
using System.Numerics;
using Avalonia;

namespace Retromind.Views.Shelf;

internal enum ShelfFace { Front, Back, Left, Right, Top, Bottom }

internal static class ShelfGeometry
{
    private static readonly (ShelfFace Face, int A, int B, int C, int D)[] Sides =
    [
        (ShelfFace.Front, 0, 1, 2, 3), (ShelfFace.Back, 5, 4, 7, 6),
        (ShelfFace.Left, 4, 0, 3, 7), (ShelfFace.Right, 1, 5, 6, 2),
        (ShelfFace.Top, 4, 5, 1, 0), (ShelfFace.Bottom, 3, 2, 6, 7)
    ];
    private const float Camera = 3.8f;
    private static readonly Vector3 Light = Vector3.Normalize(new(-.48f, .8f, .65f));

    internal readonly record struct Face(ShelfFace Side, Matrix Projection, float Depth, float Light);

    internal static Vector3 Dimensions(ShelfPackageKind kind) => kind switch
    {
        ShelfPackageKind.BigBox => new(.69f, .91f, .185f),
        ShelfPackageKind.Jewel => new(.615f, .595f, .066f),
        ShelfPackageKind.Landscape => new(.85f, .53f, .137f),
        _ => new(.61f, .77f, .16f)
    };

    internal static double StandLine(double height) => height * .865;

    internal static double Lerp(double from, double to, double progress) => from + (to - from) * progress;

    internal static double BoardY(Size tile, double depth) =>
        ProjectY(tile, StandLine(tile.Height), depth * Math.Min(tile.Width, tile.Height));

    internal static Rect FitOriginal(Size tile, Size artwork, double bottom, double span, double zoom)
    {
        var side = Math.Min(tile.Width, tile.Height);
        var back = BoardY(tile, -.51);
        var near = BoardY(tile, .4);
        var maxHeight = side * .76 * zoom;
        if (span > 0)
            maxHeight = Math.Min(maxHeight, (near - back) / span);
        var fit = ShelfDrawing.Fit(artwork, new Rect(0, 0, side * .84 * zoom, maxHeight));
        var foot = Math.Max(StandLine(tile.Height), back + fit.Height * span);
        return new((tile.Width - fit.Width) / 2, foot - fit.Height * bottom, fit.Width, fit.Height);
    }

    private static double ProjectY(Size tile, double y, double z)
    {
        var eye = tile.Height * .42;
        var focal = Camera * Math.Min(tile.Width, tile.Height);
        return eye + (y - eye) * focal / (focal - z);
    }

    internal readonly record struct UprightBox(Matrix? Front, Matrix? Spine, Point BackLeft, Point FrontLeft,
        Point FrontRight, Point BackRight);

    internal static UprightBox Upright(Size tile, Rect flat, Size artwork, ShelfPackageKind kind,
        double yaw, double zoom, double progress)
    {
        var package = Dimensions(kind);
        var side = Math.Min(tile.Width, tile.Height);
        var scale = side * .86 * zoom;
        var fit = ShelfDrawing.Fit(artwork, new Rect(0, 0, package.X * scale, package.Y * scale));
        var half = Lerp(flat.Width, fit.Width, progress) / 2;
        var height = Lerp(flat.Height, fit.Height, progress);
        var depth = package.Z * scale * progress / 2;
        var x = Lerp(flat.Center.X, tile.Width / 2, progress);
        var foot = Lerp(flat.Bottom, StandLine(tile.Height), progress);
        var angle = yaw * progress * Math.PI / 180;
        var sin = Math.Sin(angle);
        var cos = Math.Cos(angle);
        var focal = Camera * side;
        var backLeft = PointAt(-half, -depth, foot);
        var frontLeft = PointAt(-half, depth, foot);
        var frontRight = PointAt(half, depth, foot);
        var backRight = PointAt(half, -depth, foot);
        var leftTop = PointAt(-half, depth, foot - height);
        var front = ProjectQuad(leftTop, PointAt(half, depth, foot - height), frontRight, frontLeft);
        var spine = frontLeft.X > backLeft.X
            ? ProjectQuad(PointAt(-half, -depth, foot - height), leftTop, frontLeft, backLeft)
            : null;
        return new(front, spine, backLeft, frontLeft, frontRight, backRight);

        Point PointAt(double u, double z, double y)
        {
            var cameraDepth = z * cos - u * sin;
            return new(x + (u * cos + z * sin) * focal / (focal - cameraDepth), ProjectY(tile, y, cameraDepth));
        }
    }

    internal static IReadOnlyList<Face> Project(ShelfPackageKind kind, Size bounds, double yaw,
        double pitch, double zoom)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return [];

        var half = Dimensions(kind) / 2;
        Span<Vector3> corners =
        [
            new(-half.X, half.Y, half.Z), new(half.X, half.Y, half.Z),
            new(half.X, -half.Y, half.Z), new(-half.X, -half.Y, half.Z),
            new(-half.X, half.Y, -half.Z), new(half.X, half.Y, -half.Z),
            new(half.X, -half.Y, -half.Z), new(-half.X, -half.Y, -half.Z)
        ];
        Span<Point> points = stackalloc Point[8];
        var rotation = Quaternion.CreateFromYawPitchRoll((float)(yaw * Math.PI / 180), (float)(pitch * Math.PI / 180), 0);
        var scale = Math.Min(bounds.Width, bounds.Height) * zoom * .83;
        double xMin = double.PositiveInfinity, yMin = xMin, xMax = double.NegativeInfinity, yMax = xMax;
        for (var index = 0; index < corners.Length; index++)
        {
            var vertex = corners[index] = Vector3.Transform(corners[index], rotation);
            var factor = Camera * scale / (Camera - vertex.Z);
            points[index] = new(vertex.X * factor, -vertex.Y * factor);
            xMin = Math.Min(xMin, points[index].X);
            xMax = Math.Max(xMax, points[index].X);
            yMin = Math.Min(yMin, points[index].Y);
            yMax = Math.Max(yMax, points[index].Y);
        }
        var shift = new Avalonia.Vector((bounds.Width - xMin - xMax) / 2, (bounds.Height - yMin - yMax) / 2);
        var faces = new List<Face>(3);
        foreach (var (side, a, b, c, d) in Sides)
        {
            var center = (corners[a] + corners[b] + corners[c] + corners[d]) / 4;
            var normal = Vector3.Normalize(Vector3.Cross(corners[d] - corners[a], corners[b] - corners[a]));
            if (Vector3.Dot(normal, new Vector3(0, 0, Camera) - center) <= .002f)
                continue;
            var projection = ProjectQuad(points[a] + shift, points[b] + shift, points[c] + shift, points[d] + shift);
            if (projection != null)
                faces.Add(new(side, projection.Value, center.Z, .43f + .57f * Math.Max(0, Vector3.Dot(normal, Light))));
        }
        faces.Sort(static (left, right) => left.Depth.CompareTo(right.Depth));
        return faces;
    }

    // Solve the homography of the unit square. Keep its perspective terms in the
    // draw transform so texture coordinates agree on the shared edges of faces.
    internal static Matrix? ProjectQuad(Point a, Point b, Point c, Point d)
    {
        var edge1 = b - c;
        var edge2 = d - c;
        var curvature = a - b + (c - d);
        var determinant = edge1.X * edge2.Y - edge2.X * edge1.Y;
        if (Math.Abs(determinant) < .001)
            return null;
        var u = (curvature.X * edge2.Y - edge2.X * curvature.Y) / determinant;
        var v = (edge1.X * curvature.Y - curvature.X * edge1.Y) / determinant;
        return new Matrix(b.X * (1 + u) - a.X, b.Y * (1 + u) - a.Y, u,
            d.X * (1 + v) - a.X, d.Y * (1 + v) - a.Y, v, a.X, a.Y, 1);
    }
}
