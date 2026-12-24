using System.Collections.Generic;
using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Retromind.Resources;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores.Gog;
using Retromind.ViewModels;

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

    internal Func<GogFamilyRemovalSelection[]> ShowFamilyRemoval(ArchiveRemovalPlan main, GogArchiveOverview overview,
        IReadOnlyList<GogFamilyRemovalChoice> choices)
    {
        FamilyOptions.IsVisible = true;
        FamilyOptions.Children.Add(new CheckBox
        {
            IsChecked = true, IsEnabled = false,
            Content = GogArchiveStrings.Get("Delete.MainSelected", "Main installer selected")
        });
        var all = new Button { Content = GogArchiveStrings.Get("Delete.SelectAllDlc", "Select all eligible DLCs"),
            IsEnabled = choices.Any(choice => choice.CanSelectAll) };
        var clear = new Button { Content = GogArchiveStrings.Get("Delete.ClearDlc", "Clear DLC selection") };
        FamilyOptions.Children.Add(new WrapPanel { ItemSpacing = 8, Children = { all, clear } });
        var rows = new StackPanel { Spacing = 6 };
        var boxes = choices.Select(choice =>
        {
            var label = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = GogArchiveInventoryViewModel.DescribeFamilyChoice(choice) };
            var box = new CheckBox { IsEnabled = choice.CanSelect };
            AutomationProperties.SetName(box, label.Text);
            if (choice.CanSelect)
            {
                box.Content = label;
                rows.Children.Add(box);
            }
            else
            {
                var row = new Grid { ColumnDefinitions = new("Auto,*"), Children = { box, label } };
                Grid.SetColumn(label, 1);
                rows.Children.Add(row);
            }
            return (Choice: choice, Box: box);
        }).ToArray();
        FamilyOptions.Children.Add(new ScrollViewer { MaxHeight = 210, Content = rows, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        var bulk = new HashSet<CheckBox>();
        GogFamilyRemovalSelection[] Selected() => boxes.Where(row => row.Choice.CanSelect && row.Box.IsChecked == true)
            .Select(row => new GogFamilyRemovalSelection(row.Choice, bulk.Contains(row.Box))).ToArray();
        void Refresh()
        {
            var prompt = GogArchiveInventoryViewModel.DescribeFamilyRemoval(main, overview, Selected());
            DataContext = prompt.Message;
            ShowDetails(prompt.Files, true, prompt.Heading, true);
            clear.IsEnabled = boxes.Any(row => row.Box.IsChecked == true);
        }
        var updatingSelection = false;
        foreach (var (_, box) in boxes)
            box.IsCheckedChanged += (_, _) =>
            {
                if (updatingSelection) return;
                bulk.Remove(box);
                Refresh();
            };
        void SetSelection(bool selected)
        {
            updatingSelection = true;
            if (!selected) bulk.Clear();
            foreach (var (choice, box) in boxes)
            {
                if (!selected) box.IsChecked = false;
                else if (choice.CanSelectAll && box.IsChecked != true)
                {
                    bulk.Add(box);
                    box.IsChecked = true;
                }
            }
            updatingSelection = false;
            Refresh();
        }
        all.Click += (_, _) => SetSelection(true);
        clear.Click += (_, _) => SetSelection(false);
        Refresh();
        return Selected;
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
