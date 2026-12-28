using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class SearchAreaView : UserControl
{
    private SearchAreaViewModel? _currentViewModel;
    private ListBox? _resultsList;
    private readonly MediaItemContextMenuController? _itemMenu;
    private bool _isScopeDialogOpen;

    public SearchAreaView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        _resultsList = this.FindControl<ListBox>("ResultsList");
        if (_resultsList != null)
        {
            _resultsList.SizeChanged += OnResultsSizeChanged;
            _itemMenu = new MediaItemContextMenuController(this, _resultsList);
        }

        AddHandler(
            KeyDownEvent,
            OnResultsListKeyDown,
            RoutingStrategies.Tunnel);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_currentViewModel != null && !ReferenceEquals(_currentViewModel, DataContext))
        {
            _shelfInspector?.Close(immediately: true);
            _currentViewModel.RequestScrollIntoView -= OnRequestScrollIntoView;
            _currentViewModel.Dispose();
        }

        _currentViewModel = DataContext as SearchAreaViewModel;
        if (_currentViewModel != null)
        {
            _currentViewModel.RequestScrollIntoView -= OnRequestScrollIntoView;
            _currentViewModel.RequestScrollIntoView += OnRequestScrollIntoView;
            _resultsList ??= this.FindControl<ListBox>("ResultsList");
            if (_resultsList != null)
                _currentViewModel.ViewportWidth = _resultsList.Bounds.Width;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _shelfInspector?.Close(immediately: true);
        base.OnDetachedFromVisualTree(e);

        if (_currentViewModel != null)
            _currentViewModel.RequestScrollIntoView -= OnRequestScrollIntoView;

        _currentViewModel?.Dispose();
        _currentViewModel = null;
    }

    private void OnRequestScrollIntoView(MediaItem item)
    {
        var vm = _currentViewModel;
        if (vm == null)
            return;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(DataContext, vm) &&
                string.Equals(vm.SelectedMediaItem?.Id, item.Id, StringComparison.Ordinal))
            {
                ScrollItemIntoView(item);
            }
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    // Triggered by XAML "DoubleTapped" on a result tile.
    private void OnItemDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not SearchAreaViewModel { IsMultiSelectMode: false } vm)
            return;

        if (sender is not CoverGridTile { AllowsDoubleTap: true, DataContext: MediaItem item })
            return;

        // Keep selection in sync (useful for the detail panel on the right).
        vm.SelectedMediaItem = item;

        // Execute play request via command (keeps the ViewModel as the single source of truth).
        if (vm.PlayCommand.CanExecute(item))
            vm.PlayCommand.Execute(item);
    }

    private void OnItemPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not SearchAreaViewModel vm)
            return;

        if (sender is not Control { DataContext: MediaItem item })
            return;

        var updateKind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (updateKind is not PointerUpdateKind.LeftButtonPressed and
            not PointerUpdateKind.RightButtonPressed)
            return;

        if (vm.IsMultiSelectMode)
        {
            if (updateKind == PointerUpdateKind.LeftButtonPressed)
            {
                vm.SelectedMediaItem = item;
                vm.MultiSelection.Toggle(item);
                _resultsList?.Focus();
                e.Handled = true;
            }

            return;
        }

        vm.SelectedMediaItem = item;
        _resultsList?.Focus();

        e.Handled = true;

        if (updateKind == PointerUpdateKind.RightButtonPressed && sender is Control target)
            _itemMenu?.Request(target, new ContextRequestedEventArgs(e));
    }

    private void OnItemContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control target)
            _itemMenu?.Request(target, e);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SearchAreaViewModel vm)
        {
            _resultsList ??= this.FindControl<ListBox>("ResultsList");
            if (_resultsList != null)
                vm.ViewportWidth = _resultsList.Bounds.Width;
        }
    }

    private void OnResultsSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is SearchAreaViewModel vm)
        {
            _resultsList ??= this.FindControl<ListBox>("ResultsList");
            if (_resultsList != null)
                vm.ViewportWidth = _resultsList.Bounds.Width;
        }
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape ||
            DataContext is not SearchAreaViewModel { IsMultiSelectMode: true } vm)
        {
            return;
        }

        vm.IsMultiSelectMode = false;
        e.Handled = true;
    }

    private void OnMultiSelectModeClick(object? sender, RoutedEventArgs e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => _resultsList?.Focus(),
            Avalonia.Threading.DispatcherPriority.Input);
    }

    private void OnMultiSelectionActionClick(object? sender, RoutedEventArgs e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => _resultsList?.Focus(),
            Avalonia.Threading.DispatcherPriority.Input);
    }

    private void OnResultsListKeyDown(object? sender, KeyEventArgs e)
    {
        if (_resultsList?.IsKeyboardFocusWithin != true)
            return;

        if (DataContext is not SearchAreaViewModel vm)
            return;

        var items = vm.SearchResults;
        if (items.Count == 0)
            return;

        if (vm.IsMultiSelectMode && e.Key is Key.Enter or Key.Space)
        {
            if (vm.SelectedMediaItem != null)
                vm.MultiSelection.Toggle(vm.SelectedMediaItem);

            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space && vm.SelectedMediaItem is { } inspected && OpenInspector(inspected))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            var item = vm.SelectedMediaItem;
            if (item != null && vm.PlayCommand.CanExecute(item))
            {
                vm.PlayCommand.Execute(item);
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

        var next = items[targetIndex];
        vm.SelectedMediaItem = next;
        ScrollItemIntoView(next);
        e.Handled = true;
    }

    private void ScrollItemIntoView(MediaItem item)
    {
        if (DataContext is not SearchAreaViewModel vm)
            return;

        _resultsList ??= this.FindControl<ListBox>("ResultsList");
        if (_resultsList is null)
            return;

        var row = vm.ItemRows.FirstOrDefault(r => r.Items.Contains(item));
        if (row == null)
            return;

        _resultsList.ScrollIntoView(row);
    }

    internal void FocusItemList() => _resultsList?.Focus();

    private async void OnEditScopesClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SearchAreaViewModel vm)
            return;

        if (_isScopeDialogOpen)
            return;

        _isScopeDialogOpen = true;

        var owner = this.FindAncestorOfType<Window>() ?? TopLevel.GetTopLevel(this) as Window;
        var dialogVm = vm.CreateScopeDialogViewModel();
        var dialog = new SearchScopeDialogView { DataContext = dialogVm };

        dialogVm.RequestClose += result =>
        {
            if (result)
                vm.ApplyScopeSelection(dialogVm.GetSelectedNodeIds());
            dialog.Close(result);
        };

        void OnDialogClosed(object? _, EventArgs __)
        {
            dialog.Closed -= OnDialogClosed;
            _isScopeDialogOpen = false;
        }

        dialog.Closed += OnDialogClosed;

        if (owner == null)
        {
            dialog.Show();
            return;
        }

        await dialog.ShowDialog<bool>(owner);
    }

    private async void OnOpenFilterBuilderClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SearchAreaViewModel vm)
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

    private static Task<SearchQueryBuilderData> BuildBuilderDataAsync(SearchAreaViewModel vm)
    {
        var snapshot = new List<MediaItem>();
        foreach (var root in vm.RootNodesSnapshot)
            CollectItemsRecursive(root, snapshot);

        return Task.Run(() => SearchQueryBuilderHelper.BuildData(snapshot));
    }

    private static void CollectItemsRecursive(MediaNode node, ICollection<MediaItem> target)
    {
        foreach (var item in node.Items)
            target.Add(item);

        foreach (var child in node.Children)
            CollectItemsRecursive(child, target);
    }
}
