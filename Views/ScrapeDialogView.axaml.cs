using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class ScrapeDialogView : Window
{
    public ScrapeDialogView()
    {
        InitializeComponent();
        Closed += OnWindowClosed;
    }

    private void CloseWindow(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (DataContext is ScrapeDialogViewModel { IsCommitting: true })
            e.Cancel = true;
        base.OnClosing(e);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (DataContext is IDisposable disposable)
            disposable.Dispose();
    }
}
