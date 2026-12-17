using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Retromind.Views;

public partial class ConfirmView : Window
{
    public ConfirmView()
    {
        InitializeComponent();
    }

    internal void ShowDetails(IReadOnlyList<string> details, bool constrainWidth, string? heading = null)
    {
        Width = 620;
        if (constrainWidth)
            SizeToContent = SizeToContent.Height;
        Message.MaxWidth = 580;
        if (heading == null)
        {
            DetailsList.ItemsSource = details;
            DetailsList.IsVisible = true;
        }
        else
        {
            CollapsibleDetails.Header = heading;
            CollapsibleDetailsList.ItemsSource = details;
            CollapsibleDetails.IsVisible = true;
        }
    }

    internal void PreferCancel()
    {
        ConfirmButton.IsDefault = false;
        CancelButton.IsDefault = true;
        Opened += (_, _) => CancelButton.Focus();
    }

    private void OnOkClick(object? sender, RoutedEventArgs e)
    {
        Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Close(false);
    }
}
