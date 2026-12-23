using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Retromind.Resources;
using Retromind.Services.Downloads;
using Retromind.ViewModels;

namespace Retromind.Views;

// Present an explicitly started order without introducing a second transfer or
// installation service. Closing the window leaves its durable order reachable.
internal static class DirectDownloadProgress
{
    internal static void Show(Window owner, DownloadManagerService manager, Guid jobId, string title)
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var progress = new ProgressBar { Minimum = 0, Maximum = 100, IsIndeterminate = true };
        var amount = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var cancel = new Button { Content = DownloadStrings.Cancel };
        var retry = new Button { Content = DownloadStrings.Retry, IsVisible = false };
        var close = new Button { Content = Strings.Button_Close, IsDefault = true };
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, retry, close }
        };
        var content = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children = { status, detail, progress, amount, actions } };
        var window = new Window
        {
            Title = title + " · " + DownloadStrings.Install, Width = 480, MinWidth = 340,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = content
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        DownloadManagerViewModel.Entry? entry = null;
        void Refresh()
        {
            var current = manager.Snapshot().FirstOrDefault(row => row.Job.Id == jobId);
            if (current.Job == null)
            {
                status.Text = DownloadStrings.Unavailable;
                cancel.IsEnabled = retry.IsVisible = progress.IsIndeterminate = false;
                timer.Stop();
                return;
            }
            if (entry == null) entry = new(current.Job, title, current.Progress);
            else entry.Refresh(current.Job, current.Progress);
            status.Text = entry.Status;
            detail.Text = entry.Reason;
            amount.Text = string.Join(" · ", new[] { entry.Data, entry.Speed }.Where(text => !string.IsNullOrEmpty(text)));
            progress.IsIndeterminate = entry.Indeterminate || current.Job.State == DownloadState.Queued;
            progress.Value = entry.Percent;
            cancel.IsEnabled = !current.Job.ItchCommitStarted && current.Job.State is
                DownloadState.Queued or DownloadState.Downloading or DownloadState.WaitingForWindow or
                DownloadState.WaitingForSpace or DownloadState.WaitingForGame or DownloadState.Paused or DownloadState.Failed;
            retry.IsVisible = current.Job.State is DownloadState.Failed or DownloadState.Paused;
            retry.Content = current.Job.State == DownloadState.Paused ? DownloadStrings.Resume : DownloadStrings.Retry;
            if (current.Job.State is DownloadState.Completed or DownloadState.Cancelled)
            {
                progress.IsIndeterminate = false;
                if (current.Job.State == DownloadState.Completed) progress.Value = 100;
                timer.Stop();
            }
        }
        timer.Tick += (_, _) => Refresh();
        cancel.Click += (_, _) => { manager.Change(jobId, DownloadAction.Cancel); Refresh(); };
        retry.Click += (_, _) =>
        {
            manager.Change(jobId, entry?.Job.State == DownloadState.Paused ? DownloadAction.Resume : DownloadAction.Retry);
            Refresh();
        };
        close.Click += (_, _) => window.Close();
        window.Closed += (_, _) => timer.Stop();
        window.Show(owner);
        Refresh();
        timer.Start();
    }
}
