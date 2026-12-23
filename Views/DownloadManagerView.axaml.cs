using System.Linq;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class DownloadManagerView : Window
{
    // At small window sizes the optional controls may scroll vertically.
    // Reserve room for the queue even when a recovery decision is visible.
    public static FuncMultiValueConverter<object?, double> HeaderHeightLimit { get; } = new(values =>
        values.ToArray() is [double height, bool recoveryVisible] ? height * (recoveryVisible ? 0.31 : 0.56) : 0);
    public static FuncValueConverter<double, double> RecoveryHeightLimit { get; } = new(height => height * 0.32);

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
