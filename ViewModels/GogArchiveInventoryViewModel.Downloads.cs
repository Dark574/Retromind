using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private Func<IReadOnlyList<GogArchiveDownload>, int>? _enqueueArchive;
    private bool _refreshPublishedArchive;
    private bool _refreshConfiguredArchive;
    private string? _configuredArchiveRoot;

    public IAsyncRelayCommand QueueInstaller { get; private set; } = null!;
    public IAsyncRelayCommand QueueMarkedUpdates { get; private set; } = null!;
    public IAsyncRelayCommand QueueAllUpdates { get; private set; } = null!;

    public string QueueInstallerLabel => GogArchiveStrings.Get(
        SelectedOverviewVariant?.CanMarkUpdate == true ? "Queue.Update" : "Queue.Archive",
        SelectedOverviewVariant?.CanMarkUpdate == true ? "Queue installer update" : "Queue installer archive");

    internal void ConfigureArchiveDownloads(Func<IReadOnlyList<GogArchiveDownload>, int>? enqueue)
    {
        _enqueueArchive = enqueue;
        _configuredArchiveRoot = Root;
        QueueInstaller = new AsyncRelayCommand(ct => EnqueueArchiveAsync([SelectedOverviewVariant!], ct),
            () => CanQueueArchive() && SelectedOverviewVariant?.CanQueue == true);
        QueueMarkedUpdates = new AsyncRelayCommand(ct => EnqueueArchiveAsync(UpdateVariants().Where(row => row.Marked).ToArray(), ct),
            () => CanQueueArchive() && UpdateVariants().Any(row => row.Marked));
        QueueAllUpdates = new AsyncRelayCommand(ct => EnqueueArchiveAsync(UpdateVariants().ToArray(), ct),
            () => CanQueueArchive() && UpdateVariants().Any());
    }

    private bool CanQueueArchive() => _enqueueArchive != null && CanCheckArchive() && _lastComparison != null &&
        ReferenceEquals(_lastComparison.AccountGeneration, _inventory.ComparisonAccountGeneration);

    private IEnumerable<OverviewVariantRow> UpdateVariants() =>
        _overviewProducts.SelectMany(row => row.Variants).Where(row => row.CanMarkUpdate);

    private async Task EnqueueArchiveAsync(IReadOnlyList<OverviewVariantRow> variants, CancellationToken ct)
    {
        var settings = ConfirmedSelectionFor(Root);
        var comparison = _lastComparison;
        var overview = _overview;
        if (!CanQueueArchive() || settings == null || comparison == null || overview == null || variants.Count == 0)
            return;

        var root = Root;
        IsPackageBusy = true;
        try
        {
            var snapshot = new GogArchiveOfferSnapshot(settings, overview, comparison);
            var prepared = await GogArchiveDownloadPlanning.PrepareAsync(_inventory, _manifestStore, snapshot,
                variants.Select(row => row.Plan).OfType<GogArchiveUpdatePlan>(), ct);
            var jobs = prepared.Select(item => item.Download).ToArray();
            var newDirectories = prepared.Where(item => item.CreatesDirectory).Select(item => item.Download.RelativeDirectory)
                .Distinct(StringComparer.Ordinal).ToArray();
            if (jobs.Length == 0)
            {
                OverviewStatus = GogArchiveStrings.Get("Queue.DestinationUnavailable", "The archive destination or installer offer needs review.");
                return;
            }

            var details = jobs.Take(8).Select(job => $"{job.Product.Title} · {job.Platform} · {job.Language} → {job.RelativeDirectory}");
            var message = Format("Queue.Confirm", "Add {0} installer sets to the download queue?", jobs.Length) +
                Environment.NewLine + string.Join(Environment.NewLine, details);
            if (newDirectories.Length > 0)
                message += Environment.NewLine + GogArchiveStrings.Get("Queue.CreateDirectory",
                    "Confirm to create the listed new folders. To use an existing folder, assign it in the import wizard first.") +
                    Environment.NewLine + string.Join(Environment.NewLine, newDirectories.Order(StringComparer.CurrentCulture));
            if (jobs.Any(job => job.Reason == GogArchiveDownloadReason.ArchiveOffer))
                message += Environment.NewLine + GogArchiveStrings.Get("Queue.CurrentOffer",
                    "Archiving a current offer leaves existing installer generations in place.");
            if (!await _confirm(message) || ct.IsCancellationRequested || _disposed || root != Root ||
                !ReferenceEquals(comparison, _lastComparison) ||
                !ReferenceEquals(comparison.AccountGeneration, _inventory.ComparisonAccountGeneration) ||
                ConfirmedSelectionFor(root) is not { } current ||
                !await GogArchiveDownloadPlanning.IsCurrentAsync(_inventory, _manifestStore, snapshot, current, ct))
                return;

            var count = _enqueueArchive!(jobs);
            OverviewStatus = Format("Queue.Added", "{0} installer sets queued · {1} skipped", count, variants.Count - count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { IsPackageBusy = false; }
    }

    internal void ArchivePublished()
    {
        if (_disposed || ConfirmedSelectionFor(Root) == null)
            return;
        _lastComparison = null;
        ArchiveMetadataChanged();
    }

    internal void ArchiveMetadataChanged()
    {
        if (_disposed) return;
        _refreshPublishedArchive = true;
        TryRefreshPublishedArchive();
    }

    private void TryRefreshPublishedArchive()
    {
        if (!_refreshPublishedArchive || _disposed || LoadAssignments.IsRunning || !LoadAssignments.CanExecute(null))
            return;
        _refreshPublishedArchive = false;
        LoadAssignments.Execute(null);
    }

    internal void RefreshConfiguredArchive()
    {
        _refreshConfiguredArchive = true;
        TryRefreshConfiguredArchive();
    }

    private void TryRefreshConfiguredArchive()
    {
        if (!_refreshConfiguredArchive || _disposed || IsTargetLocked)
            return;
        _refreshConfiguredArchive = false;
        if (!string.Equals(Root, _configuredArchiveRoot, StringComparison.Ordinal))
            return;

        var configured = _settings().GogArchiveDirectory;
        _configuredArchiveRoot = string.IsNullOrWhiteSpace(configured) ? GogInstallerArchive.DefaultRoot : configured;
        Root = _configuredArchiveRoot;
        if (ConfirmedSelectionFor(Root) != null)
            ArchivePublished();
    }

    private void RefreshArchiveDownloadCommands()
    {
        QueueInstaller.NotifyCanExecuteChanged();
        QueueMarkedUpdates.NotifyCanExecuteChanged();
        QueueAllUpdates.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(QueueInstallerLabel));
    }
}
