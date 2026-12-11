using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Retromind.Views;

public partial class GogArchiveImportProductView : Window
{
    private bool _initialSearchFocused;

    public GogArchiveImportProductView()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            ProductSearch.SelectAll();
            FocusSearchOnActivation();
        };
        Activated += (_, _) => FocusSearchOnActivation();
    }

    private void FocusSearchOnActivation() => Dispatcher.UIThread.Post(() =>
    {
        if (_initialSearchFocused || !IsVisible || !IsActive || !(ProductSearch.IsFocused || ProductSearch.Focus()))
            return;
        ProductSearch.SelectAll();
        _initialSearchFocused = true;
    }, DispatcherPriority.Input);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
