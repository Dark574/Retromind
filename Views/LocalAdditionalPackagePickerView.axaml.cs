using Avalonia.Controls;
using Avalonia.Interactivity;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class LocalAdditionalPackagePickerView : Window
{
    public LocalAdditionalPackagePickerView() => InitializeComponent();

    private void Cancel(object? sender, RoutedEventArgs args) => Close(false);
    private void Accept(object? sender, RoutedEventArgs args)
    {
        if (DataContext is LocalAdditionalPackagePickerViewModel { Ready: true })
            Close(true);
    }
}
