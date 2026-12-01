using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Retromind.Helpers;
using Retromind.Services;

namespace Retromind.Views;

/// <summary>A uniformly scaled reference surface shared by the system layouts.</summary>
internal sealed class SystemHardwareStage : Viewbox
{
    internal Border VideoSlot { get; }

    internal SystemHardwareStage(SystemResources resources, string? artwork, bool showEmptyArtwork = false)
    {
        Stretch = Stretch.Uniform;
        IsHitTestVisible = false;

        var surface = new Canvas
        {
            Width = resources.Surface.Width,
            Height = resources.Surface.Height,
            ClipToBounds = true
        };
        Child = surface;

        foreach (var layer in resources.Frame ?? [])
        {
            var frameLayer = new Border
            {
                Background = layer.Fill is { } fill ? new SolidColorBrush(fill) : null,
                BorderBrush = layer.Stroke is { } stroke ? new SolidColorBrush(stroke) : null,
                BorderThickness = new Thickness(layer.StrokeThickness),
                CornerRadius = new CornerRadius(layer.Bounds.Radius),
                ZIndex = -2
            };
            Place(surface, frameLayer, layer.Bounds);
        }

        var opening = resources.Screen;
        var screen = new Grid
        {
            Background = new LinearGradientBrush
            {
                StartPoint = RelativePoint.TopLeft,
                EndPoint = RelativePoint.BottomRight,
                GradientStops =
                [
                    new(resources.Ambient, 0),
                    new(Color.Parse("#0B111A"), 0.94)
                ]
            },
            Clip = new RectangleGeometry(new Rect(0, 0, opening.Width, opening.Height), opening.Radius, opening.Radius)
        };
        if (artwork != null)
            screen.Children.Add(CreateImage(artwork, opening.Width, Stretch.UniformToFill));
        else if (showEmptyArtwork)
            screen.Children.Add(new PathIcon
            {
                Data = Geometry.Parse("M 1,5 L 11,5 L 14,8 L 29,8 L 29,23 L 1,23 Z"),
                Width = 116,
                Height = 90,
                Foreground = new SolidColorBrush(Color.FromArgb(100, resources.Accent.R, resources.Accent.G, resources.Accent.B)),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            });

        // The host moves its one primary surface into this opening.
        VideoSlot = new Border();
        screen.Children.Add(VideoSlot);
        Place(surface, screen, opening);
        foreach (var layer in resources.Hardware)
        {
            var image = CreateImage(layer.Path, layer.Bounds.Width, Stretch.Uniform);
            image.ZIndex = layer.InFrontOfScreen ? 1 : -1;
            Place(surface, image, layer.Bounds);
        }
    }

    private static void Place(Canvas canvas, Control child, SystemSceneRect bounds)
    {
        child.Width = bounds.Width;
        child.Height = bounds.Height;
        Canvas.SetLeft(child, bounds.X);
        Canvas.SetTop(child, bounds.Y);
        canvas.Children.Add(child);
    }

    internal static Image CreateImage(string path, int width, Stretch stretch)
    {
        var image = new Image { Stretch = stretch, IsHitTestVisible = false };
        // This image is configured before insertion under the host's inherited
        // decode settings. Use the same serial lane from its first request.
        AsyncImageHelper.SetUseSerialDecode(image, true);
        AsyncImageHelper.UseSystemPreviewCacheBudget(image);
        AsyncImageHelper.SetDecodeWidth(image, Math.Min(width, 1600));
        image.AttachedToVisualTree += StartImageLoad;
        return image;

        void StartImageLoad(object? sender, VisualTreeAttachmentEventArgs args)
        {
            image.AttachedToVisualTree -= StartImageLoad;
            AsyncImageHelper.SetUrl(image, path);
        }
    }
}
