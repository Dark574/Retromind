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
    private GogArchiveOfferSnapshot? _knownArchiveUpdates;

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
        if (gogArchive == null || workspace.Settings.Downloads is not { } settings || !GogArchiveTarget.Capture(settings).IsConfirmed)
            return new(games, null, incomplete, ItchChecks: itchChecks);

        ct.ThrowIfCancellationRequested();
        progress.Report(new(DownloadUpdatePhase.ArchiveMetadata));
        var local = await _archiveHealth.CheckArchiveAsync(settings, ct, new LocalArchiveUpdateProgress(progress));
        var overview = local.Overview ?? await _cleanupArchive.LoadOverviewAsync(settings, ct);
        if (!overview.CanCompare)
            return await FinishArchiveAsync(null,
                GogArchiveStrings.Get("Manifest." + overview.Manifest.Status, overview.Manifest.Status.ToString()));
        if (overview.Manifest.Assignments.IsEmpty)
            return await FinishArchiveAsync(null,
                GogArchiveStrings.Get("Updates.NoArchiveProducts", "There are no registered archive products."));
        if (workspace.Settings.Downloads != settings)
            return new(games, null, incomplete, GogArchiveStrings.Get("Comparison.ArchiveChanged", "The archive changed."), itchChecks, local);

        ct.ThrowIfCancellationRequested();
        progress.Report(new(DownloadUpdatePhase.ArchiveComparison));
        var resultArchive = await gogArchive.CompareArchiveAsync(_cleanupArchive, settings, overview,
            progress: new ArchiveUpdateProgress(progress), ct: ct);
        ct.ThrowIfCancellationRequested();
        var statusText = GogArchiveStrings.Get("Comparison." + resultArchive.Status, resultArchive.Status.ToString());
        if (resultArchive.RetryAt is { } retry)
            statusText += " · " + string.Format(GogArchiveStrings.Get("ComparisonRetryAfter", "Retry after {0:g}"), retry.ToLocalTime());
        var snapshot = resultArchive.Status is GogArchiveComparisonStatus.Complete or GogArchiveComparisonStatus.Partial &&
            ReferenceEquals(resultArchive.AccountGeneration, gogArchive.ComparisonAccountGeneration) ?
            new GogArchiveOfferSnapshot(settings, overview, resultArchive) : null;
        return await FinishArchiveAsync(snapshot, statusText);

        async Task<DownloadUpdateCheck> FinishArchiveAsync(GogArchiveOfferSnapshot? offers, string status)
        {
            ct.ThrowIfCancellationRequested();
            if (workspace.Settings.Downloads == settings)
            {
                _knownArchiveUpdates = offers;
                if (_gameArchiveWindow?.DataContext is GogArchiveInventoryViewModel archive)
                    await archive.ApplyUpdateSearchAsync(settings, overview, offers, _archiveHealth.ArchiveChecks, ct);
                ct.ThrowIfCancellationRequested();
                if (workspace.Settings.Downloads != settings ||
                    offers != null && !ReferenceEquals(offers.Comparison.AccountGeneration, gogArchive.ComparisonAccountGeneration))
                    offers = null;
            }
            else
                offers = null;
            return new(games, offers, incomplete, status, itchChecks, local);
        }

        async ValueTask YieldIfNeededAsync()
        {
            if (uiSlice.ElapsedMilliseconds < 100)
                return;
            await Dispatcher.Yield(DispatcherPriority.Background);
            ct.ThrowIfCancellationRequested();
            uiSlice.Restart();
        }
    }

    private sealed class LocalArchiveUpdateProgress(IProgress<DownloadUpdateProgress> progress) : IProgress<GogArchiveLocalProgress>
    {
        public void Report(GogArchiveLocalProgress value) =>
            progress.Report(value.CheckingFiles
                ? new(DownloadUpdatePhase.ArchiveLocal, value.Directories, Title: value.ProductTitle)
                : new(DownloadUpdatePhase.ArchiveMetadata));
    }

    private sealed class ArchiveUpdateProgress(IProgress<DownloadUpdateProgress> progress) : IProgress<GogArchiveComparisonProgress>
    {
        public void Report(GogArchiveComparisonProgress value) =>
            progress.Report(new(DownloadUpdatePhase.ArchiveComparison, value.ProductsCompared, value.ProductsToCompare,
                value.ProductTitle, value.Requests));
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
        var jobs = Array.Empty<GogArchiveDownload>();
        if (gogArchive != null && result.Archive is { } snapshot && workspace.Settings.Downloads == snapshot.Settings)
            jobs = (await GogArchiveDownloadPlanning.PrepareAsync(gogArchive, _cleanupArchive, snapshot,
                chosen.Select(row => row.Plan).OfType<GogArchiveUpdatePlan>(), ct, updateOnly: true))
                .Select(item => item.Download).ToArray();

        var installed = chosen.Select(row => row.Game).OfType<InstalledUpdateOffer>().ToArray();
        var itchItems = chosen.Select(row => row.Itch).OfType<ItchUpdateCheckRow>()
            .Where(offer => offer.CanQueue).Select(offer => offer.Item!).ToArray();
        if (installed.Length + jobs.Length == 0)
            return await QueueSelectedItchAsync();
        var archivePaths = string.Join(Environment.NewLine, jobs.Take(8)
            .Select(job => $"{job.Product.Title} · {job.Platform} · {job.Language} → {job.RelativeDirectory}"));
        var prompt = string.Format(GogArchiveStrings.Get("Updates.QueueConfirm", "Queue {0} game updates and {1} installer updates?"),
            installed.Length, jobs.Length);
        if (archivePaths.Length != 0)
            prompt += Environment.NewLine + archivePaths;
        if (!await DesktopDialogs.ShowConfirmAsync(owner, prompt) || ct.IsCancellationRequested)
            return 0;

        var archiveCurrent = jobs.Length != 0 && gogArchive != null && result.Archive is { } checkedArchive &&
            workspace.Settings.Downloads is { } current &&
            await GogArchiveDownloadPlanning.IsCurrentAsync(gogArchive, _cleanupArchive, checkedArchive, current, ct);
        var added = 0;
        var selectedGameUpdates = new HashSet<(string ItemId, string ProductId, string Revision)>();
        foreach (var game in installed)
        {
            if (workspace.FindParentNode(game.Item) != null && InstalledOffer(game.Item) is { } offer &&
                offer.Revision == game.Revision && offer.Store == game.Store && offer.StoreId == game.StoreId)
            {
                if (game.Store == DownloadStore.Gog)
                    selectedGameUpdates.Add((game.Item.Id, game.StoreId, game.Revision));
                if (await manager.EnqueueAsync(game.Item.Id, game.Store, DownloadKind.Update, game.Revision, storeGameId: game.StoreId))
                    added++;
            }
        }
        if (archiveCurrent)
            added += manager.EnqueueArchives(jobs, selectedGameUpdates);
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

        async Task<int> QueueAsync(GogArchiveOfferSnapshot snapshot, GogArchiveUpdatePlan plan, CancellationToken ct)
        {
            if (workspace.Settings.Downloads != snapshot.Settings)
                return 0;
            var prepared = await GogArchiveDownloadPlanning.PrepareAsync(gogArchive, _cleanupArchive, snapshot, [plan], ct,
                manualDownload: true);
            if (prepared.Count != 1)
                return 0;
            var selected = prepared[0];
            var job = selected.Download;
            var prompt = string.Format(GogArchiveStrings.Get("Queue.Confirm", "Add {0} installer sets to the download queue?"), 1) +
                Environment.NewLine + $"{job.Product.Title} · {job.Platform} · {job.Language} → {job.RelativeDirectory}";
            if (selected.CreatesDirectory)
                prompt += Environment.NewLine + GogArchiveStrings.Get("Queue.CreateDirectory",
                    "Confirm to create the listed new folders. Assign an existing folder in the import assistant first if applicable.");
            if (!await DesktopDialogs.ShowConfirmAsync(dialog, prompt) || ct.IsCancellationRequested ||
                workspace.Settings.Downloads is not { } settings ||
                !await GogArchiveDownloadPlanning.IsCurrentAsync(gogArchive, _cleanupArchive, snapshot, settings, ct))
                return 0;
            return manager.EnqueueArchives([job]);
        }
    }

    internal static async Task<GogArchiveOfferSnapshot?> ReadInstallerPickerAsync(GogArchiveInventory archive,
        GogArchiveManifestStore store, Func<DownloadSettings?> getSettings, GogArchiveOfferSnapshot? known,
        string? productId, CancellationToken ct)
    {
        if (getSettings() is not { } settings || !GogArchiveTarget.Capture(settings).IsConfirmed)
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
