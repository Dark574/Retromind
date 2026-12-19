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

    internal void ShowDetails(IReadOnlyList<string> details, bool constrainWidth, string? heading = null, bool expand = false)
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
            CollapsibleDetails.IsExpanded = expand;
        }
    }

    internal void PreferCancel()
    {
        ConfirmButton.IsDefault = false;
        CancelButton.IsDefault = true;
        Opened += (_, _) => CancelButton.Focus();
    }

    internal void SetButtonLabels(string? confirm, string? cancel)
    {
        if (confirm == null && cancel == null)
            return;

        MinWidth = 440;
        Message.MaxWidth = 400;
        SetLabel(ConfirmButton, confirm);
        SetLabel(CancelButton, cancel);

        static void SetLabel(Button button, string? label)
        {
            if (label == null)
                return;
            button.Content = label;
            button.MinWidth = 80;
            button.Width = double.NaN;
        }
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
