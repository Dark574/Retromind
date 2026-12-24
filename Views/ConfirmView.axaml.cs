using System.Collections.Generic;
using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Retromind.Resources;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores;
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

    internal Func<GogFamilyRemovalChoice[]> ShowFamilyRemoval(ArchiveRemovalPlan main, GogArchiveOverview overview,
        IReadOnlyList<GogFamilyRemovalChoice> choices)
    {
        FamilyOptions.IsVisible = true;
        var all = new Button { Content = GogArchiveStrings.Get("Delete.SelectAllDlc", "Select all eligible DLCs") };
        var clear = new Button { Content = GogArchiveStrings.Get("Delete.ClearDlc", "Clear DLC selection") };
        FamilyOptions.Children.Add(new WrapPanel { ItemSpacing = 8, Children = { all, clear } });
        var rows = new StackPanel { Spacing = 6 };
        var boxes = choices.Select(choice => (Choice: choice, Box: new CheckBox
        {
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text =
                $"{choice.Plan.Title} · {choice.Plan.Version} · {choice.Plan.Platform} · {choice.Plan.Language} · " +
                StoreDiskSpaceHelper.FormatByteSize(choice.Plan.ExpectedBytes) + "\n" +
                string.Format(GogArchiveStrings.Get("Delete.ReplacementVersion", "Replacement: {0}"), choice.Replacement.VersionLabel) +
                (choice.UnclearOrder ? " · " + GogArchiveStrings.Get("Delete.UnclearOrder", "Version order unclear") : "") }
        })).ToArray();
        foreach (var (_, box) in boxes) rows.Children.Add(box);
        FamilyOptions.Children.Add(new ScrollViewer { MaxHeight = 220, Content = rows, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        GogFamilyRemovalChoice[] Selected() => boxes.Where(row => row.Box.IsChecked == true).Select(row => row.Choice).ToArray();
        void Refresh()
        {
            var prompt = GogArchiveInventoryViewModel.DescribeFamilyRemoval(main, overview, Selected());
            DataContext = prompt.Message;
            ShowDetails(prompt.Files, true, prompt.Heading, true);
        }
        var updatingSelection = false;
        foreach (var (_, box) in boxes)
            box.IsCheckedChanged += (_, _) => { if (!updatingSelection) Refresh(); };
        void SetSelection(bool selected)
        {
            updatingSelection = true;
            foreach (var (choice, box) in boxes)
                if (!selected || !choice.UnclearOrder) box.IsChecked = selected;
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
