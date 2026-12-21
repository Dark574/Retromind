using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class DownloadManagerView : Window
{
    public DownloadManagerView()
    {
        InitializeComponent();
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    private async void OnComponentIssuesClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadManagerViewModel.Entry { ComponentIssues: { } issues } })
            await DesktopDialogs.ShowInfoAsync(this, issues, showCopyButton: false);
    }
}
