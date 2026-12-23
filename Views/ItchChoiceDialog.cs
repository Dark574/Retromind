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
    internal sealed record ChoiceAction<T>(string Label, Func<T, bool> IsAvailable,
        Func<Window, Choice<T>, Task<bool>> Execute, bool ClosesOnSuccess = true);

    internal static async Task<Choice<T>?> ChooseAsync<T>(Window owner, string title, IReadOnlyList<Choice<T>> choices,
        string confirm, Choice<T>? initial = null, Control? details = null,
        Func<Choice<T>, Task<bool>>? confirmChoice = null, Func<T, bool>? canConfirm = null,
        IReadOnlyList<ChoiceAction<T>>? extraActions = null, bool compactSingleChoice = false)
    {
        if (!owner.IsVisible)
            return null;

        var rows = choices.Select(choice => new ListBoxItem
        {
            Content = new TextBlock { Text = choice.Label, TextWrapping = TextWrapping.Wrap },
            IsEnabled = choice.Available,
            Tag = choice
        }).ToArray();
        var list = new ListBox { ItemsSource = rows, MinHeight = compactSingleChoice ? 0 : 120, MaxHeight = compactSingleChoice ? 100 : details == null ? 420 : 310 };
        AutomationProperties.SetName(list, title);
        var apply = new Button { Content = confirm, Classes = { "accent" }, IsEnabled = false, IsDefault = true };
        var cancel = new Button { Content = Strings.Button_Cancel, IsCancel = true };
        var actions = (extraActions ?? []).Select(action => (Action: action, Button: new Button
        {
            Content = action.Label, IsEnabled = false, IsVisible = false
        })).ToArray();
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, apply }
        };
        var layout = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children = { list } };
        if (details != null)
            layout.Children.Add(details);
        if (actions.Length > 0)
        {
            var alternatives = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 6 };
            foreach (var (_, button) in actions)
                alternatives.Children.Add(button);
            layout.Children.Add(alternatives);
        }
        Control content = layout;
        if (details == null && actions.Length == 0)
        {
            layout.Children.Add(buttons);
        }
        else
        {
            buttons.Margin = new Thickness(18, 0, 18, 18);
            var scrollable = new DockPanel();
            DockPanel.SetDock(buttons, Dock.Bottom);
            scrollable.Children.Add(buttons);
            scrollable.Children.Add(new ScrollViewer { Content = layout });
            content = scrollable;
        }
        var dialog = new Window
        {
            Title = title,
            Width = 590,
            MinWidth = 440,
            MaxHeight = 680,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = content
        };
        var confirming = false;
        list.SelectionChanged += (_, _) => UpdateActions();
        Choice<T>? Selected() => (list.SelectedItem as ListBoxItem)?.Tag as Choice<T>;
        void UpdateActions()
        {
            var picked = Selected();
            var selectable = picked is { Available: true };
            apply.IsVisible = canConfirm == null || !selectable || canConfirm(picked!.Value);
            apply.IsEnabled = !confirming && selectable && apply.IsVisible;
            foreach (var (action, button) in actions)
            {
                button.IsVisible = selectable && action.IsAvailable(picked!.Value);
                button.IsEnabled = !confirming && button.IsVisible;
            }
        }
        if (initial != null)
            list.SelectedItem = rows.SingleOrDefault(row => ReferenceEquals(row.Tag, initial));
        apply.Click += async (_, _) => await RunActionAsync(apply,
            (_, choice) => confirmChoice?.Invoke(choice) ?? Task.FromResult(true), closesOnSuccess: true);
        foreach (var (action, button) in actions)
            button.Click += async (_, _) => await RunActionAsync(button, action.Execute, action.ClosesOnSuccess);

        async Task RunActionAsync(Button button, Func<Window, Choice<T>, Task<bool>> execute, bool closesOnSuccess)
        {
            if (confirming || !button.IsEnabled || Selected() is not { Available: true } result)
                return;
            confirming = true;
            list.IsEnabled = false;
            if (details != null)
                details.IsEnabled = false;
            UpdateActions();
            try
            {
                if (await execute(dialog, result) && closesOnSuccess && dialog.IsVisible)
                    dialog.Close(result);
            }
            finally
            {
                confirming = false;
                list.IsEnabled = true;
                if (details != null)
                    details.IsEnabled = true;
                UpdateActions();
            }
        }
        cancel.Click += (_, _) => dialog.Close();
        return await dialog.ShowDialog<Choice<T>?>(owner);
    }
}
