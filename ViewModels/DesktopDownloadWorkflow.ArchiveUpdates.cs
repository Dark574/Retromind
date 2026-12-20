using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

internal sealed partial class DesktopDownloadWorkflow
{
    private CancellationTokenSource? _archiveUpdateCancellation;
    private Task _archiveUpdateTask = Task.CompletedTask;
    private string _archiveUpdateText = "";

    private ILookup<string, MediaItem>? _gogOfferItems;
    private readonly List<GogObservedOffer> _pendingOffers = [];
    private Task _offerUpdates = Task.CompletedTask;

    private void IndexGogOfferItems(IEnumerable<MediaItem> items) =>
        _gogOfferItems = items.Where(item => GogMediaItemStateHelper.TryGetGameId(item) != null)
            .ToLookup(item => GogMediaItemStateHelper.TryGetGameId(item)!, StringComparer.Ordinal);

    private void OnGogOfferObserved(GogObservedOffer offer) => Dispatcher.UIThread.Post(() =>
    {
        if (!_running || gogArchive == null || !ReferenceEquals(offer.Account, gogArchive.ComparisonAccountGeneration)) return;
        _pendingOffers.Add(offer);
        if (_offerUpdates.IsCompleted) _offerUpdates = ApplyObservedOffersAsync();
    });

    private void OnArchiveOffersRecorded() => Dispatcher.UIThread.Post(async () =>
    {
        if (_running && _archiveUpdateCancellation == null)
            await RefreshArchiveOffersAsync();
    });

    private async Task ApplyObservedOffersAsync()
    {
        // Batch local presentation changes across a burst of provider responses.
        while (_pendingOffers.Count != 0 && _running)
        {
            await Task.Delay(250);
            var offers = _pendingOffers.ToArray();
            _pendingOffers.Clear();
            if (!_running || gogArchive == null) return;
            var generation = gogArchive.ComparisonAccountGeneration;
            offers = offers.Where(offer => ReferenceEquals(offer.Account, generation)).ToArray();
            foreach (var offer in offers)
            {
                if (_installerPicker?.DataContext is GogInstallerPickerViewModel picker)
                    picker.ObserveOffer(offer);
                var id = offer.Product.BaseProductId ?? offer.Product.Id;
                foreach (var item in _gogOfferItems?[id] ?? [])
                    if (workspace.FindParentNode(item) != null)
                        await gog.ApplyObservedOfferAsync(item, offer);
            }
            var observations = offers.Where(offer => !offer.FromArchive).ToArray();
            if (observations.Length != 0 && workspace.Settings.Downloads is { } settings &&
                gogArchive.ArchiveAccount(generation) is { } account)
            {
                await _cleanupArchive.RecordObservedOffersAsync(settings, account, observations);
                await RefreshArchiveOffersAsync(observations.Select(offer => offer.Product.Id).ToHashSet(StringComparer.Ordinal));
            }
            _archiveInstallAttempts.Clear();
            OnArchiveQueueChanged();
        }
    }

    private Task _archiveInstallOffers = Task.CompletedTask;
    private readonly HashSet<Guid> _offeredArchiveJobs = [];
    private readonly Dictionary<Guid, string> _archiveInstallAttempts = [];

    private void OnArchiveCleanupForInstallOffer(GogArchiveCleanupRun result)
    {
        if (result == GogArchiveCleanupRun.Finished)
            Dispatcher.UIThread.Post(() =>
            {
                _archiveInstallAttempts.Clear();
                OnArchiveQueueChanged();
            });
    }

