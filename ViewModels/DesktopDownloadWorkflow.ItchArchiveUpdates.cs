using System;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Resources;
using Retromind.Services.Stores.Itch;

namespace Retromind.ViewModels;

internal sealed partial class DesktopDownloadWorkflow
{
    private CancellationTokenSource? _itchArchiveUpdateCancellation;
    private Task _itchArchiveUpdateTask = Task.CompletedTask;
    private string _itchArchiveUpdateText = "";
    private ItchArchiveTarget? _itchCheckTarget;

    private static ItchArchiveTarget? ItchTarget(Models.DownloadSettings? settings) =>
        settings?.ItchArchiveIdentity is { } id && settings.EffectiveItchArchiveDirectory is { } path
            ? new(path, id, settings.ItchArchiveInode, settings.ItchArchiveFileSystem) : null;

    internal void StartItchArchiveUpdates(string? product)
    {
        if (!_running || itch?.UpdateProvider is not { } provider || !_itchArchiveUpdateTask.IsCompleted ||
            !_archiveUpdateTask.IsCompleted || workspace.Settings.Downloads is not { ItchArchiveIdentity: not null } settings)
            return;
        var cancellation = new CancellationTokenSource();
        _itchArchiveUpdateCancellation = cancellation;
        _itchCheckTarget = ItchTarget(settings);
        _itchArchiveUpdateText = GameArchiveStrings.Get("ItchUpdates.Starting", "Checking itch.io archive…");
        _itchArchiveUpdateTask = RunItchArchiveUpdatesAsync(provider, settings, product, cancellation);
        ShowArchiveUpdateProgress();
    }

    private async Task RunItchArchiveUpdatesAsync(ItchProvider provider, Models.DownloadSettings settings, string? product,
        CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        var store = new ItchArchiveStore(AppPaths.DataRoot);
        var revision = provider.AccountRevision;
        var target = ItchTarget(settings);
        var failures = 0;
        var completed = 0;
        var total = 0;
        var outcome = GameArchiveStrings.Get("ItchUpdates.Completed", "itch.io archive check finished.");
        try
        {
            await store.CheckUpdatesAsync(settings, provider, product, batch =>
            {
                completed = batch.Completed;
                total = batch.Total;
                failures += System.Linq.Enumerable.Count(batch.Checks, check => check.Failure != null);
                // The worker delivers only persisted batches. Keep window lifetime
                // independent from the explicitly requested background operation.
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (!_running || revision != provider.AccountRevision || ItchTarget(workspace.Settings.Downloads) != target) return;
                    if (_gameArchiveWindow?.DataContext is GogArchiveInventoryViewModel model)
                        model.ApplyItchUpdateBatch(batch);
                    _itchArchiveUpdateText = string.Format(GameArchiveStrings.Get("ItchUpdates.Progress", "itch.io: {0:N0} of {1:N0} games checked"), batch.Completed, batch.Total);
                    ShowArchiveUpdateProgress();
                });
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = GameArchiveStrings.Get("ItchUpdates.Cancelled", "itch.io archive check cancelled.");
        }
        catch (Exception ex) when (ex is ItchException or System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            outcome = GameArchiveStrings.Get("ItchUpdates.Failed", "The itch.io archive check could not be completed.");
        }
        finally
        {
            await UiThreadHelper.InvokeAsync(() =>
            {
                _itchArchiveUpdateText = outcome + (total == 0 ? "" : " · " +
                    string.Format(GameArchiveStrings.Get("ItchUpdates.Progress", "itch.io: {0:N0} of {1:N0} games checked"), completed, total));
                if (failures != 0)
                    _itchArchiveUpdateText += " · " + string.Format(GameArchiveStrings.Get("ItchUpdates.Failures", "{0:N0} variant checks failed"), failures);
                _itchArchiveUpdateCancellation = null;
                _itchCheckTarget = null;
                ShowArchiveUpdateProgress();
            }).ConfigureAwait(false);
            cancellation.Dispose();
        }
    }
}
