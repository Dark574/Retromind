using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private GogArchiveCleanupPreview? _cleanupPreview;
    private OverviewFilter? _cleanupFilter;
    private (string Key, string Text)? _cleanupFeedback;
    private GogArchiveManualCleanupProof? _checkedCleanup;
    private string? _manualCleanupOutcome;
    private GogArchiveCleanupRun? _lastAutomaticCleanupFailure;
    private Func<string, Task<bool>> _confirmRemoval = null!;
    private Func<DownloadSettings, string?, IReadOnlyList<GogArchiveCleanupApproval>?, CancellationToken,
        Task<GogArchiveCleanupRun>>? _runCleanup;

    public IAsyncRelayCommand CheckCleanup { get; private set; } = null!;
    public IAsyncRelayCommand ApproveOriginal { get; private set; } = null!;
    public IAsyncRelayCommand RevokeOriginal { get; private set; } = null!;
    public IAsyncRelayCommand RetryCleanup { get; private set; } = null!;
    public IAsyncRelayCommand RemoveReviewedInstaller { get; private set; } = null!;
    public bool CanCheckCleanup => SelectedOverviewGeneration is { HasUncertainCleanup: true } ||
        SelectedOverviewGeneration?.Cleanup is { CanCheck: true, Previous.IsFullyRemoved: false };
    public string CleanupCheckLabel => SelectedOverviewGeneration is { HasUncertainCleanup: true }
        ? GogArchiveStrings.Get("Cleanup.RecheckJournal", "Recheck cleanup status") : GogArchiveStrings.CleanupCheck;
    public bool CanRemoveReviewedInstaller => SelectedOverviewGeneration is { } row &&
        (SelectedCleanupProof != null || row.Manual != null || _runCleanup != null && CanApproveRemoval(row.Cleanup));
    private GogArchiveManualCleanupProof? SelectedCleanupProof => _checkedCleanup is { } proof &&
        ReferenceEquals(proof.Preview, _cleanupPreview) &&
        SelectedOverviewGeneration?.Receipt?.GenerationId == proof.Candidate.Previous?.GenerationId ? proof : null;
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
        RemoveReviewedInstaller.CanBeCanceled;
    public string CleanupNotice => _manualCleanupOutcome ?? (_cleanupPreview?.Originals.FirstOrDefault(state => state.Key == null)?.Reason is { } reason
        ? GogArchiveStrings.Get(reason, reason)
        : _lastAutomaticCleanupFailure is { } failure ? DescribeCleanupRun(failure) : string.Empty);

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
        CancellationToken, Task<GogArchiveCleanupRun>>? runCleanup, Func<string, Task<bool>> confirmRemoval)
    {
        _runCleanup = runCleanup;
        _confirmRemoval = confirmRemoval;
        CheckCleanup = new AsyncRelayCommand(CheckCleanupAsync, () => CanEditCleanup() && CanCheckCleanup);
        ApproveOriginal = new AsyncRelayCommand(ct => SaveSelectedOriginalAsync(GogOriginalDecisionKind.Approved, ct),
            () => CanEditCleanup() && CanApproveOriginal);
        ApproveOriginalFamily = new AsyncRelayCommand(ApproveFamilyAsync, () => CanEditCleanup() && CanApproveOriginalFamily);
        RevokeOriginal = new AsyncRelayCommand(ct => SaveSelectedOriginalAsync(GogOriginalDecisionKind.Revoked, ct),
            () => CanEditCleanup() && CanRevokeOriginal);
        RetryCleanup = new AsyncRelayCommand(ct => ChangeCleanupAsync(remove: false, ct), () => CanEditCleanup() && CanRetryCleanup);
        RemoveReviewedInstaller = new AsyncRelayCommand(ct => ChangeCleanupAsync(remove: true, ct),
            () => CanEditCleanup() && CanRemoveReviewedInstaller);
    }

    private async Task ChangeCleanupAsync(bool remove, CancellationToken ct)
    {
        if (!CanEditCleanup() || _cleanupPreview is not { } preview || SelectedOverviewGeneration is not { } row ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        var retry = RetryTarget;
        var proof = SelectedCleanupProof;
        var manual = proof?.Candidate ?? row.Manual;
        var recorded = row.Cleanup;
        if (remove ? !CanRemoveReviewedInstaller : !CanRetryCleanup) return;

        IsPackageBusy = true;
        try
        {
            if (remove && (!await _confirmRemoval(RemovalPrompt(row, manual, proof != null, preview.Overview.Manifest.Root ?? Root)) ||
                ct.IsCancellationRequested || !Current() ||
                SelectedOverviewGeneration?.Key != row.Key)) return;
            SetManualCleanupOutcome(null);
            if (remove && manual != null)
            {
                _checkedCleanup = null;
                using var usedProof = proof;
                var result = proof == null
                    ? await _manifestStore.RemoveReviewedInstallerAsync(settings, preview, manual, Current, ct)
                    : await _manifestStore.RemoveCheckedGenerationAsync(settings, preview, proof, Current, ct);
                if (Current() && result.Removed.Count > 0) InvalidateLocalArchiveCheck();
                var outcome = Format("Cleanup.ManualRemoved", "{0} files confirmed removed.", result.Removed.Count);
                if (result.Status != GogArchiveCleanupRun.Finished) outcome += " · " + DescribeCleanupRun(result.Status);
                if (proof != null && result.Status != GogArchiveCleanupRun.Finished)
                    outcome += " " + GogArchiveStrings.Get("Cleanup.CheckAgain", "Check predecessor and replacement again before retrying.");
                if (Current())
                {
                    if (proof != null)
                    {
                        if (result.Status == GogArchiveCleanupRun.Finished)
                            outcome = Format("Cleanup.CheckedRemovalResult", "{0} files removed from {1}. Replacement {2} was kept.",
                                result.Removed.Count, row.Version, OverviewGenerationRow.GetDisplayVersion(manual.Replacement));
                        SetManualCleanupOutcome(outcome);
                    }
                    else
                        SetCleanupFeedback(row.Key, outcome);
                }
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
        if (!CanEditCleanup() || _cleanupPreview is not { } preview || SelectedOverviewGeneration is not { } selected ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        ClearCheckedCleanup();
        SetManualCleanupOutcome(null);
        IsPackageBusy = true;
        var total = selected.Cleanup is { Replacement: { } replacement } pair ? replacement.Files.Aggregate(pair.DocumentedBytes,
            (sum, part) => StoreDiskSpaceHelper.SaturatingAdd(sum, part.Size)) : 0;
        var reading = true;
        var progress = new Progress<long>(bytes =>
        {
            if (reading && !_disposed && !ct.IsCancellationRequested && ReferenceEquals(preview, _cleanupPreview))
                ShowProgress(bytes);
        });
        try
        {
            if (selected.HasUncertainCleanup)
            {
                await _manifestStore.RefreshReviewedCleanupAsync(settings, ct);
                if (!_disposed && ReferenceEquals(preview, _cleanupPreview) && settings == ConfirmedSelectionFor(Root))
                    ArchiveMetadataChanged();
                return;
            }
            if (selected.Cleanup is not { } row) return;
            ShowProgress(0);
            var result = await _manifestStore.CheckCleanupAsync(settings, preview, row, progress, ct);
            reading = false;
            if (!_disposed && ReferenceEquals(preview, _cleanupPreview) && settings == ConfirmedSelectionFor(Root))
            {
                _checkedCleanup = result.ManualProof;
                var status = result.ManualProof is { } verified
                    ? verified.MissingHistoricalModes
                        ? GogArchiveStrings.Get("Cleanup.CheckedHistorical", "Both installer sets verified. Historical permissions were missing. The checked predecessor can now be removed manually.")
                        : GogArchiveStrings.Get("Cleanup.CheckedPair", "Both installer sets verified. The checked predecessor can now be removed manually.")
                    : GogArchiveStrings.Get("Cleanup.Status." + result.Status, result.Status.ToString());
                if (result.CheckIssue != GogArchiveCleanupCheckIssue.None)
                    status += " · " + Format("Cleanup.CheckIssue." + result.CheckIssue, "{0} could not be verified.", result.CheckPath ?? "");
                else if (result.Reason != row.Reason)
                    status += " · " + GogArchiveStrings.Get("Cleanup.Reason." + result.Reason, result.Reason.ToString());
                SetCleanupFeedback(selected.Key, status + " · " +
                    Format("Cleanup.Checked", "{0} read for verification", GogInstallSpaceService.FormatByteSize(result.CheckedBytes)));
            }
            else
                result.ManualProof?.Dispose();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { if (!_disposed) SetCleanupFeedback(selected.Key, GogArchiveStrings.Get("Cancelled", "Check cancelled.")); }
        finally { reading = false; IsPackageBusy = false; RefreshCleanupCommands(); }

        void ShowProgress(long bytes) => SetCleanupFeedback(selected.Key, Format("Cleanup.PairProgress",
            "Checking predecessor and replacement · {0} of {1} read", GogInstallSpaceService.FormatByteSize(bytes),
            GogInstallSpaceService.FormatByteSize(total)));
    }

    private void ClearCheckedCleanup()
    {
        _checkedCleanup?.Dispose();
        _checkedCleanup = null;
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

    private void SetManualCleanupOutcome(string? outcome)
    {
        _manualCleanupOutcome = outcome;
        OnPropertyChanged(nameof(CleanupNotice));
    }

    private void RefreshCleanupCommands()
    {
        CheckCleanup.NotifyCanExecuteChanged();
        RefreshOriginalApprovalCommands();
        RetryCleanup.NotifyCanExecuteChanged();
        RemoveReviewedInstaller.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanRemoveReviewedInstaller));
        OnPropertyChanged(nameof(CanRetryCleanup));
        OnPropertyChanged(nameof(CanCheckCleanup));
        OnPropertyChanged(nameof(CleanupCheckLabel));
        OnPropertyChanged(nameof(CleanupStatus));
    }

    private static bool CanApproveRemoval(GogArchiveCleanupRow? row) =>
        row is { Reason: GogArchiveCleanupReason.AdoptedConsentRequired, Previous.Origin: GogArchiveReceiptOrigin.Adopted,
            Previous.Cleanup: { OriginalApproved: false, OriginalRevision: null, ReviewedOriginal: false } progress } &&
        progress.Replacement == row.Replacement?.GenerationId;

    private static bool CanRetryRecorded(GogArchiveCleanupRow? row) =>
        row is { Reason: GogArchiveCleanupReason.None, Previous.IsFullyRemoved: false } &&
        row.Previous.Cleanup is not ({ OriginalRevision: not null } or { ReviewedOriginal: true }) &&
        (row.Previous.Cleanup == null || row.Previous.Cleanup.Steps.All(s => s.State != GogArchiveCleanupStepState.Uncertain));

    private static string DescribeCleanupRun(GogArchiveCleanupRun result) =>
        GogArchiveStrings.Get("Cleanup.Run." + result, result == GogArchiveCleanupRun.Finished ? "Cleanup finished." : result.ToString());

    private static string RemovalPrompt(OverviewGenerationRow row, GogArchiveManualCleanupRow? manual, bool checkedPair, string root)
    {
        var replacement = manual?.Replacement ?? row.Cleanup!.Replacement!;
        var previous = manual?.Previous ?? row.Cleanup?.Previous;
        var files = manual?.Files.Select(file => (file.Directory, file.Name, file.Stamp.Size)) ??
            row.Cleanup!.Previous.Files.Select(file => (row.Cleanup.Previous.SourceDirectory, file.RelativePath, file.Size));
        var all = files.ToArray();
        var imported = checkedPair && previous?.Origin == GogArchiveReceiptOrigin.Adopted;
        var introduction = imported ? GogArchiveStrings.Get("Cleanup.CheckedImportedConfirm",
            "Permanently remove the listed files of this previously imported installer? The replacement will be kept.") :
            checkedPair ? GogArchiveStrings.Get("Cleanup.CheckedConfirm",
                "Permanently remove the checked predecessor? The replacement will be kept.") :
                GogArchiveStrings.Get("Cleanup.ManualConfirm", "Remove only the files listed below once the replacement has been fully verified?");
        var title = manual?.Assignment.ProductTitle ?? previous?.Assignment.ProductTitle ?? replacement.Assignment.ProductId;
        var variant = string.Join(" · ", new[] { title, replacement.Platform.ToString(), replacement.Language, replacement.GroupId }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        return string.Join(Environment.NewLine, introduction, string.Empty, variant,
            manual is { Previous: null } ? GogArchiveStrings.Get("Cleanup.ManualNoProof", "There is no sufficient GOG evidence for this installer.") : "",
            GogArchiveStrings.CleanupPrevious + " · " + row.Version,
            GogArchiveStrings.CleanupReplacement + " · " + OverviewGenerationRow.GetDisplayVersion(replacement),
            Format("Cleanup.ConfirmFiles", "{0} files · {1} potentially reclaimable", all.Length,
                GogInstallSpaceService.FormatByteSize(all.Aggregate(0L, (sum, file) => StoreDiskSpaceHelper.SaturatingAdd(sum, file.Item3)))),
            string.Empty, GogArchiveStrings.CleanupPrevious,
            string.Join(Environment.NewLine, all.Select(f => FileLabel(imported ? Path.Combine(root, f.Item1) : f.Item1, f.Item2, f.Item3))),
            string.Empty, GogArchiveStrings.CleanupReplacement,
            string.Join(Environment.NewLine, replacement.Files.Select(f => FileLabel(replacement.SourceDirectory, f.RelativePath, f.Size))));

        static string FileLabel(string path, string name, long size) =>
            $"{Path.Combine(path, name)} · {GogInstallSpaceService.FormatByteSize(size)}";
    }
}
