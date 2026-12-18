using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Retromind.Resources;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    internal sealed record RemovalPrompt(string Title, string Message, string Heading, string[] Files, string Confirm);
    private readonly DownloadManagerService? _removalQueue;
    private readonly Func<RemovalPrompt, Task<bool>> _confirmDeletion;
    private Task<GogArchiveManifestStore.RemovalIndex>? _removalIndex;
    private CancellationTokenSource? _planning;
    private ArchiveRemovalPlan? _removal;
    private bool _planningFailed;
    private (GogArchiveCleanupPreview? Preview, OverviewGenerationRow? Row) _planningFor;
    internal Task RemovalReady { get; private set; } = Task.CompletedTask;

    public bool ShowsInstallerRemoval => SelectedOverviewGeneration?.Receipt is { IsFullyRemoved: false };
    public string RemovalLabel => _removal?.MetadataOnly == true ? DeleteText("Finish") :
        _removal?.Operation != null ? DeleteText("Resume") : GogArchiveStrings.CleanupManualRemove;

    public string RemovalHint => !ShowsInstallerRemoval || IsTargetLocked ? "" :
        _removalQueue == null ? DeleteText("Queue") : _planningFailed ? DeleteText("Changed") : _removal == null ? DeleteText("Preparing") :
        _removal.Block == InUse ? DescribeUse(_removal, _removal.Use) :
        _removal.Block == PendingPublication ? DescribeUse(_removal, ArchiveUse.Completion) :
        _removal.Block == Uncertain && _cleanupPreview?.Overview.Manifest.Document?.Removal is { } journal
            ? Format("Delete.Uncertain", "Check {0} and {1}.", journal.Receipt.SourceDirectory, journal.Progress.Folder)
            : RemovalReason(_removal.Block);

    private bool CanDeleteInstaller() => ShowsInstallerRemoval && CanEditCleanup() && _removalQueue != null &&
        _removal is { CanPlan: true } plan && plan.Key.Package == SelectedOverviewGeneration?.Key &&
        _planningFor == (_cleanupPreview, SelectedOverviewGeneration);

    private void ResetRemoval()
    {
        _planning?.Cancel();
        _planning?.Dispose();
        _planning = null;
        _removal = null;
        _planningFor = default;
        _planningFailed = false;
    }

    private void RemovalUsageChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed || IsTargetLocked || _removal == null || _removalQueue == null) return;
        if (_removalQueue.GetArchiveUse(_removal.Key) != _removal.Use || _removal.Block == ArchiveBusy)
        {
            ResetRemoval();
            PrepareRemoval();
        }
    });

    private void PrepareRemoval()
    {
        if (_disposed) return;
        if (!IsTargetLocked && _planningFor == (_cleanupPreview, SelectedOverviewGeneration) && _planning != null) return;
        ResetRemoval();
        if (CanEditCleanup() && ShowsInstallerRemoval && _removalQueue is { } manager &&
            _removalIndex is { } index && SelectedOverviewGeneration?.Receipt is { } receipt &&
            ConfirmedSelectionFor(Root) is { } settings)
        {
            _planningFor = (_cleanupPreview, SelectedOverviewGeneration);
            _planning = new();
            // A cancelled selection can still hold its short archive lease while
            // the worker unwinds. Keep the task chain until every probe has ended.
            RemovalReady = ObserveAsync(RemovalReady, _planning.Token);

            async Task ObserveAsync(Task previous, CancellationToken ct)
            {
                try
                {
                    await previous;
                    ct.ThrowIfCancellationRequested();
                    var service = await index;
                    for (var attempt = 0; ; attempt++)
                    {
                        var plan = await service.PrepareAsync(settings, receipt.Assignment.ProductId,
                            receipt.GenerationId, manager.GetArchiveUse, ct);
                        if (_disposed || ct.IsCancellationRequested || settings != ConfirmedSelectionFor(Root)) return;
                        if (plan.Block == ArchiveBusy && attempt < 2)
                        {
                            await Task.Delay(80, ct);
                            continue;
                        }
                        _removal = plan;
                        NotifyRemoval();
                        return;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.IO.IOException)
                {
                    if (_disposed || ct.IsCancellationRequested) return;
                    _planningFailed = true;
                    NotifyRemoval();
                }
            }
        }
        NotifyRemoval();
    }

    private void NotifyRemoval()
    {
        OnPropertyChanged(nameof(CanRetryCleanup));
        OnPropertyChanged(nameof(RetryCleanupLabel));
        RetryCleanup.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowsInstallerRemoval));
        OnPropertyChanged(nameof(RemovalLabel));
        OnPropertyChanged(nameof(RemovalHint));
        RemoveReviewedInstaller.NotifyCanExecuteChanged();
    }

    private Task DeleteInstallerAsync(CancellationToken ct) => RunRemovalAsync(ct, returning: false);

    private async Task RunRemovalAsync(CancellationToken ct, bool returning)
    {
        if (!(returning ? CanEditCleanup() && _removal?.CanReturn == true : CanDeleteInstaller()) || _removal is not { } plan || _removalQueue is not { } queue ||
            _removalIndex is not { } index || ConfirmedSelectionFor(Root) is not { } settings ||
            SelectedOverviewGeneration is not { } row || _cleanupPreview is not { } preview) return;
        IsPackageBusy = true;
        try
        {
            if (returning)
            {
                if (!await _confirmDeletion(new(DeleteText("Return"), DeleteText("ReturnWarning"), DeleteText("Files"),
                    [.. plan.Files.Where(f => f.Exclusive).Select(f => f.Name)], DeleteText("ReturnConfirm")))) return;
            }
            else if (!plan.MetadataOnly && !await _confirmDeletion(DescribeRemoval(plan, preview.Overview))) return;
            if (!Current() || ct.IsCancellationRequested) return;
            RemovalProgress = DeleteText(returning ? "Return" : "Working");
            var service = await index;
            if (!Current()) return;
            var result = await service.RemoveAsync(_manifestStore, settings, plan, queue, Current);
            if (_disposed || settings != ConfirmedSelectionFor(Root)) return;
            _cleanupFeedback = null;
            _lastComparison = null;
            _knownUpdates = null;
            await ReadOverviewAsync(settings, Root, CancellationToken.None, changed: plan);
            if (_disposed || settings != ConfirmedSelectionFor(Root)) return;
            var reason = result == InUse ? DescribeUse(plan, queue.GetArchiveUse(plan.Key)) : RemovalReason(result);
            if (_overview?.Manifest.Document?.Removal != null && result != None)
                SetManualCleanupOutcome(reason + " " + CleanupNotice);
            else if (_overview?.Manifest.Document?.Removal == null)
                SetManualCleanupOutcome(result != None ? reason : returning ? DeleteText("Returned") :
                    Format("Delete.Success", "Removed {0} · {1}.", plan.Title, row.Version));
        }
        finally
        {
            RemovalProgress = string.Empty;
            IsPackageBusy = false;
        }

        bool Current() => !_disposed && ReferenceEquals(preview, _cleanupPreview) &&
            ReferenceEquals(row, SelectedOverviewGeneration) && settings == ConfirmedSelectionFor(Root);
    }

    private static string DeleteText(string key) => GogArchiveStrings.Get("Delete." + key, key);

    private static string DescribeUse(ArchiveRemovalPlan plan, ArchiveUse use) => use switch
    {
        ArchiveUse.None => DeleteText("Busy"),
        ArchiveUse.QueueUnavailable => DeleteText("Queue"),
        ArchiveUse.Reserved or ArchiveUse.ActiveTransfer => DeleteText("Use." + use),
        _ => Format("Delete.Use." + use, "{0}", string.IsNullOrWhiteSpace(plan.Version)
            ? plan.Title : $"{plan.Title} · {plan.Version}")
    };

    private static string RemovalReason(ArchiveRemovalBlock block) => block switch
    {
        None => "",
        InUse or ArchiveBusy or PendingPublication => DeleteText("Busy"),
        VolumeUnavailable or VolumeMismatch or MissingLease or DirectoryUnavailable => DeleteText("Volume"),
        PendingRemoval => DeleteText("Other"),
        StaleMetadata => DeleteText("Changed"),
        StorageFailure or AccessDenied or ReadFailure => DeleteText("Storage"),
        Orphaned => DeleteText("Missing"),
        _ => DeleteText("Identity")
    };

    internal static RemovalPrompt DescribeRemoval(ArchiveRemovalPlan plan, GogArchiveOverview overview)
    {
        var count = plan.Files.Count(f => f.Exclusive);
        var shared = plan.Files.Count(f => f.Shared && f.Current != null);
        var last = !overview.Receipts.Any(r => !r.IsFullyRemoved && r.Assignment.ProductId == plan.Key.Product &&
            r.GenerationId != plan.Key.Package && r.Language == plan.Language &&
            GogInstallerArchive.GetPlatformName(r.Platform) == plan.Platform);
        var platform = plan.Platform == "windows" ? "Windows" : "Linux";
        var variant = string.IsNullOrEmpty(plan.Language) ? platform :
            platform + " · " + OriginalApprovalRow.LanguageLabel(plan.Language);
        var lines = new List<string>
        {
            plan.Title,
            (string.IsNullOrWhiteSpace(plan.Version) ? plan.Files.Single(f => f.EntryPoint).Name :
                Format("Delete.Version", "Version {0}", plan.Version)) + " · " + variant,
            "",
            Format(count == 1 ? "Delete.Single" : "Delete.Count", "{0} files · {1}", count, Size(plan.ExpectedBytes)),
            "",
            DeleteText(count == 0 ? "EntryOnly" : "Warning")
        };
        if (last) lines.Add(DeleteText(plan.Language == null ? "LastUnknown" : "Last"));
        if (shared > 0) lines.Add(Format(shared == 1 ? "Delete.OneShared" : "Delete.Shared", "{0} shared", shared));
        if (plan.Files.Any(f => f.Exclusive && f.State == ArchiveFileState.Changed)) lines.Add(DeleteText("Modified"));
        if (plan.Removed > 0) lines.Add(Format("Delete.Removed", "{0} already deleted", plan.Removed));
        if (plan.Files.Count(f => f.Current == null) > plan.Removed) lines.Add(DeleteText("Absent"));
        var files = plan.Files.Select(f => f.Name + " · " + (f.Current is not { } stamp ? DeleteText("NotPresent") :
            Size(stamp.Size) + " · " + DeleteText(f.Shared ? "Keep" : f.State == ArchiveFileState.Changed ? "ChangedFile" : "Remove"))).ToArray();
        return new(DeleteText(count == 0 ? "EntryTitle" : "Title"), string.Join(Environment.NewLine, lines),
            DeleteText("Files"), files, DeleteText(count == 0 ? "EntryConfirm" : "Confirm"));

        static string Size(long bytes)
        {
            var units = new[] { "B", "KiB", "MiB", "GiB", "TiB" };
            var i = 0;
            var size = (decimal)bytes;
            while (size >= 1024 && i < units.Length - 1) { size /= 1024; i++; }
            return size.ToString("0.##", CultureInfo.CurrentCulture) + " " + units[i];
        }
    }
}
