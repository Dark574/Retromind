using System;
using System.Collections.Generic;
using System.IO;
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
    private GogArchiveCleanupPreview? _cleanupPreview;
    private OverviewFilter? _cleanupFilter;
    private (string Key, string Text)? _cleanupFeedback;
    private GogArchiveCleanupRun? _lastAutomaticCleanupFailure;
    private Func<DownloadSettings, string?, IReadOnlyList<GogArchiveCleanupApproval>?, CancellationToken,
        Task<GogArchiveCleanupRun>>? _runCleanup;

    public IAsyncRelayCommand CheckCleanup { get; private set; } = null!;
    public IAsyncRelayCommand ApproveOriginal { get; private set; } = null!;
    public IAsyncRelayCommand RevokeOriginal { get; private set; } = null!;
    public IAsyncRelayCommand RetryCleanup { get; private set; } = null!;
    public IAsyncRelayCommand RemoveReviewedInstaller { get; private set; } = null!;
    public bool CanCheckCleanup => SelectedOverviewGeneration?.Cleanup is { CanCheck: true, Previous.IsFullyRemoved: false };
    public bool CanApproveOriginal => ShowOriginals != null &&
        SelectedOverviewGeneration?.Original is { Protected: false, Approved: false };
    public bool CanRevokeOriginal => SelectedOverviewGeneration?.Original?.Decision?.Kind == GogOriginalDecisionKind.Approved;
    public bool CanRemoveReviewedInstaller => SelectedOverviewGeneration is { } row &&
        (row.Manual != null || _runCleanup != null && CanApproveRemoval(row.Cleanup));
    public bool CanRetryCleanup => _runCleanup != null && RetryTarget != null;
    private string? RetryTarget
    {
        get
        {
            if (SelectedOverviewGeneration is not { } row) return null;
            var revisions = row.History.Select(item => item.RetryRevision).OfType<Guid>().Distinct().Take(2).ToArray();
            if (revisions is [var revision]) return revision.ToString("N");
            return CanRetryRecorded(row.Cleanup) ? row.Receipt!.GenerationId : null;
        }
    }

    public string CleanupStatus => SelectedOverviewGeneration is { } row && _cleanupFeedback is { } feedback && feedback.Key == row.Key
        ? feedback.Text : string.Empty;
    public bool IsCleanupCancellable => CheckCleanup.CanBeCanceled || RetryCleanup.CanBeCanceled ||
        RemoveReviewedInstaller.CanBeCanceled || RevokeOriginal.CanBeCanceled;
    public string CleanupNotice => _cleanupPreview?.Originals.FirstOrDefault(state => state.Key == null)?.Reason is { } reason
        ? GogArchiveStrings.Get(reason, reason)
        : _lastAutomaticCleanupFailure is { } failure ? DescribeCleanupRun(failure) : string.Empty;

    public IReadOnlyList<OverviewFilter> OverviewCleanupOptions { get; } =
    [
        AllFilter("Cleanup.All", "All cleanup statuses"),
        new("Candidates", GogArchiveStrings.Get("Cleanup.Candidates", "Cleanup candidates")),
        new("Attention", GogArchiveStrings.Get("Cleanup.Attention", "Cleanup needs attention"))
    ];

    public OverviewFilter? CleanupFilter
    {
        get => _cleanupFilter;
        set { if (SetProperty(ref _cleanupFilter, value)) FilterOverview(); }
    }

    private bool MatchesCleanupFilter(OverviewGenerationRow row) => CleanupFilter?.Key switch
    {
        "Candidates" => row.IsCleanupCandidate,
        "Attention" => row.CleanupNeedsAttention,
        _ => true
    };

    private bool CanEditCleanup() => !_disposed && IsArchiveHome && !IsTargetLocked &&
        _cleanupPreview?.Overview.Manifest.Status == GogArchiveManifestStatus.Ready && ConfirmedSelectionFor(Root) != null;

    private void ConfigureCleanup(Func<DownloadSettings, string?, IReadOnlyList<GogArchiveCleanupApproval>?,
        CancellationToken, Task<GogArchiveCleanupRun>>? runCleanup)
    {
        _runCleanup = runCleanup;
        CheckCleanup = new AsyncRelayCommand(CheckCleanupAsync, () => CanEditCleanup() && CanCheckCleanup);
        ApproveOriginal = new AsyncRelayCommand(async () =>
        {
            if (CanEditCleanup() && SelectedOverviewGeneration?.Original is { } original && ShowOriginals is { } show &&
                ConfirmedSelectionFor(Root) is { } settings)
            {
                IsPackageBusy = true;
                try { await show(settings, new HashSet<GogOriginalKey> { original.Key }, false); }
                finally { IsPackageBusy = false; }
                ArchiveMetadataChanged();
            }
        }, () => CanEditCleanup() && CanApproveOriginal);
        RevokeOriginal = new AsyncRelayCommand(RevokeOriginalAsync, () => CanEditCleanup() && CanRevokeOriginal);
        RetryCleanup = new AsyncRelayCommand(ct => ChangeCleanupAsync(remove: false, ct), () => CanEditCleanup() && CanRetryCleanup);
        RemoveReviewedInstaller = new AsyncRelayCommand(ct => ChangeCleanupAsync(remove: true, ct),
            () => CanEditCleanup() && CanRemoveReviewedInstaller);
    }

    private async Task RevokeOriginalAsync(CancellationToken ct)
    {
        if (!CanEditCleanup() || !CanRevokeOriginal || SelectedOverviewGeneration?.Original is not { } original ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        var key = SelectedOverviewGeneration.Key;
        IsPackageBusy = true;
        try
        {
            if (!await _confirm(Format("Cleanup.RevokeConfirm", "Revoke automatic removal approval for {0}?",
                    Path.Combine(original.Key.Installer.Directory, original.Key.Installer.FileName))) ||
                ct.IsCancellationRequested || _disposed || settings != ConfirmedSelectionFor(Root)) return;
            await _manifestStore.SaveOriginalsAsync(settings, [new(original, GogOriginalDecisionKind.Revoked)], ct: ct);
            SetCleanupFeedback(key, GogArchiveStrings.OriginalSaved);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (GogOriginalApprovalsViewModel.IsReadError(ex))
        { SetCleanupFeedback(key, GogArchiveStrings.OriginalError); }
        finally { IsPackageBusy = false; ArchiveMetadataChanged(); }
    }

    private async Task ChangeCleanupAsync(bool remove, CancellationToken ct)
    {
        if (!CanEditCleanup() || _cleanupPreview is not { } preview || SelectedOverviewGeneration is not { } row ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        var retry = RetryTarget;
        var manual = row.Manual;
        var recorded = row.Cleanup;
        if (remove ? !CanRemoveReviewedInstaller : !CanRetryCleanup) return;

        IsPackageBusy = true;
        try
        {
            if (remove && (!await _confirm(RemovalPrompt(row)) || ct.IsCancellationRequested || !Current())) return;
            if (remove && manual != null)
            {
                var result = await _manifestStore.RemoveReviewedInstallerAsync(settings, preview, manual, Current, ct);
                var outcome = Format("Cleanup.ManualRemoved", "{0} files confirmed removed.", result.Removed.Count);
                if (result.Status != GogArchiveCleanupRun.Finished) outcome += " · " + DescribeCleanupRun(result.Status);
                if (Current()) SetCleanupFeedback(row.Key, outcome);
            }
            else if (_runCleanup != null)
            {
                var approval = recorded?.Previous.Cleanup;
                var result = await _runCleanup(settings, remove ? null : retry, remove && approval != null
                    ? [new(recorded!.Previous.GenerationId, approval.Replacement, approval.JobId)] : null, ct);
                if (Current()) SetCleanupFeedback(row.Key, DescribeCleanupRun(result));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { if (Current()) SetCleanupFeedback(row.Key, GogArchiveStrings.Get("Cancelled", "Check cancelled.")); }
        finally { IsPackageBusy = false; ArchiveMetadataChanged(); }

        bool Current() => !_disposed && settings == ConfirmedSelectionFor(Root) && ReferenceEquals(preview, _cleanupPreview);
    }

    private async Task CheckCleanupAsync(CancellationToken ct)
    {
        if (!CanEditCleanup() || _cleanupPreview is not { } preview || SelectedOverviewGeneration is not { Cleanup: { } row } selected ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        IsPackageBusy = true;
        var progress = new Progress<long>(bytes =>
        {
            if (!_disposed && IsPackageBusy && !ct.IsCancellationRequested && ReferenceEquals(preview, _cleanupPreview))
                SetCleanupFeedback(selected.Key, Format("Cleanup.Progress", "Read {0} for the selected installer sets.",
                    GogInstallSpaceService.FormatByteSize(bytes)));
        });
        try
        {
            var result = await _manifestStore.CheckCleanupAsync(settings, preview, row, progress, ct);
            if (!_disposed && ReferenceEquals(preview, _cleanupPreview) && settings == ConfirmedSelectionFor(Root))
                SetCleanupFeedback(selected.Key, GogArchiveStrings.Get("Cleanup.Status." + result.Status, result.Status.ToString()) +
                    " · " + Format("Cleanup.Checked", "{0} read for verification", GogInstallSpaceService.FormatByteSize(result.CheckedBytes)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { if (!_disposed) SetCleanupFeedback(selected.Key, GogArchiveStrings.Get("Cancelled", "Check cancelled.")); }
        finally { IsPackageBusy = false; }
    }

    internal void RefreshCleanupResults(GogArchiveCleanupRun result)
    {
        if (_disposed) return;
        _lastAutomaticCleanupFailure = result == GogArchiveCleanupRun.Finished ? null : result;
        OnPropertyChanged(nameof(CleanupNotice));
        if (result != GogArchiveCleanupRun.Busy) ArchiveMetadataChanged();
    }

    private void SetCleanupFeedback(string key, string text)
    {
        _cleanupFeedback = (key, text);
        OnPropertyChanged(nameof(CleanupStatus));
    }

    private void RefreshCleanupCommands()
    {
        CheckCleanup.NotifyCanExecuteChanged();
        ApproveOriginal.NotifyCanExecuteChanged();
        RevokeOriginal.NotifyCanExecuteChanged();
        RetryCleanup.NotifyCanExecuteChanged();
        RemoveReviewedInstaller.NotifyCanExecuteChanged();
        ManageOriginals?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanApproveOriginal));
        OnPropertyChanged(nameof(CanRevokeOriginal));
        OnPropertyChanged(nameof(CanRemoveReviewedInstaller));
        OnPropertyChanged(nameof(CanRetryCleanup));
        OnPropertyChanged(nameof(CanCheckCleanup));
        OnPropertyChanged(nameof(CleanupStatus));
    }

    private static bool CanApproveRemoval(GogArchiveCleanupRow? row) =>
        row is { Reason: GogArchiveCleanupReason.AdoptedConsentRequired, Previous.Origin: GogArchiveReceiptOrigin.Adopted,
            Previous.Cleanup: { OriginalApproved: false, OriginalRevision: null } progress } &&
        progress.Replacement == row.Replacement?.GenerationId;

    private static bool CanRetryRecorded(GogArchiveCleanupRow? row) =>
        row is { Reason: GogArchiveCleanupReason.None, Previous.IsFullyRemoved: false } &&
        row.Previous.Cleanup?.OriginalRevision == null &&
        (row.Previous.Cleanup == null || row.Previous.Cleanup.Steps.All(s => s.State != GogArchiveCleanupStepState.Uncertain));

    private static string DescribeCleanupRun(GogArchiveCleanupRun result) =>
        GogArchiveStrings.Get("Cleanup.Run." + result, result == GogArchiveCleanupRun.Finished ? "Cleanup finished." : result.ToString());

    private static string RemovalPrompt(OverviewGenerationRow row)
    {
        var manual = row.Manual;
        var replacement = manual?.Replacement ?? row.Cleanup!.Replacement!;
        var files = manual?.Files.Select(file => (file.Directory, file.Name, file.Stamp.Size)) ??
            row.Cleanup!.Previous.Files.Select(file => (row.Cleanup.Previous.SourceDirectory, file.RelativePath, file.Size));
        var all = files.ToArray();
        return string.Join(Environment.NewLine, GogArchiveStrings.Get("Cleanup.ManualConfirm",
                "Remove only the files listed below once the replacement has been fully verified?"), string.Empty,
            manual is { Previous: null } ? GogArchiveStrings.Get("Cleanup.ManualNoProof", "There is no sufficient GOG evidence for this installer.") : "",
            GogArchiveStrings.CleanupPrevious + " · " + row.Version,
            Format("Cleanup.Reclaimable", "Potentially reclaimable space · {0}", GogInstallSpaceService.FormatByteSize(all.Sum(f => f.Item3))),
            string.Join(Environment.NewLine, all.Select(f => FileLabel(f.Item1, f.Item2, f.Item3))), string.Empty,
            GogArchiveStrings.CleanupReplacement + " · " + OverviewGenerationRow.GetDisplayVersion(replacement),
            string.Join(Environment.NewLine, replacement.Files.Select(f => FileLabel(replacement.SourceDirectory, f.RelativePath, f.Size))));

        static string FileLabel(string path, string name, long size) =>
            $"{Path.Combine(path, name)} · {GogInstallSpaceService.FormatByteSize(size)}";
    }
}
