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
        if (!CanQueueArchive() || settings == null || comparison == null || overview == null ||
            _inventory.ArchiveAccount(comparison.AccountGeneration) is not { } account || variants.Count == 0)
            return;

        var root = Root;
        IsPackageBusy = true;
        try
        {
            if (!_manifestStore.IsCurrentOverview(settings, overview, ct))
            {
                OverviewStatus = ComparisonName(GogArchiveComparisonStatus.ArchiveChanged);
                return;
            }
            var products = comparison.AccountProducts.ToDictionary(product => product.Id, StringComparer.Ordinal);
            var target = GogArchiveTarget.Capture(settings);
            var jobs = new List<GogArchiveDownload>(variants.Count);
            var newDirectories = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in variants)
            {
                if (row.Plan is not { Offer.GroupId: { Length: > 0 } group } plan ||
                    plan.ArchiveId != overview.Manifest.ArchiveId || !products.TryGetValue(plan.ProductId, out var product))
                    continue;

                var parent = plan.BaseProductId == null ? null : products.GetValueOrDefault(plan.BaseProductId);
                if (product.BaseProductId != plan.BaseProductId)
                    continue;
                var directory = await _manifestStore.PlanDirectoryAsync(settings, product, parent, ct);
                if (directory.RelativePath is not { } path || plan.RelativeDirectory != null && plan.RelativeDirectory != path)
                    continue;
                var offer = plan.Offer;
                var revision = GogArchivePackageReceipt.CurrentRevision(product.Id, new(offer.Platform, offer.Language,
                    group, offer.VersionLabel, offer.Files.Select(part => new GogArchiveFileMetadata(null, part.Name, part.Size, part.Md5)).ToArray()));
                var reason = plan.Kind == GogArchivePlanKind.ReplaceDifferentPackage ? GogArchiveDownloadReason.UpdateVariant :
                    plan.GenerationIds.Length != 0 ? GogArchiveDownloadReason.ArchiveOffer :
                    plan.RelativeDirectory == null ? GogArchiveDownloadReason.FirstArchive :
                    overview.Receipts.Any(receipt => receipt.Assignment.ProductId == product.Id &&
                        receipt.Evidence == GogArchiveReceiptEvidence.Provider) ? GogArchiveDownloadReason.AdditionalVariant :
                        GogArchiveDownloadReason.ArchiveOffer;
                var job = new GogArchiveDownload(target, account, product, parent, path, offer.Platform, offer.Language,
                    group, revision, plan.GenerationIds, reason,
                    reason == GogArchiveDownloadReason.UpdateVariant ? settings.CleanupConsentFor(plan.ArchiveId) : null);
                if (job.IsValid)
                {
                    jobs.Add(job);
                    if (directory.Kind == GogArchiveDirectoryPlanKind.New)
                        newDirectories.Add(path);
                }
            }
            if (jobs.Count == 0)
            {
                OverviewStatus = GogArchiveStrings.Get("Queue.DestinationUnavailable", "The archive destination or installer offer needs review.");
                return;
            }

            var details = jobs.Take(8).Select(job => $"{job.Product.Title} · {job.Platform} · {job.Language} → {job.RelativeDirectory}");
            var message = Format("Queue.Confirm", "Add {0} installer sets to the download queue?", jobs.Count) +
                Environment.NewLine + string.Join(Environment.NewLine, details);
            if (newDirectories.Count > 0)
                message += Environment.NewLine + GogArchiveStrings.Get("Queue.CreateDirectory",
                    "Confirm to create the listed new folders. To use an existing folder, assign it in the import wizard first.") +
                    Environment.NewLine + string.Join(Environment.NewLine, newDirectories.Order(StringComparer.CurrentCulture));
            if (jobs.Any(job => job.Reason == GogArchiveDownloadReason.ArchiveOffer))
                message += Environment.NewLine + GogArchiveStrings.Get("Queue.CurrentOffer",
                    "Archiving a current offer leaves existing installer generations in place.");
            if (!await _confirm(message) || ct.IsCancellationRequested || _disposed || root != Root ||
                !ReferenceEquals(comparison, _lastComparison) ||
                !ReferenceEquals(comparison.AccountGeneration, _inventory.ComparisonAccountGeneration) ||
                !Equals(settings, ConfirmedSelectionFor(root)) || !_manifestStore.IsCurrentOverview(settings, overview, ct))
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
        ResetCleanupPreview();
        _refreshPublishedArchive = true;
        TryRefreshPublishedArchive();
    }

    private void TryRefreshPublishedArchive()
    {
        if (!_refreshPublishedArchive || _disposed || !LoadAssignments.CanExecute(null))
            return;
        _refreshPublishedArchive = false;
        _lastComparison = null;
        LoadAssignments.Execute(null);
    }

    internal void RefreshConfiguredArchive()
    {
        ResetCleanupPreview();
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
