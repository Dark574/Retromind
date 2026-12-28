using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class MediaAreaView : UserControl
{
    private const double DragThreshold = 6.0;

    private MediaAreaViewModel? _currentViewModel;
    private ListBox? _mediaList;
    private readonly MediaItemContextMenuController? _itemMenu;
    private Control? _dragSource;
    private MediaItem? _draggedItem;
    private Point? _dragStartPoint;
    private PointerPressedEventArgs? _dragStartPressedEvent;
    private bool _dragInProgress;

    public MediaAreaView()
    {
        InitializeComponent();
        Extensions.SceneMotion.SetMode(this, _systemShelfMotion);
        AttachedToVisualTree += (_, _) => BindShelfPreferences();
        DetachedFromVisualTree += (_, _) =>
        {
            SetShelfPreferences(null);
            CloseShelfInspector(immediately: true);
        };

        _mediaList = this.FindControl<ListBox>("MediaList");
        if (_mediaList != null)
        {
            _mediaList.SizeChanged += OnMediaListSizeChanged;
            _itemMenu = new MediaItemContextMenuController(this, _mediaList);
        }

        AddHandler(
            KeyDownEvent,
            OnMediaListKeyDown,
            RoutingStrategies.Tunnel);

        // Ensure we run our scroll logic once the control is loaded.
        this.Loaded += OnLoadedOnce;
        DataContextChanged += OnDataContextChanged;
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    // transfers the double click to the view model
    private void OnItemDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control source && (source is Button || source.FindAncestorOfType<Button>() != null))
            return;
        if (sender is CoverGridTile { AllowsDoubleTap: true, DataContext: MediaItem item } &&
            DataContext is MediaAreaViewModel { IsMultiSelectMode: false } vm &&
            ReferenceEquals(vm.SelectedMediaItem, item) &&
            vm.DoubleClickCommand.CanExecute(null))
        {
            vm.DoubleClickCommand.Execute(null);
        }
    }

    private void OnItemPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MediaAreaViewModel vm)
            return;

        if (sender is not Control { DataContext: MediaItem item } tile)
            return;

        var updateKind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (updateKind is not PointerUpdateKind.LeftButtonPressed and
            not PointerUpdateKind.RightButtonPressed)
            return;

        if (updateKind == PointerUpdateKind.RightButtonPressed)
        {
            ResetItemDragState();
            return;
        }

        if (vm.IsMultiSelectMode)
        {
            ResetItemDragState();
            vm.SelectedMediaItem = item;
            vm.MultiSelection.Toggle(item);
            _mediaList?.Focus();
            e.Handled = true;
            return;
        }

        vm.SelectedMediaItem = item;
        _mediaList?.Focus();

        ResetItemDragState();
        _dragSource = tile;
        tile.DataContextChanged += OnDragSourceRecycled;
        tile.DetachedFromVisualTree += OnDragSourceRecycled;
        _draggedItem = item;
        _dragStartPoint = e.GetPosition(this);
        _dragStartPressedEvent = e;
        e.Handled = true;
    }

    private void OnItemContextMenuOpening(object? sender, CancelEventArgs e)
    {
        if (DataContext is MediaAreaViewModel { IsMultiSelectMode: true })
        {
            e.Cancel = true;
            return;
        }

        _mediaList?.Focus();
    }

    private void OnItemContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control target)
            _itemMenu?.Request(target, e);
    }

    private async void OnItemPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragInProgress || _draggedItem == null || _dragStartPoint == null || _dragStartPressedEvent == null)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ResetItemDragState();
            return;
        }

        var currentPosition = e.GetPosition(this);
        var delta = currentPosition - _dragStartPoint.Value;
        if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
            return;

        var window = this.FindAncestorOfType<MainWindow>();
        if (window == null)
        {
            ResetItemDragState();
            return;
        }

        _dragInProgress = true;
        try
        {
            await window.BeginMediaItemDragAsync(_draggedItem, _dragStartPressedEvent);
        }
        finally
        {
            ResetItemDragState();
        }
    }

    private void OnItemPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragInProgress)
            ResetItemDragState();
    }

    private void OnDragSourceRecycled(object? sender, EventArgs e)
    {
        if (!_dragInProgress)
            ResetItemDragState();
    }

    private void ResetItemDragState()
    {
        if (_dragSource is { } source)
        {
            source.DataContextChanged -= OnDragSourceRecycled;
            source.DetachedFromVisualTree -= OnDragSourceRecycled;
            _dragSource = null;
        }

        _draggedItem = null;
        _dragStartPoint = null;
        _dragStartPressedEvent = null;
        _dragInProgress = false;
    }
    
    /// <summary>
    /// Called once when the control is loaded to initialize viewport-related layout state.
    /// </summary>
    private void OnLoadedOnce(object? sender, RoutedEventArgs e)
    {
        // We only need this once per view instance.
        this.Loaded -= OnLoadedOnce;

        if (DataContext is not MediaAreaViewModel vm)
            return;

        _mediaList ??= this.FindControl<ListBox>("MediaList");
        if (_mediaList is null)
            return;

        vm.ViewportWidth = _mediaList.Bounds.Width;
        ScheduleInitialSelectionScroll(vm);
    }

    private void OnMediaListSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is MediaAreaViewModel vm)
        {
            _mediaList ??= this.FindControl<ListBox>("MediaList");
            if (_mediaList != null)
                vm.ViewportWidth = _mediaList.Bounds.Width;
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        CloseShelfInspector(immediately: true);
        (_mediaList as CoverGridListBox)?.CancelShelfMotion();
        ++_layoutToken;
        _viewportAnchor = null;
        if (_currentViewModel != null)
        {
            _currentViewModel.RequestScrollIntoView -= OnRequestScrollIntoView;
            _currentViewModel.GridLayoutChanging -= OnShelfLayoutChanging;
            _currentViewModel.GridLayoutChanged -= OnShelfLayoutChanged;
        }

        _currentViewModel = DataContext as MediaAreaViewModel;
        if (this.IsAttachedToVisualTree())
            BindShelfPreferences();
        if (_currentViewModel is { } vm)
        {
            vm.RequestScrollIntoView += OnRequestScrollIntoView;
            vm.GridLayoutChanging += OnShelfLayoutChanging;
            vm.GridLayoutChanged += OnShelfLayoutChanged;
            _mediaList ??= this.FindControl<ListBox>("MediaList");
            if (_mediaList is { Bounds.Width: > 0 })
            {
                vm.ViewportWidth = _mediaList.Bounds.Width;
                ScheduleInitialSelectionScroll(vm);
            }
        }
    }

    private void OnRequestScrollIntoView(MediaItem item)
    {
        var vm = _currentViewModel;
        if (vm == null)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(DataContext, vm) &&
                string.Equals(vm.SelectedMediaItem?.Id, item.Id, StringComparison.Ordinal))
            {
                ScrollItemIntoView(item);
            }
        }, DispatcherPriority.Background);
    }

    private void ScheduleInitialSelectionScroll(MediaAreaViewModel vm)
    {
        var item = vm.SelectedMediaItem;
        if (item == null)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(DataContext, vm) ||
                !string.Equals(vm.SelectedMediaItem?.Id, item.Id, StringComparison.Ordinal))
            {
                return;
            }

            ScrollItemIntoView(item);
        }, DispatcherPriority.Background);
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape ||
            DataContext is not MediaAreaViewModel { IsMultiSelectMode: true } vm)
        {
            return;
        }

        vm.IsMultiSelectMode = false;
        e.Handled = true;
    }

    private void OnMultiSelectModeClick(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(
            () => _mediaList?.Focus(),
            DispatcherPriority.Input);
    }

    private void OnMultiSelectionActionClick(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(
            () => _mediaList?.Focus(),
            DispatcherPriority.Input);
    }

    private void OnMediaListKeyDown(object? sender, KeyEventArgs e)
    {
        if (_mediaList?.IsKeyboardFocusWithin != true)
            return;

        if (DataContext is not MediaAreaViewModel vm)
            return;

        var items = vm.FilteredItems;
        if (items.Count == 0)
            return;

        if (vm.IsMultiSelectMode && e.Key is Key.Enter or Key.Space)
        {
            if (vm.SelectedMediaItem != null)
                vm.MultiSelection.Toggle(vm.SelectedMediaItem);

            e.Handled = true;
            return;
        }

        if (vm.ShowShelf && e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None && vm.SelectedMediaItem is { } selected &&
            OpenInspector(selected))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (vm.SelectedMediaItem != null && vm.DoubleClickCommand.CanExecute(null))
            {
                vm.DoubleClickCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        var selectedIndex = MediaGridNavigationHelper.FindSelectedIndex(items, vm.SelectedMediaItem);
        if (!MediaGridNavigationHelper.TryGetTargetIndex(
                e.Key,
                selectedIndex,
                items.Count,
                vm.ColumnCount,
                out var targetIndex))
        {
            return;
        }

        var item = items[targetIndex];
        vm.SelectedMediaItem = item;
        ScrollItemIntoView(item);
        e.Handled = true;
    }

    public void ScrollItemIntoView(MediaItem item)
    {
        if (DataContext is not MediaAreaViewModel vm)
            return;

        _mediaList ??= this.FindControl<ListBox>("MediaList");
        if (_mediaList is null)
            return;

        var row = vm.ItemRows.FirstOrDefault(r => r.Items.Contains(item));
        if (row == null)
            return;

        _mediaList.ScrollIntoView(row);
    }

    internal void FocusItemList() => _mediaList?.Focus();

    private async void OnOpenFilterBuilderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MediaAreaViewModel vm)
            return;

        var owner = this.FindAncestorOfType<Window>() ?? TopLevel.GetTopLevel(this) as Window;
        var builderData = await BuildBuilderDataAsync(vm);
        var builderVm = new SearchQueryBuilderViewModel(builderData.Fields, builderData.SuggestionsByField);
        var dialog = new SearchQueryBuilderDialogView { DataContext = builderVm };

        builderVm.RequestApply += result =>
            vm.SearchText = SearchQueryBuilderHelper.ApplyTokenToSearch(
                vm.SearchText,
                result.Token,
                result.ReplaceSearch,
                result.JoinOperator);
        builderVm.RequestClearSearch += () => vm.SearchText = string.Empty;

        if (owner == null)
        {
            dialog.Show();
            return;
        }

        await dialog.ShowDialog(owner);
    }

    private static Task<SearchQueryBuilderData> BuildBuilderDataAsync(MediaAreaViewModel vm)
    {
        var snapshot = vm.Node.Items.ToList();
        return Task.Run(() => SearchQueryBuilderHelper.BuildData(snapshot));
    }
}
