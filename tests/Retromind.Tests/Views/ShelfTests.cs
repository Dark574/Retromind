using System.Reflection;
using Avalonia;
using Avalonia.Media.Imaging;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views.Shelf;
using SkiaSharp;

namespace Retromind.Tests.Views;

public sealed class ShelfTests
{
    [Fact]
    public void TextureProjectionMapsCornersAndKeepsPerspective()
    {
        Point a = new(8, 11), b = new(101, 2), c = new(90, 75), d = new(19, 61);
        var matrix = Assert.IsType<Matrix>(ShelfGeometry.ProjectQuad(a, b, c, d));
        Assert.True(matrix.ContainsPerspective());
        Check(new(0, 0), a);
        Check(new(1, 0), b);
        Check(new(1, 1), c);
        Check(new(0, 1), d);
        Assert.Null(ShelfGeometry.ProjectQuad(a, a, a, a));

        void Check(Point input, Point expected)
        {
            var actual = matrix.Transform(input);
            Assert.InRange(Math.Abs(expected.X - actual.X), 0, .001);
            Assert.InRange(Math.Abs(expected.Y - actual.Y), 0, .001);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void ShelfBoxesShareTheirFootprintAndCullTheHiddenFaces(int kind)
    {
        var package = ShelfPackageModel.For((ShelfPackageKind)kind);
        var size = new Size(250, 250);
        var artwork = kind == 3 ? new Size(800, 480) : new Size(590, 720);
        var flat = ShelfDrawing.Fit(artwork, new Rect(21, 14, 201, 202));
        var start = ShelfGeometry.Upright(size, flat, package, 40, 1, 0);
        Assert.Null(start.Spine);
        AssertCoincident(flat.TopLeft, start.Front!.Value.Transform(default));
        AssertCoincident(flat.BottomRight, start.Front.Value.Transform(new(1, 1)));
        var rest = ShelfGeometry.Upright(size, flat, package, 40, 1, 1);
        Assert.NotNull(rest.Spine);
        foreach (var (yaw, zoom) in new[] { (40d, 1d), (20d, 1.02), (5d, 1.04), (0d, 1.065) })
        {
            var box = ShelfGeometry.Upright(size, flat, package, yaw, zoom, 1);
            var front = box.Front!.Value;
            Assert.All(new[] { box.BackLeft, box.FrontLeft, box.FrontRight, box.BackRight }, point =>
                Assert.InRange(point.Y, ShelfGeometry.BoardY(size, -.55), ShelfGeometry.BoardY(size, .46)));
            foreach (var x in new[] { 0d, 1d })
            {
                var top = front.Transform(new(x, 0));
                var bottom = front.Transform(new(x, 1));
                Assert.InRange(Math.Abs(top.X - bottom.X), 0, .001);
                Assert.InRange(top.Y, 0, size.Height);
                Assert.InRange(top.X, 0, size.Width);
                Assert.InRange(Math.Abs((x == 0 ? box.FrontLeft.Y : box.FrontRight.Y) - bottom.Y), 0, .001);
            }
        }
        var middle = ShelfGeometry.Upright(size, flat, package, 40, 1, .6);
        Assert.NotEqual(start.Front, middle.Front);
        Assert.NotEqual(rest.Front, middle.Front);
        Assert.Equal(0, ShelfDrawing.ContactOpacity(.73));
        Assert.InRange(ShelfDrawing.ContactOpacity(.8), .2, .4);
        Assert.Equal(1, ShelfDrawing.ContactOpacity(1));
        Assert.InRange(Math.Abs(rest.FrontAspect - package.Size.X / package.Size.Y), 0, .001);
        var turned = ShelfGeometry.Project(package, size, 206, 7, 1);
        Assert.Contains(turned, face => face.Side == ShelfFace.Back);
        Assert.DoesNotContain(turned, face => face.Side == ShelfFace.Front);

        static void AssertCoincident(Point expected, Point actual)
        {
            Assert.InRange(Math.Abs(expected.X - actual.X), 0, .001);
            Assert.InRange(Math.Abs(expected.Y - actual.Y), 0, .001);
        }
    }

    [Fact]
    public async Task OriginalBoxRestsOnItsOpaqueSilhouette()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var image = new SKBitmap(100, 100);
            using var canvas = new SKCanvas(image);
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = SKColors.DarkBlue };
            canvas.DrawRect(20, 10, 30, 70, paint);
            canvas.DrawRect(50, 10, 35, 54, paint);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            using var png = new MemoryStream(encoded.ToArray());
            using var bitmap = new Bitmap(png);
            var support = ShelfDrawing.GetOriginalBase(bitmap);
            Assert.Equal(.8, support.Bottom, precision: 3);
            Assert.All(support.Edge, point => Assert.InRange(point.X, .19, .86));
            Assert.Equal(.64, support.Edge.Last().Y, precision: 3);
            Assert.Same(support, ShelfDrawing.GetOriginalBase(bitmap));
            foreach (var size in new[] { new Size(125, 121), new Size(350, 346) })
            {
                var fit = ShelfGeometry.FitOriginal(size, bitmap.Size, support.Bottom, support.Span, 1.065);
                Assert.All(support.Edge, point => Assert.InRange(fit.Y + fit.Height * point.Y,
                    ShelfGeometry.BoardY(size, -.55), ShelfGeometry.BoardY(size, .46)));
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecycledTileRejectsLateImagesAndFramesInBothDirections(bool entering)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        var a = new MediaItem("A");
        var b = new MediaItem("B");
        a.SetTransientAssetPreview(AssetType.Cover, "/tmp/shelf-fixture-A.png");
        b.SetTransientAssetPreview(AssetType.Cover, "/tmp/shelf-fixture-B.png");
        var pending = new List<TaskCompletionSource<AsyncImageHelper.BitmapLease?>>();
        int released = 0;
        ShelfBoxView? box = null;
        try
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                box = new ShelfBoxView((_, _, _, _) =>
                {
                    var reply = new TaskCompletionSource<AsyncImageHelper.BitmapLease?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    pending.Add(reply);
                    return reply.Task;
                }) { DataContext = a, Active = true };
                ChangeAttachment(box, "OnAttachedToVisualTree");
                var previousProgress = entering ? .3 : .7;
                var lateProgress = entering ? .7 : .3;
                box.BeginModeTransition(spatial: false, previousProgress);
                box.SetModeProgress(previousProgress);
                Assert.Equal(1 - previousProgress, box.FlatOpacity, precision: 6);
                box.DataContext = b;
                box.SetModeProgress(lateProgress);
                Assert.Equal(0, box.FlatOpacity);
                box.DataContext = a;
                box.SetModeProgress(lateProgress);
                Assert.Equal(0, box.FlatOpacity);
                Assert.Equal(3, pending.Count);
                pending[2].SetResult(Allocate());
            });
            await WaitFor(() => box!.FrontArtwork != null);
            Avalonia.Media.IImage? current = null;
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                current = box!.FrontArtwork;
                pending[0].SetResult(Allocate());
                pending[1].SetResult(Allocate());
            });
            await WaitFor(() => Volatile.Read(ref released) == 2);
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                Assert.Same(current, box!.FrontArtwork);
                box.Active = false;
                Assert.Null(box.FrontArtwork);
                Assert.Equal(1, box.FlatOpacity);
                Assert.Equal(3, released);
            });
        }
        finally
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                if (box != null)
                    ChangeAttachment(box, "OnDetachedFromVisualTree");
            });
        }

        AsyncImageHelper.BitmapLease Allocate()
        {
            using var image = new SKBitmap(2, 2);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            using var png = new MemoryStream(encoded.ToArray());
            var bitmap = new Bitmap(png);
            return new(bitmap, () => { bitmap.Dispose(); Interlocked.Increment(ref released); });
        }
    }

    // The test dispatcher has a real renderer but no IWindowingPlatform. Native acceptance exercises the actual window lifecycle.
    private static void ChangeAttachment(ShelfBoxView box, string callback) =>
        typeof(ShelfBoxView).GetMethod(callback, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(box, [null]);

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var complete = false;
            await AvaloniaTestDispatcher.InvokeAsync(_ => complete = condition());
            if (complete) return;
            await Task.Delay(20);
        }
        Assert.Fail("The private image request did not settle.");
    }
}
