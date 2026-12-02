using System;
using System.Collections.Generic;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retromind.Services.BigMode;
using Retromind.ViewModels;

namespace Retromind.Views;

/// <summary>A virtualized view of the shared BigMode library cursor for runtime themes.</summary>
public sealed class BigModeCoverGrid : CoverGridListBox
{
    public static readonly StyledProperty<double> MinimumTileWidthProperty =
        AvaloniaProperty.Register<BigModeCoverGrid, double>(nameof(MinimumTileWidth), 170,
            validate: value => double.IsFinite(value) && value >= 1);
    public static readonly StyledProperty<double> RowHeightProperty =
        AvaloniaProperty.Register<BigModeCoverGrid, double>(nameof(RowHeight), 240,
            validate: value => double.IsFinite(value) && value >= 1);
    public static readonly StyledProperty<bool> EnableGridNavigationProperty =
        AvaloniaProperty.Register<BigModeCoverGrid, bool>(nameof(EnableGridNavigation), true);

    public double MinimumTileWidth
    {
        get => GetValue(MinimumTileWidthProperty);
        set => SetValue(MinimumTileWidthProperty, value);
    }

    public double RowHeight
    {
        get => GetValue(RowHeightProperty);
        set => SetValue(RowHeightProperty, value);
    }

    public bool EnableGridNavigation
    {
        get => GetValue(EnableGridNavigationProperty);
        set => SetValue(EnableGridNavigationProperty, value);
    }

    private readonly object _navigationOwner = new();
    private BigModeViewModel? _viewModel;
    private IReadOnlyList<BigModeNavigationEntry>? _entries;
    private int _columns;
    private bool _selectionScrollQueued;
    private BigModeNavigationKey? _pressedKey;

    public BigModeCoverGrid()
    {
        AddHandler(PointerPressedEvent, OnTilePressed, RoutingStrategies.Tunnel);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateViewModel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Unsubscribe();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            UpdateViewModel();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateRows();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MinimumTileWidthProperty || change.Property == RowHeightProperty ||
            change.Property == EnableGridNavigationProperty)
            UpdateRows();
    }

    private void UpdateViewModel()
    {
        if (ReferenceEquals(_viewModel, DataContext))
            return;
        Unsubscribe();
        if (DataContext is not BigModeViewModel viewModel)
            return;
        _viewModel = viewModel;
        viewModel.PropertyChanged += OnViewModelChanged;
        UpdateRows();
    }

    private void Unsubscribe()
    {
        if (_viewModel == null)
            return;
        _viewModel.PropertyChanged -= OnViewModelChanged;
        _viewModel.ClearGridNavigation(_navigationOwner);
        _viewModel = null;
        _entries = null;
        _pressedKey = null;
        ItemsSource = null;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BigModeViewModel.NavigationEntries))
            UpdateRows();
        if (e.PropertyName == nameof(BigModeViewModel.SelectedEntryIndex) ||
            e.PropertyName == nameof(BigModeViewModel.IsHomeActive))
            QueueSelectionScroll();
    }

    private void UpdateRows()
    {
        if (_viewModel == null || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;
        var columns = Math.Max(1, (int)(Bounds.Width / MinimumTileWidth));
        if (EnableGridNavigation)
            _viewModel.SetGridNavigation(_navigationOwner, columns, Math.Max(1, (int)(Bounds.Height / RowHeight)));
        else
            _viewModel.ClearGridNavigation(_navigationOwner);

        var entries = _viewModel.NavigationEntries;
        if (_columns != columns || !ReferenceEquals(_entries, entries))
        {
            _columns = columns;
            _entries = entries;
            _pressedKey = null;
            var rows = new Row[entries.Count == 0 ? 0 : (entries.Count - 1) / columns + 1];
            for (var index = 0; index < rows.Length; index++)
                rows[index] = new Row(entries, index * columns, columns);
            ItemsSource = rows;
        }
        QueueSelectionScroll();
    }

    private void QueueSelectionScroll()
    {
        if (_selectionScrollQueued)
            return;
        _selectionScrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _selectionScrollQueued = false;
            if (_viewModel is not { IsHomeActive: false, SelectedEntryIndex: >= 0 } viewModel ||
                _entries == null || !ReferenceEquals(_entries, viewModel.NavigationEntries) ||
                viewModel.SelectedEntryIndex >= _entries.Count || !IsEffectivelyVisible)
                return;

            var index = viewModel.SelectedEntryIndex / _columns;
            if (ContainerFromIndex(index) is Control container && container.TranslatePoint(default, this) is { } top &&
                top.Y >= -0.5 && top.Y + container.Bounds.Height <= Bounds.Height + 0.5)
                return;

            ScrollIntoView(index);
        }, DispatcherPriority.Loaded);
    }

    private void OnTilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            e.Source is not Visual source)
            return;
        var tile = source as CoverGridTile ?? source.FindAncestorOfType<CoverGridTile>();
        if (tile?.DataContext is not BigModeNavigationEntry entry)
            return;

        var shouldOpen = e.ClickCount == 2 && _pressedKey == entry.Key;
        _pressedKey = entry.Key;
        if (tile.FindAncestorOfType<ListBoxItem>() is { } row &&
            tile.GetVisualParent() is Panel panel && IndexFromContainer(row) is >= 0 and var rowIndex)
        {
            var index = rowIndex * _columns + panel.Children.IndexOf(tile);
            if (index >= 0 && index < _viewModel.NavigationEntries.Count &&
                _viewModel.NavigationEntries[index].Key == entry.Key)
                _viewModel.SelectFromGrid(index);
            else
                _viewModel.SelectedEntry = entry;
        }
        else
            _viewModel.SelectedEntry = entry;
        if (shouldOpen && _viewModel.SelectedEntry?.Key == entry.Key)
            _viewModel.PlayCurrentCommand.Execute(null);
        e.Handled = true;
    }

    private sealed class Row(IReadOnlyList<BigModeNavigationEntry> entries, int start, int columns) : ICoverGridRow
    {
        public int ColumnCount => columns;
        public int ItemCount => Math.Min(columns, entries.Count - start);
        public object GetItem(int column) => entries[start + column];
    }
}
