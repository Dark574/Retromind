using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Retromind.Resources;

namespace Retromind.Views;

internal static class ItchChoiceDialog
{
    internal sealed record Choice<T>(T Value, string Label, bool Available = true);

    internal static async Task<Choice<T>?> ChooseAsync<T>(Window owner, string title, IReadOnlyList<Choice<T>> choices,
        string confirm, Choice<T>? initial = null, Control? details = null,
        Func<Choice<T>, Task<bool>>? confirmChoice = null)
    {
        if (!owner.IsVisible)
            return null;

        var rows = choices.Select(choice => new ListBoxItem
        {
            Content = new TextBlock { Text = choice.Label, TextWrapping = TextWrapping.Wrap },
            IsEnabled = choice.Available,
            Tag = choice
        }).ToArray();
        var list = new ListBox { ItemsSource = rows, MinHeight = 120, MaxHeight = details == null ? 420 : 310 };
        AutomationProperties.SetName(list, title);
        var apply = new Button { Content = confirm, Classes = { "accent" }, IsEnabled = false, IsDefault = true };
        var cancel = new Button { Content = Strings.Button_Cancel, IsCancel = true };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, apply }
        };
        var layout = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children = { list } };
        if (details != null)
            layout.Children.Add(details);
        layout.Children.Add(buttons);
        var dialog = new Window
        {
            Title = title,
            Width = 590,
            MinWidth = 440,
            MaxHeight = 680,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = layout
        };
        var confirming = false;
        list.SelectionChanged += (_, _) => UpdateApplyState();
        void UpdateApplyState() => apply.IsEnabled = !confirming &&
            list.SelectedItem is ListBoxItem { Tag: Choice<T> { Available: true } };
        if (initial != null)
            list.SelectedItem = rows.SingleOrDefault(row => ReferenceEquals(row.Tag, initial));
        apply.Click += async (_, _) =>
        {
            if (confirming || list.SelectedItem is not ListBoxItem { Tag: Choice<T> { Available: true } result })
                return;
            confirming = true;
            list.IsEnabled = false;
            if (details != null)
                details.IsEnabled = false;
            UpdateApplyState();
            try
            {
                if ((confirmChoice == null || await confirmChoice(result)) && dialog.IsVisible)
                    dialog.Close(result);
            }
            finally
            {
                confirming = false;
                list.IsEnabled = true;
                if (details != null)
                    details.IsEnabled = true;
                UpdateApplyState();
            }
        };
        cancel.Click += (_, _) => dialog.Close();
        return await dialog.ShowDialog<Choice<T>?>(owner);
    }
}
