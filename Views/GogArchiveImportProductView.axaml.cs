using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Retromind.Views;

public partial class GogArchiveImportProductView : Window
{
    public GogArchiveImportProductView()
    {
        InitializeComponent();
        Opened += (_, _) => ProductSearch.Focus();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close();
}
