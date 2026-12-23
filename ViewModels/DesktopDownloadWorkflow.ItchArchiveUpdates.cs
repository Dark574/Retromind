using System;
using System.Threading;
using System.Collections.Generic;
using System.Linq;
using Retromind.Views;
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
    private (long Account, Guid Session, long Revision, string Context)? _itchArchiveAccount;

    private static ItchArchiveTarget? ItchTarget(Models.DownloadSettings? settings) =>
        settings?.ItchArchiveIdentity is { } id && settings.EffectiveItchArchiveDirectory is { } path
            ? new(path, id, settings.ItchArchiveInode, settings.ItchArchiveFileSystem) : null;

    private static string FormatChoice(ItchDownloadPlan plan)
    {
        var order = plan.Archive!;
        var platform = order.Update!.Variant.Platform;
        var labels = new List<string> { order.Title, platform == "windows" ? "Windows" : "Linux" };
        if (order.Offer.Architecture(platform) is { } architecture) labels.Add(architecture);
        if (order.Offer.Channel is { Length: > 0 } channel) labels.Add(channel);
        labels.Add(GameArchiveStrings.FormatItchOfferVersion(order.Offer.Version, plan.BuildId));
        return string.Join(" · ", labels);
    }

    internal void StartItchArchiveUpdates(string? product) => StartItchArchiveUpdates(product, false);

    internal void StartItchArchiveUpdates(string? product, bool download) => StartItchArchiveUpdates(product, download, false);

    private void StartDetectedItchUpdate(string? product) => StartItchArchiveUpdates(product, true, true);

    private void StartItchArchiveUpdates(string? product, bool download, bool detected)
    {
        if (!_running || itch?.UpdateProvider is not { } provider || _itchArchiveUpdateCancellation != null ||
            _archiveUpdateCancellation != null || workspace.Settings.Downloads is not { GameArchiveDisabled: false, ItchArchiveIdentity: not null } settings)
            return;
        var cancellation = new CancellationTokenSource();
        _itchArchiveUpdateCancellation = cancellation;
        _itchCheckTarget = ItchTarget(settings);
        _itchArchiveUpdateText = GameArchiveStrings.Get("ItchUpdates.Starting", "Checking itch.io archive…");
        _itchArchiveUpdateTask = RunItchArchiveUpdatesAsync(provider, settings, product, cancellation, download, detected);
        ShowArchiveUpdateProgress();
    }

    private async Task RunItchArchiveUpdatesAsync(ItchProvider provider, Models.DownloadSettings settings, string? product,
        CancellationTokenSource cancellation, bool download, bool detected)
    {
        var ct = cancellation.Token;
        var store = new ItchArchiveStore(AppPaths.DataRoot);
        var revision = provider.AccountRevision;
        var target = ItchTarget(settings);
        var failures = 0;
        var completed = 0;
        var total = 0;
        var queued = 0;
        var checks = new List<ItchArchiveCheck>();
        long account = 0;
        Guid session = Guid.Empty;
        var outcome = GameArchiveStrings.Get("ItchUpdates.Completed", "itch.io archive check finished.");
        try
        {
            ItchDownloadPlan[] plans = [];
            if (detected && target != null && _itchArchiveAccount is { } known &&
                known.Revision == revision && known.Context == provider.ArchiveAccountContext)
            {
                plans = await Task.Run(() => store.UpdatePlans(settings, target, known.Context, known.Account, known.Session, product,
                    store.ReadUpdateChecks(settings, known.Context).Values.Where(check => check.Variant.Product == product), ct), ct).ConfigureAwait(false);
            }
            if (plans.Length == 0)
            {
                await store.CheckUpdatesAsync(settings, provider, product, batch =>
                {
                    if (download) checks.AddRange(batch.Checks);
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
                }, ct, (id, currentSession) => { account = id; session = currentSession; }, prepareDownload: download).ConfigureAwait(false);
                if (account > 0 && session != Guid.Empty && target != null && provider.ArchiveAccountContext is { } context &&
                    provider.AccountRevision == revision)
                {
                    _itchArchiveAccount = (account, session, revision, context);
                    if (download)
                        plans = await Task.Run(() => store.UpdatePlans(settings, target, context, account, session, product, checks, ct), ct).ConfigureAwait(false);
                }
            }
            if (download && plans.Length > 0)
            {
                await UiThreadHelper.InvokeAsync(async () =>
                {
                    if (!_running || revision != provider.AccountRevision || ItchTarget(workspace.Settings.Downloads) != target) return;
                    if (product != null && plans.Length > 1)
                    {
                        if (_gameArchiveWindow is not { IsVisible: true } owner) return;
                        var choices = plans.Select(plan => new ItchChoiceDialog.Choice<ItchDownloadPlan>(plan,
                            FormatChoice(plan))).ToArray();
                        var choice = await ItchChoiceDialog.ChooseAsync(owner, GameArchiveStrings.DownloadItchUpdates, choices,
                            Strings.ResourceManager.GetString("Itch.Archive.Enqueue", Strings.Culture) ?? "Queue archive download",
                            choices[0]);
                        plans = choice == null ? [] : [choice.Value];
                    }
                    if (!_running || ct.IsCancellationRequested || revision != provider.AccountRevision ||
                        ItchTarget(workspace.Settings.Downloads) != target) return;
                    queued = manager.EnqueueItchArchives(plans.Select(plan =>
                        (plan.Archive!.Update!.Variant.Product, plan.Archive.Update.Variant.Platform, plan)));
                }).ConfigureAwait(false);
            }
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
                if (download)
                    _itchArchiveUpdateText += " · " + string.Format(GameArchiveStrings.Get("ItchUpdates.Queued", "{0:N0} archive downloads queued"), queued);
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
