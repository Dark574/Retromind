using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;

namespace Retromind.Views;

internal sealed class SystemPreviewView : UserControl
{
    internal SystemHardwareStage Stage { get; }
    internal ScrollViewer DescriptionScroll { get; }

    internal SystemPreviewView(SystemResources resources, MediaNode? node)
    {
        var title = FirstText(node?.Name, resources.Name);
        var description = FirstText(node?.Description, resources.Description);
        var logo = FirstText(node?.PrimaryLogoAbsolutePath, resources.Logo);
        var artwork = FirstText(node?.PrimaryWallpaperAbsolutePath, node?.PrimaryCoverAbsolutePath);
        var scene = new Grid { ClipToBounds = true };
        Content = scene;

        if (resources.Background is { } background)
        {
            var image = SystemHardwareStage.CreateImage(background, 1600, Stretch.UniformToFill);
            image.Opacity = 0.26;
            scene.Children.Add(image);
        }

        // Keep the hero and identity in bounded rows at every window size.
        var layout = new Grid
        {
            Margin = new Thickness(36, 16, 22, 24),
            RowDefinitions = new RowDefinitions("*,214")
        };
        scene.Children.Add(layout);
        Stage = new SystemHardwareStage(resources, artwork)
        {
            Margin = new Thickness(10, 0, 10, 28)
        };
        layout.Children.Add(Stage);

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("5*,6*"),
            ColumnSpacing = 58,
            Margin = new Thickness(20, 0, 10, 0)
        };
        Grid.SetRow(header, 1);
        layout.Children.Add(header);

        var titleArea = new Grid { VerticalAlignment = VerticalAlignment.Top };
        header.Children.Add(titleArea);
        var titleText = new TextBlock
        {
            Text = title,
            Foreground = new SolidColorBrush(Color.Parse("#F3F4F7")),
            FontSize = 68,
            FontWeight = FontWeight.SemiBold,
            LineHeight = 75,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.WordEllipsis
        };
        titleArea.Children.Add(titleText);

        if (logo != null)
        {
            var image = SystemHardwareStage.CreateImage(logo, 620, Stretch.Uniform);
            image.MaxHeight = 142;
            image.HorizontalAlignment = HorizontalAlignment.Left;
            image.VerticalAlignment = VerticalAlignment.Top;
            titleArea.Children.Add(image);
            image.PropertyChanged += (_, change) =>
            {
                if (change.Property == AsyncImageHelper.IsLoadedProperty)
                    titleText.IsVisible = !AsyncImageHelper.GetIsLoaded(image);
            };
        }

        DescriptionScroll = new ScrollViewer
        {
            Margin = new Thickness(0, 9, 0, 6),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Content = new TextBlock
            {
                Text = description,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.Parse("#BECBD7")),
                FontSize = 28,
                LineHeight = 40
            },
            IsVisible = description != null
        };
        ScrollViewerBehaviors.SetAutoVerticalScrollLoop(DescriptionScroll, false);
        ScrollViewerBehaviors.SetAutoVerticalScrollStartDelayMs(DescriptionScroll, 8000);
        ScrollViewerBehaviors.SetAutoVerticalScrollSpeed(DescriptionScroll, 23);
        DescriptionScroll.ScrollChanged += StartDescriptionReading;
        DescriptionScroll.AddHandler(PointerWheelChangedEvent, OnDescriptionPointerWheel, RoutingStrategies.Tunnel);
        Grid.SetColumn(DescriptionScroll, 1);
        header.Children.Add(DescriptionScroll);
    }

    private void StartDescriptionReading(object? sender, ScrollChangedEventArgs args)
    {
        if (DescriptionScroll.Viewport.Height <= 0 ||
            DescriptionScroll.Extent.Height <= DescriptionScroll.Viewport.Height + 0.5)
            return;

        DescriptionScroll.ScrollChanged -= StartDescriptionReading;
        ScrollViewerBehaviors.SetAutoVerticalScroll(DescriptionScroll, true);
    }

    private void OnDescriptionPointerWheel(object? sender, PointerWheelEventArgs args)
    {
        DescriptionScroll.ScrollChanged -= StartDescriptionReading;
        ScrollViewerBehaviors.SetAutoVerticalScroll(DescriptionScroll, false);
    }

    private static string? FirstText(params string?[] values)
    {
        foreach (var value in values)
            if (!string.IsNullOrWhiteSpace(value)) return value;
        return null;
    }
}
