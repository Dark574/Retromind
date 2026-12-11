using System;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Retromind.Resources;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class GogArchiveImportResultsView : Window
{
    public GogArchiveImportResultsView() => InitializeComponent();

    private async void OnCopyReport(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not GogArchiveImportResultsViewModel report)
            return;

        try
        {
            if (Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(report.BuildReport());
                CopyStatus.Text = GogArchiveStrings.Get("Import.Results.Copied", "Report copied.");
                return;
            }
        }
        catch (Exception)
        {
            // Clipboard availability depends on the windowing session.
        }
        CopyStatus.Text = GogArchiveStrings.Get("Import.Results.CopyFailed", "The report could not be copied.");
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
