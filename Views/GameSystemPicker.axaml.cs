using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.VisualTree;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class GameSystemPicker : UserControl
{
    public static readonly StyledProperty<IEnumerable<GameSystemSelectionOption>?> OptionsProperty =
        AvaloniaProperty.Register<GameSystemPicker, IEnumerable<GameSystemSelectionOption>?>(nameof(Options));

    public static readonly StyledProperty<GameSystemSelectionOption?> SelectionProperty =
        AvaloniaProperty.Register<GameSystemPicker, GameSystemSelectionOption?>(
            nameof(Selection), defaultBindingMode: BindingMode.TwoWay);

    private INotifyCollectionChanged? _observedOptions;
    private bool _refreshing;

    public IEnumerable<GameSystemSelectionOption>? Options
    {
        get => GetValue(OptionsProperty);
        set => SetValue(OptionsProperty, value);
    }

    public GameSystemSelectionOption? Selection
    {
        get => GetValue(SelectionProperty);
        set => SetValue(SelectionProperty, value);
    }

    public GameSystemPicker() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ObserveOptions(Options as INotifyCollectionChanged);
        RefreshChoices();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ObserveOptions(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OptionsProperty && this.IsAttachedToVisualTree())
        {
            ObserveOptions(Options as INotifyCollectionChanged);
            RefreshChoices();
        }
        else if (change.Property == SelectionProperty && this.IsAttachedToVisualTree())
        {
            RefreshChoices();
        }
    }

    private void ObserveOptions(INotifyCollectionChanged? options)
    {
        if (_observedOptions != null)
            _observedOptions.CollectionChanged -= OnOptionsChanged;
        _observedOptions = options;
        if (_observedOptions != null)
            _observedOptions.CollectionChanged += OnOptionsChanged;
    }

    private void OnOptionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshChoices();

    private void OnFilterChanged(object? sender, TextChangedEventArgs e) => RefreshChoices();

    private void RefreshChoices()
    {
        if (Choices == null)
            return;

        _refreshing = true;
        try
        {
            Choices.ItemsSource = Options?
                .Where(option => option.Id == null || option == Selection || option.Matches(FilterBox.Text))
                .ToArray();
            Choices.SelectedItem = Selection;
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_refreshing && Choices.SelectedItem is GameSystemSelectionOption option)
            SetCurrentValue(SelectionProperty, option);
    }

    private void OnFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Down or Key.Enter && Choices.ItemCount > 0)
        {
            Choices.Focus();
            Choices.IsDropDownOpen = true;
            e.Handled = true;
        }
    }
}
