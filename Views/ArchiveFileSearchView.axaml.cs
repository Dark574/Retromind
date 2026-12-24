using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Retromind.Views;

public partial class ArchiveFileSearchView : Window
{
    public ArchiveFileSearchView() => InitializeComponent();

    private void OnClose(object? sender, RoutedEventArgs args) => Close();
}
