using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopDownloadWorkflow
{
    private Window? _updateWindow;
    private Window? _installerPicker;

    private void ShowUpdates(Window owner)
    {
        if (!CanShowDownloadWindow(owner))
            return;
        if (_updateWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        var dialog = new DownloadUpdatesView();
        var model = new DownloadUpdatesViewModel(CheckUpdatesAsync, (result, chosen, ct) =>
            QueueUpdatesAsync(dialog, result, chosen, ct));
        dialog.DataContext = model;
        StartOnFirstOpen(dialog, () => model.Check.Execute(null));
        dialog.Closed += (_, _) => _updateWindow = null;
        _updateWindow = dialog;
        dialog.Show(owner);
    }

    internal async Task<DownloadUpdateCheck> CheckUpdatesAsync(IProgress<DownloadUpdateProgress> progress, CancellationToken ct)
    {
        var items = AllItems().Where(item => workspace.FindParentNode(item) != null).ToArray();
        var gogs = items.Where(GogMediaItemStateHelper.CanCheckUpdates).ToArray();
        var epics = items.Where(EpicMediaItemStateHelper.CanCheckUpdates).ToArray();
        var incomplete = false;
        var uiSlice = Stopwatch.StartNew();
        for (var index = 0; index < gogs.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var item = gogs[index];
            progress.Report(new(DownloadUpdatePhase.GogGames, index, gogs.Length, item.Title));
            await YieldIfNeededAsync();
            var result = await gog.CheckGogUpdatesForItemCoreAsync(item, force: true, ct, notifyUpdateFound: false);
            if (result is not (GogUpdateResult.UpToDate or GogUpdateResult.UpdateAvailable))
                incomplete = true;
        }
        if (gogs.Length != 0)
            progress.Report(new(DownloadUpdatePhase.GogGames, gogs.Length, gogs.Length));

        if (epics.Length != 0)
        {
            ct.ThrowIfCancellationRequested();
            progress.Report(new(DownloadUpdatePhase.EpicCatalog));
            try
            {
                if (!await epic.HasUpdateSessionAsync(ct))
                    incomplete = true;
                else
                {
                    var updates = await epic.GetQueuedUpdateCatalogAsync(ct);
                    var changed = false;
                    for (var index = 0; index < epics.Length; index++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var item = epics[index];
                        progress.Report(new(DownloadUpdatePhase.EpicGames, index, epics.Length, item.Title));
                        await YieldIfNeededAsync();
                        if (workspace.FindParentNode(item) == null || EpicMediaItemStateHelper.TryGetGameId(item) is not { } id ||
                            !updates.TryGetValue(id, out var status) || !epic.IsCurrentUpdateCatalog(updates))
                        {
                            incomplete = true;
                            continue;
                        }
                        changed |= epic.ApplyEpicUpdateCheckMetadata(item, status, notifyUpdateFound: false);
                    }
                    progress.Report(new(DownloadUpdatePhase.EpicGames, epics.Length, epics.Length));
                    if (changed)
                    {
                        workspace.MarkLibraryDirtyAndSaveSoon();
                        workspace.RefreshActions();
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { incomplete = true; }
        }

        var games = gogs.Concat(epics).Select(InstalledOffer).OfType<InstalledUpdateOffer>()
            .OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        ct.ThrowIfCancellationRequested();
        var itchChecks = await CheckItchUpdatesAsync(items, force: true, ct, progress);
        incomplete |= itchChecks.Any(check => check.Result.IsIncomplete);
        return new(games, incomplete, ItchChecks: itchChecks);

        async ValueTask YieldIfNeededAsync()
        {
            if (uiSlice.ElapsedMilliseconds < 100)
                return;
            await Dispatcher.Yield(DispatcherPriority.Background);
            ct.ThrowIfCancellationRequested();
            uiSlice.Restart();
        }
    }

    private static InstalledUpdateOffer? InstalledOffer(MediaItem item)
    {
        var store = GogMediaItemStateHelper.HasUpdateAvailable(item) ? DownloadStore.Gog :
            EpicMediaItemStateHelper.HasUpdateAvailable(item) ? DownloadStore.Epic : (DownloadStore?)null;
        var id = store == DownloadStore.Gog ? GogMediaItemStateHelper.TryGetGameId(item) :
            EpicMediaItemStateHelper.TryGetGameId(item);
        return store is { } provider && id != null &&
            item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreAvailableRevision) is { Length: > 0 } revision
            ? new(item, item.Title, provider, id, revision) : null;
    }

    private async Task<int> QueueUpdatesAsync(Window owner, DownloadUpdateCheck result,
        IReadOnlyList<DownloadUpdatesViewModel.Row> chosen, CancellationToken ct)
    {
        var installed = chosen.Select(row => row.Game).OfType<InstalledUpdateOffer>().ToArray();
        var itchItems = chosen.Select(row => row.Itch).OfType<ItchUpdateCheckRow>()
            .Where(offer => offer.CanQueue).Select(offer => offer.Item!).ToArray();
        if (installed.Length == 0)
            return await QueueSelectedItchAsync();
        var prompt = string.Format(GogArchiveStrings.Get("Updates.QueueGames", "Queue {0} game updates?"), installed.Length);
        if (!await DesktopDialogs.ShowConfirmAsync(owner, prompt) || ct.IsCancellationRequested)
            return 0;

        var added = 0;
        foreach (var game in installed)
        {
            if (workspace.FindParentNode(game.Item) != null && InstalledOffer(game.Item) is { } offer &&
                offer.Revision == game.Revision && offer.Store == game.Store && offer.StoreId == game.StoreId)
            {
                if (await manager.EnqueueAsync(game.Item.Id, game.Store, DownloadKind.Update, game.Revision, storeGameId: game.StoreId))
                    added++;
            }
        }
        return added + await QueueSelectedItchAsync();

        async Task<int> QueueSelectedItchAsync()
        {
            if (itch == null)
                return 0;
            var count = 0;
            foreach (var item in itchItems)
            {
                if (ct.IsCancellationRequested)
                    break;
                if (await itch.QueueReplacementAsync(item, owner, ct))
                    count++;
            }
            return count;
        }
    }

    private void ShowInstallerPicker(Window owner, string? productId, GogArchiveOfferSnapshot? known)
    {
        if (!CanShowDownloadWindow(owner))
            return;
        if (_installerPicker is { } existing)
        {
            if (productId != null && existing.DataContext is GogInstallerPickerViewModel picker)
                picker.OpenForProduct(productId, known);
            existing.Activate();
            return;
        }
        if (gogArchive == null)
            return;

        var dialog = new GogInstallerPickerView();
        var model = new GogInstallerPickerViewModel(
            (catalog, id, ct) => ReadInstallerPickerAsync(gogArchive, _cleanupArchive, () => workspace.Settings.Downloads, catalog, id, ct),
            QueueAsync,
            (snapshot, ct) => workspace.Settings.Downloads is { } settings
                ? GogArchiveDownloadPlanning.IsCurrentAsync(gogArchive, _cleanupArchive, snapshot, settings, ct)
                : Task.FromResult(false));
        var archiveModel = owner.DataContext as GogArchiveInventoryViewModel;
        if (archiveModel != null)
        {
            model.SetInstallerPresence(archiveModel.InstallerPresence);
            archiveModel.PropertyChanged += RefreshInstallerPresence;
        }
        dialog.DataContext = model;
        StartOnFirstOpen(dialog, () => model.OpenForProduct(productId, known));
        dialog.Closed += (_, _) =>
        {
            if (archiveModel != null)
                archiveModel.PropertyChanged -= RefreshInstallerPresence;
            model.Dispose();
            _installerPicker = null;
        };
        _installerPicker = dialog;
        dialog.Show(owner);

        void RefreshInstallerPresence(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(GogArchiveInventoryViewModel.InstallerPresence))
                model.SetInstallerPresence(archiveModel!.InstallerPresence);
        }

        async Task<GogInstallerPickerViewModel.QueueResult> QueueAsync(GogArchiveOfferSnapshot snapshot, GogArchiveUpdatePlan plan,
            bool dlcOnly, CancellationToken ct)
        {
            if (workspace.Settings.Downloads != snapshot.Settings || snapshot.Settings.GameArchiveDisabled)
                return new(0);
            var family = await GogArchiveDownloadPlanning.PrepareManualFamilyAsync(gogArchive, _cleanupArchive, snapshot,
                plan, dlcOnly, manager.IsManualArchiveDownloadPending, ct);
            if (family == null)
                return new(0);
            var (preparedSnapshot, main, dlcs, unavailableDlc) = family;
            GogManualArchiveChoice[]? selected;
            if (dlcs.Length != 0)
                selected = await GogArchiveDlcChoiceDialog.ChooseAsync(dialog, main, dlcs, ct, unavailableDlc);
            else if (!main.NeedsQueue)
            {
                var message = GogArchiveDlcChoiceDialog.Summary([main], unavailableDlc);
                if (main.Present)
                    message += Environment.NewLine + GogArchiveStrings.Get("Family.NoDlc", "No additional matching DLC installers are available.");
                await DesktopDialogs.ShowInfoAsync(dialog, message, showCopyButton: false);
                return new(0, main.Present ? 1 : 0, main.Pending ? 1 : 0);
            }
            else
            {
                var prompt = GogArchiveDlcChoiceDialog.Summary([main], unavailableDlc) + Environment.NewLine +
                    $"{main.Download.Product.Title} · {main.Download.Platform} · {main.Download.Language} → {main.Download.RelativeDirectory}";
                if (main.Planned.CreatesDirectory)
                    prompt += Environment.NewLine + GogArchiveStrings.Get("Queue.CreateDirectory",
                        "Confirm to create the listed new folders. Assign an existing folder in the import assistant first if applicable.");
                var restricted = main.Download.Reason == GogArchiveDownloadReason.RestrictedArchiveOffer;
                if (restricted)
                    prompt += Environment.NewLine + Environment.NewLine + GogArchiveStrings.Get("Picker.RestrictedConfirm",
                        "Archive these installers with local integrity evidence only? GOG does not provide complete checksums. These packages will not be marked current or eligible for automatic removal.");
                selected = await DesktopDialogs.ShowConfirmAsync(dialog, prompt, preferCancel: restricted) ? [main] : null;
            }
            if (selected == null) return new(0, Cancelled: true);
            if (ct.IsCancellationRequested || workspace.Settings.Downloads is not { } settings ||
                !await GogArchiveDownloadPlanning.IsCurrentAsync(gogArchive, _cleanupArchive, preparedSnapshot, settings, ct))
                return new(0);
            return new(manager.EnqueueArchives(selected.Where(choice => choice.NeedsQueue).Select(choice => choice.Download), manualSelection: true),
                selected.Count(choice => choice.Present), selected.Count(choice => choice.Pending));
        }
    }

    internal static async Task<GogArchiveOfferSnapshot?> ReadInstallerPickerAsync(GogArchiveInventory archive,
        GogArchiveManifestStore store, Func<DownloadSettings?> getSettings, GogArchiveOfferSnapshot? known,
        string? productId, CancellationToken ct)
    {
        if (getSettings() is not { GameArchiveDisabled: false } settings || !GogArchiveTarget.Capture(settings).IsConfirmed)
            return null;
        var overview = await store.LoadOverviewAsync(settings, ct);
        if (!overview.CanCompare)
            return null;
        var catalog = known?.Settings == settings &&
            ReferenceEquals(known.Comparison.AccountGeneration, archive.ComparisonAccountGeneration) &&
            known.Comparison.AccountProducts.Any(product => product.Id == productId) ? known.Comparison.AccountProducts : null;
        var result = await archive.CompareArchiveAsync(store, settings, overview, productId, ct: ct,
            onlySelected: true, knownCatalog: catalog, includeCurrentDownload: true);
        return getSettings() == settings ? new(settings, overview, result) : null;
    }
}
