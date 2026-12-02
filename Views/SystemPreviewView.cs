using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.BigMode;

namespace Retromind.Views;

internal sealed class SystemPreviewView : UserControl
{
    internal SystemHardwareStage Stage { get; }
    internal ScrollViewer DescriptionScroll { get; }

    internal SystemPreviewView(SystemResources resources, MediaNode? node, SystemPreviewLayout presentation,
        bool parentalFilterActive = false)
    {
        var showcase = presentation == SystemPreviewLayout.Showcase;
        var universalShowcase = showcase && resources.Hardware.Count == 0 && resources.Frame?.Count is not > 0;
        var title = FirstText(node?.Name, resources.Name);
        var description = FirstText(node?.Description, resources.Description);
        var logo = FirstText(node?.PrimaryLogoAbsolutePath, resources.Logo);
        var artwork = universalShowcase
            ? ExistingFile(node?.PrimaryWallpaperAbsolutePath) ?? ExistingFile(node?.PrimaryCoverAbsolutePath) ??
              PickMediaArtwork(node, parentalFilterActive)
            : FirstText(node?.PrimaryWallpaperAbsolutePath, node?.PrimaryCoverAbsolutePath);
        var scene = new Grid { ClipToBounds = true };
        Content = scene;

        if (resources.Background is { } background)
        {
            var image = SystemHardwareStage.CreateImage(background, 1600, Stretch.UniformToFill);
            image.Opacity = 0.26;
            scene.Children.Add(image);
        }

        var layout = showcase
            ? new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("740,*"),
                ColumnSpacing = 36,
                Margin = new Thickness(0, 0, 0, 34)
            }
            : new Grid
            {
                Margin = new Thickness(36, 16, 22, 24),
                RowDefinitions = new RowDefinitions("*,214")
            };
        scene.Children.Add(layout);
        Stage = new SystemHardwareStage(resources, artwork, showEmptyArtwork: universalShowcase)
        {
            Margin = showcase ? new Thickness(0) : new Thickness(10, 0, 10, 28)
        };
        if (showcase)
            Grid.SetColumn(Stage, 1);
        layout.Children.Add(Stage);

        var titleArea = new Grid { VerticalAlignment = VerticalAlignment.Top };
        var titleText = new TextBlock
        {
            Text = title,
            Foreground = new SolidColorBrush(Color.Parse("#F3F4F7")),
            FontSize = showcase ? 90 : 68,
            FontWeight = FontWeight.SemiBold,
            LineHeight = showcase ? 99 : 75,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = showcase ? 3 : 2,
            TextTrimming = TextTrimming.WordEllipsis
        };
        titleArea.Children.Add(titleText);

        if (logo != null)
        {
            var image = SystemHardwareStage.CreateImage(logo, showcase ? 740 : 620, Stretch.Uniform);
            image.MaxHeight = showcase ? 184 : 142;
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
        if (showcase)
        {
            layout.Children.Add(new ShowcaseIdentityPanel(titleArea, DescriptionScroll)
            {
                Margin = new Thickness(0, 0, 10, 12)
            });
        }
        else
        {
            var header = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("5*,6*"),
                ColumnSpacing = 58,
                Margin = new Thickness(20, 0, 10, 0)
            };
            Grid.SetRow(header, 1);
            Grid.SetColumn(DescriptionScroll, 1);
            header.Children.Add(titleArea);
            header.Children.Add(DescriptionScroll);
            layout.Children.Add(header);
        }
    }

    private sealed class ShowcaseIdentityPanel : Panel
    {
        private const double DescriptionGap = 30;
        private const double MinimumVerticalClearance = 72;
        private readonly Control _title;
        private readonly ScrollViewer _description;

        internal ShowcaseIdentityPanel(Control title, ScrollViewer description)
        {
            _title = title;
            _description = description;
            Children.Add(title);
            Children.Add(description);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            _title.Measure(availableSize);
            var titleHeight = _title.DesiredSize.Height;
            var gap = _description.IsVisible ? DescriptionGap : 0;
            _description.Measure(new Size(availableSize.Width, DescriptionSpace(availableSize.Height, titleHeight, gap)));
            return new Size(Math.Max(_title.DesiredSize.Width, _description.DesiredSize.Width),
                Math.Min(availableSize.Height, titleHeight + gap + _description.DesiredSize.Height));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var titleHeight = _title.DesiredSize.Height;
            var gap = _description.IsVisible ? DescriptionGap : 0;
            var descriptionHeight = Math.Min(_description.DesiredSize.Height, DescriptionSpace(finalSize.Height, titleHeight, gap));
            var titleTop = Math.Max(0, (finalSize.Height - titleHeight - gap - descriptionHeight) / 2);
            var descriptionTop = titleTop + titleHeight + gap;
            _title.Arrange(new Rect(0, titleTop, finalSize.Width, titleHeight));
            _description.Arrange(new Rect(0, descriptionTop, finalSize.Width, descriptionHeight));
            return finalSize;
        }

        private static double DescriptionSpace(double height, double titleHeight, double gap) =>
            Math.Max(0, height - titleHeight - gap - 2 * MinimumVerticalClearance);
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

    private static string? PickMediaArtwork(MediaNode? node, bool parentalFilterActive)
    {
        if (node?.Items is not { Count: > 0 } items)
            return null;

        // Keep the highest random rank among items with a usable image. This
        // works for sparse libraries and only probes files that can win.
        var bestRank = -1;
        string? artwork = null;
        foreach (var item in items)
        {
            if (!BigModeVisibilityPolicy.IsItemVisible(item, parentalFilterActive))
                continue;

            var rank = RandomHelper.Next(0, int.MaxValue);
            if (rank <= bestRank)
                continue;

            var path = ExistingFile(item.PrimaryWallpaperPath) ?? ExistingFile(item.PrimaryScreenshotPath) ??
                       ExistingFile(item.PrimaryCoverPath);
            if (path == null)
                continue;

            bestRank = rank;
            artwork = path;
        }
        return artwork;
    }

    private static string? ExistingFile(string? path) => File.Exists(path) ? path : null;
}
