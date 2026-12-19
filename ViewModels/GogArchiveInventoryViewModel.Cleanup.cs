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
    private string _removalProgress = string.Empty;
    private string? _manualCleanupOutcome;
    private GogArchiveCleanupRun? _lastAutomaticCleanupFailure;
    private Func<string, IReadOnlyList<string>, Task<bool>> _confirmRemoval = null!;
    private Func<DownloadSettings, string?, IReadOnlyList<GogArchiveCleanupApproval>?, CancellationToken,
        Task<GogArchiveCleanupRun>>? _runCleanup;

    public IAsyncRelayCommand CheckCleanup { get; private set; } = null!;
    public IAsyncRelayCommand ApproveOriginal { get; private set; } = null!;
    public IAsyncRelayCommand RevokeOriginal { get; private set; } = null!;
    public IAsyncRelayCommand RetryCleanup { get; private set; } = null!;
    public IAsyncRelayCommand RemoveReviewedInstaller { get; private set; } = null!;
    public bool CanCheckCleanup => SelectedOverviewGeneration is { HasUncertainCleanup: true } or { HasCleanupWorkspace: true } ||
        SelectedOverviewGeneration?.Cleanup is { CanCheck: true, Previous.IsFullyRemoved: false };
    public string CleanupCheckLabel => SelectedOverviewGeneration is { HasUncertainCleanup: true } or { HasCleanupWorkspace: true }
        ? GogArchiveStrings.Get("Cleanup.RecheckJournal", "Recheck cleanup status") : GogArchiveStrings.CleanupCheck;
    public bool CanRetryCleanup => _removal?.CanReturn == true || _cleanupPreview?.Overview.Manifest.Document?.Removal == null &&
        (InterruptedOriginal != null || _removal?.SupersedesCleanup != true &&
            (CanRetryReviewedRemoval(SelectedOverviewGeneration?.Cleanup, LegacyReviewedRetry) ||
                _runCleanup != null && RetryTarget != null));
    private GogArchiveManualCleanupRow? LegacyReviewedRetry => SelectedOverviewGeneration?.Receipt is { } receipt
        ? _cleanupPreview?.ManualRows.FirstOrDefault(candidate => candidate.OriginalRevision == null &&
            candidate.Previous?.GenerationId == receipt.GenerationId)
        : null;
    private GogArchiveManualCleanupRow? InterruptedOriginal => SelectedOverviewGeneration is { } row
        ? _cleanupPreview?.ManualRows.FirstOrDefault(candidate => candidate.OriginalRevision is { } revision &&
            row.History.Any(item => item.Progress?.OriginalRevision == revision &&
                item.Progress.Replacement == candidate.Replacement.GenerationId))
        : null;
    public string RetryCleanupLabel => _removal?.CanReturn == true ? DeleteText("Return") : GogArchiveStrings.CleanupRetry;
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
    public bool IsCleanupCancellable => string.IsNullOrEmpty(RemovalProgress) &&
        (CheckCleanup.CanBeCanceled || RetryCleanup.CanBeCanceled || RemoveReviewedInstaller.CanBeCanceled);
    public string RemovalProgress
    {
        get => _removalProgress;
        private set { if (SetProperty(ref _removalProgress, value)) OnPropertyChanged(nameof(IsCleanupCancellable)); }
    }
    public string CleanupNotice => _manualCleanupOutcome ?? (_lastAutomaticCleanupFailure is { } failure
        ? Format("Cleanup.AutomaticNotice", "Automatic archive cleanup: {0}", DescribeCleanupRun(failure))
        : _cleanupPreview?.Originals.FirstOrDefault(state => state.Key == null)?.Reason is { } reason
            ? GogArchiveStrings.Get(reason, reason) : string.Empty);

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
        CancellationToken, Task<GogArchiveCleanupRun>>? runCleanup, Func<string, IReadOnlyList<string>, Task<bool>> confirmRemoval)
    {
        _runCleanup = runCleanup;
        _confirmRemoval = confirmRemoval;
        CheckCleanup = new AsyncRelayCommand(CheckCleanupAsync, () => CanEditCleanup() && CanCheckCleanup);
        ApproveOriginal = new AsyncRelayCommand(ct => SaveSelectedOriginalAsync(GogOriginalDecisionKind.Approved, ct),
            () => CanEditCleanup() && CanApproveOriginal);
        ApproveOriginalFamily = new AsyncRelayCommand(ApproveFamilyAsync, () => CanEditCleanup() && CanApproveOriginalFamily);
        RevokeOriginal = new AsyncRelayCommand(ct => SaveSelectedOriginalAsync(GogOriginalDecisionKind.Revoked, ct),
            () => CanEditCleanup() && CanRevokeOriginal);
        RetryCleanup = new AsyncRelayCommand(RetryCleanupAsync, () => CanEditCleanup() && CanRetryCleanup);
        RemoveReviewedInstaller = new AsyncRelayCommand(DeleteInstallerAsync, CanDeleteInstaller);
    }

    // Existing journals retain their pair-specific authorization and digest checks.
    private async Task RetryCleanupAsync(CancellationToken ct)
    {
        if (!CanEditCleanup() || !CanRetryCleanup || _cleanupPreview is not { } preview ||
            SelectedOverviewGeneration is not { } row || ConfirmedSelectionFor(Root) is not { } settings) return;
        if (_removal?.CanReturn == true)
        {
            await RunRemovalAsync(ct, returning: true);
            return;
        }
        var retry = RetryTarget;
        IsPackageBusy = true;
        var refresh = false;
        try
        {
            var original = InterruptedOriginal;
            var legacy = LegacyReviewedRetry;
            if (original != null || CanRetryReviewedRemoval(row.Cleanup, legacy))
            {
                var prepared = original == null ? await _manifestStore.PrepareCleanupAsync(settings, preview, row.Cleanup!, ct, legacy) : null;
                using var review = prepared?.ManualProof;
                if (prepared != null && review == null)
                {
                    if (Current()) SetManualCleanupOutcome(ManualSafetyCheckFailed + " · " + DescribeCheck(row.Cleanup!, prepared));
                    refresh = true;
                    return;
                }
                var manual = original ?? review!.Candidate;
                var (message, files) = LegacyPrompt(row, manual, preview.Overview.Manifest.Root ?? Root);
                if (!Current() || !await _confirmRemoval(message, files) || !Current() || ct.IsCancellationRequested) return;
                refresh = true;
                if (review != null) RemovalProgress = PairProgress(0, review.VerificationBytes);
                var result = review == null
                    ? await _manifestStore.RemoveReviewedInstallerAsync(settings, preview, manual, Current, ct)
                    : await _manifestStore.RemoveCheckedGenerationAsync(settings, preview, review, Current, ct,
                    new Progress<long>(bytes =>
                    {
                        if (Current() && RemovalProgress.Length != 0) RemovalProgress = PairProgress(bytes, review.VerificationBytes);
                    }));
                if (!Current()) return;
                if (result.Removed.Count > 0) InvalidateLocalArchiveCheck();
                var replacement = OverviewGenerationRow.GetDisplayVersion(manual.Replacement);
                var outcome = result.Status != GogArchiveCleanupRun.Finished
                    ? ManualSafetyCheckFailed + " · " + DescribeCleanupRun(result.Status)
                    : result.Removed.Count == 1
                        ? Format("Cleanup.CheckedRemovalSingle", "1 file was removed from {0}. Replacement {1} was kept.", row.Version, replacement)
                        : Format("Cleanup.CheckedRemovalResult", "{0} files removed from {1}. Replacement {2} was kept.",
                            result.Removed.Count, row.Version, replacement);
                SetManualCleanupOutcome(outcome);
                SetCleanupFeedback(row.Key, outcome);
            }
            else if (_runCleanup != null && retry != null)
            {
                refresh = true;
                var result = await _runCleanup(settings, retry, null, ct);
                if (Current())
                {
                    var outcome = result == GogArchiveCleanupRun.Protected ? ManualSafetyCheckFailed : DescribeCleanupRun(result);
                    SetCleanupFeedback(row.Key, outcome);
                    SetManualCleanupOutcome(result == GogArchiveCleanupRun.Finished ? null : outcome);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { if (Current()) SetCleanupFeedback(row.Key, GogArchiveStrings.Get("Cleanup.Cancelled", "Installer operation cancelled.")); }
        finally
        {
            RemovalProgress = string.Empty;
            IsPackageBusy = false;
            if (refresh) ArchiveMetadataChanged();
        }

        bool Current() => !_disposed && settings == ConfirmedSelectionFor(Root) &&
            ReferenceEquals(preview, _cleanupPreview) && SelectedOverviewGeneration?.Key == row.Key;
    }

    private async Task CheckCleanupAsync(CancellationToken ct)
    {
        if (!CanEditCleanup() || _cleanupPreview is not { } preview || SelectedOverviewGeneration is not { } selected ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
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
            if (selected.HasUncertainCleanup || selected.HasCleanupWorkspace)
            {
                await _manifestStore.RefreshReviewedCleanupAsync(settings, ct);
                if (!_disposed && ReferenceEquals(preview, _cleanupPreview) && settings == ConfirmedSelectionFor(Root))
                    ArchiveMetadataChanged();
                return;
            }
            if (selected.Cleanup is not { } row) return;
            ShowProgress(0);
            var result = await _manifestStore.CheckCleanupAsync(settings, preview, row, progress, ct);
            using var review = result.ManualProof;
            reading = false;
            if (!_disposed && ReferenceEquals(preview, _cleanupPreview) && settings == ConfirmedSelectionFor(Root))
            {
                SetCleanupFeedback(selected.Key, DescribeCheck(row, result) + " · " +
                    Format("Cleanup.Checked", "{0} read for verification", GogInstallSpaceService.FormatByteSize(result.CheckedBytes)));
                if (result.Status == GogArchiveCleanupStatus.Passed)
                    await ReloadStoredChecksAsync(settings, preview.Overview, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { if (!_disposed) SetCleanupFeedback(selected.Key, GogArchiveStrings.Get("Cleanup.Cancelled", "Installer operation cancelled.")); }
        finally { reading = false; IsPackageBusy = false; RefreshCleanupCommands(); }

        void ShowProgress(long bytes) => SetCleanupFeedback(selected.Key, PairProgress(bytes, total));
    }

    private static string PairProgress(long bytes, long total) => Format("Cleanup.PairProgress",
        "Checking predecessor and replacement · {0} of {1} read", GogInstallSpaceService.FormatByteSize(bytes),
        GogInstallSpaceService.FormatByteSize(total));

    private static string DescribeCheck(GogArchiveCleanupRow row, GogArchiveCleanupRow result)
    {
        var status = result.ManualProof is { } reviewed
            ? reviewed.MissingHistoricalModes
                ? GogArchiveStrings.Get("Cleanup.CheckedHistorical", "Both installer sets verified. Historical permissions were missing.")
                : GogArchiveStrings.Get("Cleanup.CheckedPair", "Both installer sets verified.")
            : GogArchiveStrings.Get("Cleanup.Status." + result.Status, result.Status.ToString());
        if (result.CheckIssue != GogArchiveCleanupCheckIssue.None)
            return status + " · " + Format("Cleanup.CheckIssue." + result.CheckIssue, "{0} could not be verified.", result.CheckPath ?? "");
        if (result.Reason != row.Reason)
            return status + " · " + GogArchiveStrings.Get("Cleanup.Reason." + result.Reason, result.Reason.ToString());
        return status;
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
        PrepareRemoval();
        OnPropertyChanged(nameof(CanRetryCleanup));
        OnPropertyChanged(nameof(CanCheckCleanup));
        OnPropertyChanged(nameof(CleanupCheckLabel));
        OnPropertyChanged(nameof(CleanupStatus));
    }

    private static bool HasPendingOriginalApproval(GogArchiveCleanupRow? row) =>
        row is { Reason: GogArchiveCleanupReason.AdoptedConsentRequired, Replacement: { } replacement,
            Previous.Origin: GogArchiveReceiptOrigin.Adopted,
            Previous.Cleanup: { OriginalApproved: false, OriginalRevision: null, ReviewedOriginal: false, ImportedConsent: null } progress } &&
        progress.Replacement == replacement.GenerationId && !GogArchiveManifestStore.IsReviewedOriginalPair(row.Previous, replacement);

    private static bool CanRetryReviewedRemoval(GogArchiveCleanupRow? row, GogArchiveManualCleanupRow? legacy) =>
        row is { Previous.Cleanup: { } journal } && (row.RemovalReplacement != null || legacy != null) &&
        (journal.OriginalApproved || journal.ReviewedOriginal || journal.JobId == journal.Consent) &&
        (!journal.Steps.IsEmpty || journal.Block != GogArchiveCleanupBlock.None);

    private static bool CanRetryRecorded(GogArchiveCleanupRow? row) =>
        row is { Reason: GogArchiveCleanupReason.None, Replacement: { } replacement, Previous.IsFullyRemoved: false } &&
        row.Previous.Cleanup is not ({ OriginalRevision: not null } or { ReviewedOriginal: true }) &&
        (!GogArchiveManifestStore.IsReviewedOriginalPair(row.Previous, replacement) || row.ImportedConsent != null) &&
        (row.Previous.Cleanup == null || row.Previous.Cleanup.Steps.All(s => s.State != GogArchiveCleanupStepState.Uncertain));

    private static string ManualSafetyCheckFailed =>
        GogArchiveStrings.Get("Cleanup.ManualSafetyCheckFailed", "Removal was stopped by a safety check.");

    private static string DescribeCleanupRun(GogArchiveCleanupRun result) =>
        GogArchiveStrings.Get("Cleanup.Run." + result, result == GogArchiveCleanupRun.Finished ? "Cleanup finished." : result.ToString());

    private static (string Message, IReadOnlyList<string> Files) LegacyPrompt(OverviewGenerationRow row,
        GogArchiveManualCleanupRow manual, string root)
    {
        var message = string.Join(Environment.NewLine, manual.Assignment.ProductTitle, row.Version,
            GogArchiveStrings.Get("Cleanup.ConfirmVerification", "Both installer sets will be verified."),
            GogArchiveStrings.Get("Cleanup.ConfirmRemoval", "Permanently remove the listed predecessor files?"));
        return (message, manual.Files.Select(f => Path.Combine(root, f.Directory, f.Name) +
            " · " + GogInstallSpaceService.FormatByteSize(f.Stamp.Size)).ToArray());
    }
}
