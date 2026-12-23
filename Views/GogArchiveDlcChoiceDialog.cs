using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores;

namespace Retromind.Views;

internal static class GogArchiveDlcChoiceDialog
{
    internal static string Summary(IReadOnlyCollection<GogManualArchiveChoice> choices, int unavailableDlc = 0)
    {
        var bytes = choices.Aggregate(0L, (total, choice) => StoreDiskSpaceHelper.SaturatingAdd(total, choice.DownloadBytes));
        var size = StoreDiskSpaceHelper.FormatByteSize(bytes);
        if (choices.Any(choice => choice.NeedsQueue && choice.EstimateIsUpperBound))
            size = string.Format(CultureInfo.CurrentCulture, GogArchiveStrings.Get("Family.SizeUpperBound", "up to {0}; unverified local files may be reusable"), size);
        var summary = string.Format(CultureInfo.CurrentCulture, GogArchiveStrings.Get("Family.Summary",
            "{0} selected · {1} already present · {2} already queued · {3} downloads\nRemaining download size: {4}"),
            choices.Count, choices.Count(choice => choice.Present), choices.Count(choice => choice.Pending),
            choices.Count(choice => choice.NeedsQueue), size);
        if (unavailableDlc > 0)
            summary += Environment.NewLine + string.Format(CultureInfo.CurrentCulture,
                GogArchiveStrings.Get("Family.UnverifiedDlc", "{0} DLCs could not be verified and their download sizes are unknown."), unavailableDlc);
        return summary;
    }

    internal static async Task<GogManualArchiveChoice[]?> ChooseAsync(Window owner, GogManualArchiveChoice main,
        IReadOnlyList<GogManualArchiveChoice> dlcs, CancellationToken ct, int unavailableDlc = 0)
    {
        var baseOnly = new RadioButton { Content = GogArchiveStrings.Get("Family.BaseOnly", "Base game only"), GroupName = "family",
            IsChecked = !main.Present, IsVisible = !main.Present };
        var all = new RadioButton { Content = main.Present ? GogArchiveStrings.Get("Family.AllDlcOnly", "All DLCs") :
            GogArchiveStrings.Get("Family.AllDlc", "Base game and all DLCs"), GroupName = "family" };
        var individual = new RadioButton { Content = main.Present ? GogArchiveStrings.Get("Family.SelectedDlcOnly", "Select individual DLCs…") :
            GogArchiveStrings.Get("Family.SelectedDlc", "Base game and selected DLCs…"), GroupName = "family", IsChecked = main.Present };
        var allPresentOrPending = main.Present && dlcs.All(choice => !choice.NeedsQueue);
        var picks = dlcs.Select(choice => (Choice: choice, Box: new CheckBox
        {
            IsChecked = allPresentOrPending,
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = choice.Download.Product.Title + " · " +
                (choice.Present ? GogArchiveStrings.Get("Family.Present", "Already present") :
                 choice.Pending ? GogArchiveStrings.Get("Family.Pending", "Already queued") : StoreDiskSpaceHelper.FormatByteSize(choice.DownloadBytes)) }
        })).ToArray();
        var list = new StackPanel { Spacing = 3 };
        foreach (var (_, box) in picks) list.Children.Add(box);
        var scroll = new ScrollViewer { MaxHeight = 330, Content = list, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
        var destination = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var confirm = new Button { Content = GogArchiveStrings.DownloadInstaller, IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = DownloadStrings.Cancel, IsCancel = true };
        var buttons = new StackPanel
        {
            Margin = new Thickness(18, 0, 18, 18), Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, confirm }
        };
        var contents = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 8, Children =
            {
                new TextBlock { Text = main.Download.Product.Title + (main.Present ? " · " + GogArchiveStrings.Get("Family.Present", "Already present") : ""),
                    FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = $"{main.Download.Platform} · {main.Download.Language}" },
                baseOnly, all, individual, scroll, summary, destination
            }
        };
        var layout = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        layout.Children.Add(new ScrollViewer { Content = contents });
        var window = new Window
        {
            Title = main.Present ? GogArchiveStrings.Get("Family.ChooseDlc", "Choose DLCs…") : GogArchiveStrings.DownloadInstaller,
            Width = 620, MinWidth = 390, MinHeight = 320, MaxHeight = 690,
            SizeToContent = SizeToContent.Height, Content = layout, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        GogManualArchiveChoice[] Selection() =>
            [main, .. picks.Where(pick => all.IsChecked == true || individual.IsChecked == true && pick.Box.IsChecked == true).Select(pick => pick.Choice)];
        void Refresh()
        {
            scroll.IsVisible = individual.IsChecked == true;
            var chosen = Selection();
            confirm.IsEnabled = chosen.Any(choice => choice.NeedsQueue);
            summary.Text = Summary(chosen, unavailableDlc);
            destination.Text = string.Join(Environment.NewLine, chosen.Where(choice => choice.NeedsQueue).Select(choice => choice.Download.RelativeDirectory).Distinct());
        }
        foreach (var button in new[] { baseOnly, all, individual }) button.IsCheckedChanged += (_, _) => Refresh();
        foreach (var (_, box) in picks) box.IsCheckedChanged += (_, _) => Refresh();
        confirm.Click += (_, _) => window.Close(Selection());
        cancel.Click += (_, _) => window.Close();
        Refresh();
        using var cancellation = ct.Register(() => Dispatcher.UIThread.Post(() => { if (window.IsVisible) window.Close(); }));
        ct.ThrowIfCancellationRequested();
        return await window.ShowDialog<GogManualArchiveChoice[]?>(owner);
    }
}