    private void OnArchiveQueueChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_running && _archiveUpdateCancellation == null && _archiveInstallOffers.IsCompleted)
            _archiveInstallOffers = OfferArchivedInstallationsAsync();
    });

    private async Task OfferArchivedInstallationsAsync()
    {
        if (workspace.Settings.Downloads is not { } settings) return;
        var jobs = manager.Snapshot().Select(row => row.Job).ToArray();
        foreach (var completed in jobs.Where(job => job is { State: Services.Downloads.DownloadState.Completed,
                     ArchiveDownload.Reason: GogArchiveDownloadReason.UpdateVariant, PublishedArchiveGeneration: not null }))
        {
            var order = completed.ArchiveDownload!;
            var baseProduct = order.Product.BaseProductId ?? order.Product.Id;
            if (completed.ArchiveTarget != GogArchiveTarget.Capture(settings) || _offeredArchiveJobs.Contains(completed.Id))
                continue;
            var eligible = (_gogOfferItems?[baseProduct] ?? []).Where(item => workspace.FindParentNode(item) != null &&
                GogMediaItemStateHelper.CanCheckUpdates(item) && GogMediaItemStateHelper.HasAnyUpdateAvailable(item) &&
                DesktopGogWorkflow.GetPreferredInstalledGogPlatform(item) == order.Platform &&
                (item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage) is { } lang
                    ? lang == order.Language : order.Language is "en" or "neutral") &&
                (order.Product.BaseProductId == null || DesktopGogWorkflow.ReadInstalledDlcs(item)
                    .Any(dlc => dlc.ProductId == order.Product.Id))).Take(2).ToArray();
            if (eligible is not [var item]) continue;
            var scope = DesktopGogWorkflow.CaptureGogInstallScope(item);
            // Do not offer a partial family before the requested archive downloads have settled.
            if (jobs.Any(job => job.ArchiveDownload is { } pending && pending.Target == order.Target &&
                    pending.Platform == order.Platform && pending.Language == order.Language &&
                    (pending.Product.Id == baseProduct || scope.Dlcs.Any(dlc => dlc.Product == pending.Product.Id)) &&
                    job.State is not (Services.Downloads.DownloadState.Completed or Services.Downloads.DownloadState.Cancelled)))
                continue;
            var attempt = scope.Identity + scope.Target + string.Join("|", jobs.Where(job => job.ArchiveDownload is { } download &&
                (download.Product.Id == baseProduct || scope.Dlcs.Any(dlc => dlc.Product == download.Product.Id)))
                .Select(job => $"{job.Id:N}:{job.State}:{job.PublishedArchiveGeneration}"));
            if (_archiveInstallAttempts.GetValueOrDefault(completed.Id) == attempt) continue;

            // Source preparation briefly takes shared archive leases. Reserve an
            // idle queue before doing so, so this cannot collide with the next
            // archive publication. The existing reservation also protects promotion.
            using var access = manager.TryBeginExclusiveInstallAccess(null, requireIdle: true);
            if (access == null) return;
            _archiveInstallAttempts[completed.Id] = attempt;
            var plan = await _cleanupArchive.PrepareArchivedUpdateAsync(settings, order, baseProduct, scope, CancellationToken.None);
            if (!_running || workspace.Settings.Downloads != settings) return;
            if (plan != null && workspace.FindParentNode(item) != null && GogMediaItemStateHelper.CanCheckUpdates(item) &&
                DesktopGogWorkflow.CaptureGogInstallScope(item).Identity == scope.Identity &&
                DesktopGogWorkflow.CaptureGogInstallScope(item).Target == scope.Target &&
                manager.PromoteArchivedUpdate(completed, item.Id, plan, access))
            {
                // All installed family components are now covered by the same queue entry.
                foreach (var related in jobs.Where(job => job.ArchiveDownload is { } download &&
                    plan.Components.Any(part => part.Product == download.Product.Id && part.Revision == download.ProviderRevision)))
                    _offeredArchiveJobs.Add(related.Id);
            }
        }
        var ids = jobs.Select(job => job.Id).ToHashSet();
        _offeredArchiveJobs.IntersectWith(ids);
        foreach (var id in _archiveInstallAttempts.Keys.Where(id => !ids.Contains(id)).ToArray())
            _archiveInstallAttempts.Remove(id);
    }

    internal Task ArchiveUpdateCompletion => _archiveUpdateTask;

    internal void StartArchiveUpdates(string? productId)
    {
        if (!_running || gogArchive == null || !_archiveUpdateTask.IsCompleted ||
            workspace.Settings.Downloads is not { } settings || !GogArchiveTarget.Capture(settings).IsConfirmed)
            return;
        var cancellation = new CancellationTokenSource();
        _archiveUpdateCancellation = cancellation;
        _archiveUpdateText = GogArchiveStrings.Get("Updates.ArchiveStarting", "Searching for GOG updates…");
        _archiveUpdateTask = RunArchiveUpdatesAsync(settings, productId, cancellation);
        ShowArchiveUpdateProgress();
    }

    private async Task RunArchiveUpdatesAsync(DownloadSettings settings, string? productId, CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        int checkedProducts = 0, total = 0, found = 0, queued = 0, failed = 0;
        var lastRefresh = DateTimeOffset.MinValue;
        var changedProducts = new HashSet<string>(StringComparer.Ordinal);
        var outcome = "";
        try
        {
            var overview = await _cleanupArchive.LoadOverviewAsync(settings, ct).ConfigureAwait(false);
            if (!overview.CanCompare)
            {
                outcome = GogArchiveStrings.Get("Comparison.ArchiveChanged", "The archive changed.");
                return;
            }
            var assignments = overview.Manifest.Assignments;
            var baseSelected = assignments.Any(assignment => assignment.ProductId == productId && assignment.BaseProductId == null);
            var scope = assignments.Where(assignment => productId == null || assignment.ProductId == productId ||
                baseSelected && assignment.BaseProductId == productId).Select(assignment => assignment.ProductId).ToHashSet(StringComparer.Ordinal);
            total = scope.Count;
            if (total == 0) return;
            var result = await gogArchive!.CompareArchiveAsync(_cleanupArchive, settings, overview,
                updateScope: scope, ct: ct, productCompared: async product =>
                {
                    ct.ThrowIfCancellationRequested();
                    checkedProducts++;
                    changedProducts.UnionWith(product.Variants.Select(row => row.ProductId));
                    found += product.Variants.Count(row => row.Status == GogArchiveUpdateStatus.UpdateAvailable);
                    if (product.Variants.Any(row => row.Status is GogArchiveUpdateStatus.MetadataError or GogArchiveUpdateStatus.Unverifiable or
                        GogArchiveUpdateStatus.NotOffered or GogArchiveUpdateStatus.NotInAccount or GogArchiveUpdateStatus.Ambiguous or
                        GogArchiveUpdateStatus.PossibleChange)) failed++;
                    var plans = GogArchiveDownloadPlanning.ObservedUpdates(gogArchive, settings, overview, product).ToArray();
                    await UiThreadHelper.InvokeAsync(() =>
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!_running || workspace.Settings.Downloads != settings)
                        {
                            cancellation.Cancel();
                            return;
                        }
                        queued += manager.EnqueueArchives(plans);
                        _archiveUpdateText = string.Format(GogArchiveStrings.Get("Updates.ArchiveProgress",
                            "{0} of {1} products · {2} updates found · {3} queued · {4} failed"),
                            checkedProducts, total, found, queued, failed);
                        ShowArchiveUpdateProgress();
                    }).ConfigureAwait(false);
                    if (DateTimeOffset.UtcNow - lastRefresh >= TimeSpan.FromMilliseconds(500))
                    {
                        lastRefresh = DateTimeOffset.UtcNow;
                        await RefreshArchiveOffersAsync(new HashSet<string>(changedProducts, StringComparer.Ordinal)).ConfigureAwait(false);
                        changedProducts.Clear();
                    }
                }).ConfigureAwait(false);
            if (result.Status != GogArchiveComparisonStatus.Complete)
            {
                outcome = GogArchiveStrings.Get("Comparison." + result.Status, result.Status.ToString());
                if (result.RetryAt is { } retry)
                    outcome += " · " + string.Format(GogArchiveStrings.Get("ComparisonRetryAfter", "Retry after {0:g}"), retry.ToLocalTime());
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = GogArchiveStrings.Get("Updates.ArchiveCancelled", "Search cancelled.");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            outcome = GogArchiveStrings.Get("Comparison.Unavailable", "GOG could not be reached.");
        }
        finally
        {
            try { await RefreshArchiveOffersAsync().ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            await UiThreadHelper.InvokeAsync(() =>
            {
                _archiveUpdateText = string.Format(GogArchiveStrings.Get("Updates.ArchiveSummary",
                    "{0} products checked · {1} updates found · {2} queued · {3} checks failed"), checkedProducts, found, queued, failed);
                if (outcome.Length != 0) _archiveUpdateText += " · " + outcome;
                _archiveUpdateCancellation = null;
                ShowArchiveUpdateProgress();
                OnArchiveQueueChanged();
            }).ConfigureAwait(false);
            cancellation.Dispose();
        }
    }

    private Task RefreshArchiveOffersAsync(IReadOnlySet<string>? products = null) => UiThreadHelper.InvokeAsync(async () =>
    {
        if (_gameArchiveWindow?.DataContext is GogArchiveInventoryViewModel model)
            await model.RefreshArchiveOffersAsync(products);
    });

    private void ShowArchiveUpdateProgress()
    {
        if (_gameArchiveWindow?.DataContext is GogArchiveInventoryViewModel model)
            model.SetArchiveUpdateProgress(_archiveUpdateCancellation != null, _archiveUpdateText);
    }
}
