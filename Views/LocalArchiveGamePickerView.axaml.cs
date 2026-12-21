using Avalonia.Controls;
using Avalonia.Interactivity;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class LocalArchiveGamePickerView : Window
{
    public LocalArchiveGamePickerView()
    {
        InitializeComponent();
        Opened += (_, _) => GameSearch.Focus();
    }

    private void Confirm(object? sender, RoutedEventArgs args)
    {
        if (DataContext is LocalArchiveGamePickerViewModel { CanConfirm: true, Selected: { } selection })
            Close(selection);
    }

    private void Cancel(object? sender, RoutedEventArgs args) => Close();
}
