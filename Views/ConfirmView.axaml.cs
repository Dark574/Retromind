using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;

namespace Retromind.Views;

public partial class ConfirmView : Window
{
    public ConfirmView()
    {
        InitializeComponent();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    internal void ShowDetails(IReadOnlyList<string> details)
    {
        Width = 620;
        Message.MaxWidth = 580;
        DetailsList.ItemsSource = details;
        DetailsList.IsVisible = true;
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