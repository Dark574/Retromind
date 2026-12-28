using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Retromind.Extensions;
using Retromind.Models;
using Retromind.ViewModels;
using Retromind.Views.Shelf;

namespace Retromind.Views;

public partial class SearchAreaView
{
    private ShelfInspectorOverlay? _shelfInspector;
    private readonly SceneMotionMode _shelfMotion = MediaAreaView.DesktopShelfMotion();

    private void OnInspectCoverClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MediaItem item } button)
            e.Handled = OpenInspector(item, button.FindAncestorOfType<CoverGridTile>());
    }

    internal bool OpenInspector(MediaItem item, CoverGridTile? source = null)
    {
        if (_shelfInspector != null || _currentViewModel is not { IsMultiSelectMode: false } vm ||
            !ReferenceEquals(vm.SelectedMediaItem, item) || !vm.SearchResults.Contains(item) ||
            TopLevel.GetTopLevel(this) is not { } owner || OverlayLayer.GetOverlayLayer(this) is not { } layer)
            return false;

        var desktop = owner.DataContext as MainWindowViewModel;
        if (desktop?.IsParentalFilterActive == true && item.IsProtected)
            return false;
        source ??= _resultsList?.GetVisualDescendants().OfType<CoverGridTile>()
            .FirstOrDefault(candidate => ReferenceEquals(candidate.DataContext, item));
        var origin = source?.TranslatePoint(new Point(source.Bounds.Width / 2, source.Bounds.Height / 2), layer);
        var preferences = vm.ShelfPreferences;
        SceneMotionMode Motion() => preferences?.Motion switch
        {
            ShelfMotionKind.Full => SceneMotionMode.Full,
            ShelfMotionKind.Reduced => SceneMotionMode.Reduced,
            ShelfMotionKind.Off => SceneMotionMode.Off,
            _ => _shelfMotion
        };

        void Refresh() => _shelfInspector?.RefreshShelfAppearance(Motion());
        void CheckSelection()
        {
            if (vm.IsMultiSelectMode || !ReferenceEquals(vm.SelectedMediaItem, item) || !vm.SearchResults.Contains(item) ||
                desktop?.IsParentalFilterActive == true && item.IsProtected)
                _shelfInspector?.Close(immediately: true);
        }
        void SelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => CheckSelection();
        void ResultsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => CheckSelection();

        var overlay = new ShelfInspectorOverlay(owner, layer, item, origin, Motion(), () =>
        {
            vm.PropertyChanged -= SelectionChanged;
            vm.SearchResults.CollectionChanged -= ResultsChanged;
            item.PropertyChanged -= SelectionChanged;
            if (desktop != null)
                desktop.PropertyChanged -= SelectionChanged;
            if (preferences != null)
                preferences.Changed -= Refresh;
            _shelfInspector = null;
            if (this.IsAttachedToVisualTree())
                _resultsList?.Focus();
        }, preferences);
        _shelfInspector = overlay;
        vm.PropertyChanged += SelectionChanged;
        vm.SearchResults.CollectionChanged += ResultsChanged;
        item.PropertyChanged += SelectionChanged;
        if (desktop != null)
            desktop.PropertyChanged += SelectionChanged;
        if (preferences != null)
            preferences.Changed += Refresh;

        layer.Children.Add(overlay);
        return true;
    }
}
