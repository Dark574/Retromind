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
        var package = (ShelfPackageKind)kind;
        var size = new Size(250, 250);
        var faces = ShelfGeometry.Project(package, size, 26, 7, 1, onShelf: true);
        Assert.Contains(faces, face => face.Side == ShelfFace.Front);
        Assert.Contains(faces, face => face.Side == ShelfFace.Left);
        Assert.DoesNotContain(faces, face => face.Side == ShelfFace.Back || face.Side == ShelfFace.Right);
        Assert.Equal(faces.Select(face => face.Depth).Order(), faces.Select(face => face.Depth));
        Point[] corners = [new(0, 0), new(1, 0), new(1, 1), new(0, 1)];
        var projected = faces.SelectMany(face => corners.Select(face.Projection.Transform)).ToArray();
        Assert.InRange(Math.Abs(ShelfGeometry.StandLine(size.Height) - projected.Max(point => point.Y)), 0, .001);
        Assert.All(projected, point => Assert.InRange(point.X, 0, size.Width));
        var turned = ShelfGeometry.Project(package, size, 206, 7, 1, onShelf: false);
        Assert.Contains(turned, face => face.Side == ShelfFace.Back);
        Assert.DoesNotContain(turned, face => face.Side == ShelfFace.Front);
    }

    [Fact]
    public async Task RecycledTileRejectsLateAAndBImagesAndReleasesItsCurrentImageOnDetach()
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
                box.DataContext = b;
                box.DataContext = a;
                Assert.Equal(3, pending.Count);
                pending[2].SetResult(Allocate());
            });
            await WaitFor(() => box!.FrontArtwork != null);
            Bitmap? current = null;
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
                ChangeAttachment(box, "OnDetachedFromVisualTree");
                Assert.Null(box.FrontArtwork);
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
