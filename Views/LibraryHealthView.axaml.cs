using System;
using System.Threading.Tasks;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class LibraryHealthView : Window
{
    private LibraryHealthViewModel? _viewModel;

    public LibraryHealthView()
    {
        InitializeComponent();
        foreach (var grip in this.FindControl<Grid>("FindingsHeader")!.Children.OfType<Thumb>())
        {
            var column = Grid.GetColumn(grip);
            double? startX = null;
            double originalWidth = 0;
            grip.AddHandler(PointerPressedEvent, (_, args) =>
            {
                if (_viewModel is not { } model || !args.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
                startX = args.GetPosition(this).X;
                originalWidth = model.ColumnWidthAt(column);
                grip.Focus();
                args.Pointer.Capture(grip);
                args.Handled = true;
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
            grip.AddHandler(PointerMovedEvent, (_, args) =>
            {
                if (startX is { } origin && args.Pointer.Captured == grip)
                    _viewModel?.ResizeColumn(column, originalWidth + args.GetPosition(this).X - origin);
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
            grip.AddHandler(PointerReleasedEvent, (_, args) =>
            {
                if (args.Pointer.Captured != grip || args.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
                args.Pointer.Capture(null);
                args.Handled = true;
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
            grip.PointerCaptureLost += (_, _) => startX = null;
            grip.KeyDown += (_, args) =>
            {
                if (_viewModel is not { } model || args.Key is not (Key.Left or Key.Right)) return;
                model.ResizeColumn(column, model.ColumnWidthAt(column) + (args.Key == Key.Left ? -12 : 12));
                args.Handled = true;
            };
        }
        DataContextChanged += OnDataContextChanged;
        Opened += OnOpened;
        Closed += OnClosed;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachViewModel();
        _viewModel = DataContext as LibraryHealthViewModel;
        if (_viewModel == null)
            return;

        _viewModel.RequestClose += CloseFromViewModel;
        _viewModel.RequestCopy += CopyToClipboardAsync;
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        if (_viewModel != null)
            await _viewModel.LoadAsync();
    }

    private void CloseFromViewModel() => Close();

    private async Task CopyToClipboardAsync(string text)
    {
        if (Clipboard != null)
            await Clipboard.SetTextAsync(text);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        DetachViewModel();
    }

    private void DetachViewModel()
    {
        if (_viewModel == null)
            return;

        _viewModel.RequestClose -= CloseFromViewModel;
        _viewModel.RequestCopy -= CopyToClipboardAsync;
        _viewModel.Dispose();
        _viewModel = null;
    }
}
