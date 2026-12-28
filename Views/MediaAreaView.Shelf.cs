using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retromind.Extensions;
using Retromind.Models;
using Retromind.ViewModels;
using Retromind.Views.Shelf;

namespace Retromind.Views;

public partial class MediaAreaView
{
    private ShelfInspectorOverlay? _inspector;
    private MediaItem? _inspectedItem;
    private (string Id, double Inset)? _viewportAnchor;
    private long _layoutToken;
    private readonly SceneMotionMode _systemShelfMotion = DesktopShelfMotion();
    private DesktopShelfPreferences? _shelfPreferences;

    private void BindShelfPreferences() => SetShelfPreferences(_currentViewModel?.ShelfPreferences);

    private void SetShelfPreferences(DesktopShelfPreferences? preferences)
    {
        if (ReferenceEquals(_shelfPreferences, preferences))
            return;

        if (_shelfPreferences != null)
            _shelfPreferences.Changed -= RefreshShelfPresentation;
        _shelfPreferences = preferences;
        if (_shelfPreferences != null)
            _shelfPreferences.Changed += RefreshShelfPresentation;
        if (_mediaList is CoverGridListBox grid)
            grid.ShelfPreferences = preferences;
        if (this.IsAttachedToVisualTree())
            RefreshShelfPresentation();
    }

    private void RefreshShelfPresentation()
    {
        var mode = _shelfPreferences?.Motion switch
        {
            ShelfMotionKind.Full => SceneMotionMode.Full,
            ShelfMotionKind.Reduced => SceneMotionMode.Reduced,
            ShelfMotionKind.Off => SceneMotionMode.Off,
            _ => _systemShelfMotion
        };
        if (SceneMotion.GetMode(this) != mode)
        {
            SceneMotion.SetMode(this, mode);
            (_mediaList as CoverGridListBox)?.CancelShelfMotion();
        }
        if (_mediaList is CoverGridListBox grid)
        {
            grid.UpdateShelfBoard();
            grid.RefreshShelfArtwork();
        }
        _inspector?.RefreshShelfAppearance(mode);
    }

    private void OnHeaderSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (this.FindControl<Grid>("CategoryHeading") is { } heading)
            heading.MaxWidth = Math.Max(0, e.NewSize.Width * .43);
    }

    private void OnInspectCoverClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MediaItem item } button)
        {
            OpenInspector(item, button.FindAncestorOfType<CoverGridTile>());
            e.Handled = true;
        }
    }

    internal bool OpenInspector(MediaItem item, CoverGridTile? source = null)
    {
        if (_inspector != null || _currentViewModel is not { ShowShelf: true, IsMultiSelectMode: false } vm ||
            !ReferenceEquals(vm.SelectedMediaItem, item) || !vm.FilteredItems.Contains(item) ||
            TopLevel.GetTopLevel(this) is not { } owner || OverlayLayer.GetOverlayLayer(this) is not { } layer)
            return false;
        var desktop = owner.DataContext as MainWindowViewModel;
        if (desktop?.IsParentalFilterActive == true && item.IsProtected)
            return false;

        ResetItemDragState();
        source ??= _mediaList?.GetVisualDescendants().OfType<CoverGridTile>().FirstOrDefault(tile => ReferenceEquals(tile.DataContext, item));
        var origin = source?.TranslatePoint(new Point(source.Bounds.Width / 2, source.Bounds.Height / 2), layer);
        var originalPath = source?.FindDescendantOfType<ShelfBoxView>()?.VisibleOriginalPath(item);
        _inspectedItem = item;
        vm.PropertyChanged += OnInspectedSelectionChanged;
        vm.FilteredItems.CollectionChanged += OnInspectedItemsChanged;
        if (desktop != null)
            desktop.PropertyChanged += OnInspectorParentalStateChanged;
        var overlay = new ShelfInspectorOverlay(owner, layer, item, origin, SceneMotion.GetMode(this), () =>
        {
            vm.PropertyChanged -= OnInspectedSelectionChanged;
            vm.FilteredItems.CollectionChanged -= OnInspectedItemsChanged;
            if (desktop != null)
                desktop.PropertyChanged -= OnInspectorParentalStateChanged;
            _inspector = null;
            _inspectedItem = null;
            if (ReferenceEquals(vm, _currentViewModel) && ReferenceEquals(vm.SelectedMediaItem, item) &&
                this.IsAttachedToVisualTree())
                _mediaList?.Focus();
        }, vm.ShelfPreferences, originalPath);
        _inspector = overlay;
        layer.Children.Add(overlay);
        return true;
    }

    private void OnInspectorParentalStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsParentalFilterActive) &&
            sender is MainWindowViewModel { IsParentalFilterActive: true })
            CloseShelfInspector(immediately: true);
    }

    internal void CloseShelfInspector(bool immediately = false) => _inspector?.Close(immediately);

    private void OnInspectedSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_currentViewModel is not { ShowShelf: true, IsMultiSelectMode: false } vm ||
            !ReferenceEquals(vm.SelectedMediaItem, _inspectedItem))
            CloseShelfInspector(immediately: true);
    }

    private void OnInspectedItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_inspectedItem == null || _currentViewModel?.FilteredItems.Contains(_inspectedItem) != true)
            CloseShelfInspector(immediately: true);
    }

    private void OnShelfLayoutChanging()
    {
        (_mediaList as CoverGridListBox)?.CancelShelfMotion();
        if (_viewportAnchor != null || _currentViewModel is not { } vm || _mediaList?.Scroll is not ScrollViewer scroll)
            return;
        var height = vm.EffectiveItemWidth + 10; // Existing tile height and top/bottom margins.
        var index = (int)Math.Floor(scroll.Offset.Y / height);
        if (index >= 0 && index < vm.ItemRows.Count && vm.ItemRows[index].Items.FirstOrDefault() is { } first)
            _viewportAnchor = (first.Id, scroll.Offset.Y - index * height);
    }

    private void OnShelfLayoutChanged()
    {
        var token = ++_layoutToken;
        Dispatcher.UIThread.Post(() =>
        {
            if (token != _layoutToken || _viewportAnchor is not { } anchor)
                return;
            _viewportAnchor = null;
            if (_currentViewModel is not { } vm || _mediaList?.Scroll is not ScrollViewer scroll)
                return;
            for (var index = 0; index < vm.ItemRows.Count; index++)
            {
                if (!vm.ItemRows[index].Items.Any(item => string.Equals(item.Id, anchor.Id, StringComparison.Ordinal)))
                    continue;
                var height = vm.EffectiveItemWidth + 10;
                scroll.Offset = new Vector(scroll.Offset.X, index * height + Math.Min(height - 1, anchor.Inset));
                break;
            }
        }, DispatcherPriority.Background);
    }

    internal static SceneMotionMode DesktopShelfMotion()
    {
        // KDE exposes a disabled animation preference as a zero duration factor.
        if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Contains("KDE", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                var configRoot = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrEmpty(configRoot))
                {
                    var config = Path.Combine(configRoot, "kdeglobals");
                    if (File.Exists(config) && new FileInfo(config).Length <= 1024 * 1024)
                    {
                        var kde = false;
                        foreach (var raw in File.ReadLines(config))
                        {
                            var line = raw.Trim();
                            if (line.StartsWith('[')) kde = line == "[KDE]";
                            const string key = "AnimationDurationFactor=";
                            if (kde && line.StartsWith(key, StringComparison.Ordinal) &&
                                double.TryParse(line.AsSpan(key.Length), NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) && factor == 0)
                                return SceneMotionMode.Reduced;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return SceneMotionMode.Full;
    }
}
