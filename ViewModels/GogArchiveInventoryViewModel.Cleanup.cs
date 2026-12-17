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
    public bool CanCheckCleanup => SelectedOverviewGeneration is { HasUncertainCleanup: true } ||
        SelectedOverviewGeneration?.Cleanup is { CanCheck: true, Previous.IsFullyRemoved: false };
    public string CleanupCheckLabel => SelectedOverviewGeneration is { HasUncertainCleanup: true }
        ? GogArchiveStrings.Get("Cleanup.RecheckJournal", "Recheck cleanup status") : GogArchiveStrings.CleanupCheck;
    public bool CanRemoveReviewedInstaller => SelectedOverviewGeneration is { } row && !CanRetryReviewedRemoval(row.Cleanup) &&
        (row.Cleanup?.RemovalReplacement != null || row.Manual != null || _runCleanup != null && CanApproveRemoval(row.Cleanup));
    public bool CanRetryCleanup => CanRetryReviewedRemoval(SelectedOverviewGeneration?.Cleanup) ||
        _runCleanup != null && RetryTarget != null;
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
        RetryCleanup = new AsyncRelayCommand(ct => ChangeCleanupAsync(remove: false, ct), () => CanEditCleanup() && CanRetryCleanup);
        RemoveReviewedInstaller = new AsyncRelayCommand(ct => ChangeCleanupAsync(remove: true, ct),
            () => CanEditCleanup() && CanRemoveReviewedInstaller);
    }

    private async Task ChangeCleanupAsync(bool remove, CancellationToken ct)
    {
        if (!CanEditCleanup() || _cleanupPreview is not { } preview || SelectedOverviewGeneration is not { } row ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        var retry = RetryTarget;
        var recorded = row.Cleanup;
        if (remove ? !CanRemoveReviewedInstaller : !CanRetryCleanup) return;
        var retryReviewed = !remove && CanRetryReviewedRemoval(recorded);
        remove |= retryReviewed;

        var refresh = false;
        IsPackageBusy = true;
        try
        {
            var legacyPair = row.Manual is { Previous: not null, OriginalRevision: null } ? row.Manual : null;
            var prepared = remove && recorded != null && (recorded.RemovalReplacement != null || legacyPair != null)
                ? await _manifestStore.PrepareCleanupAsync(settings, preview, recorded, ct, legacyPair) : null;
            using var review = prepared?.ManualProof;
            if (prepared != null && review == null)
            {
                if (Current() && SelectedOverviewGeneration?.Key == row.Key)
                {
                    var message = DescribeCheck(recorded!, prepared);
                    SetCleanupFeedback(row.Key, message);
                    if (retryReviewed) SetManualCleanupOutcome(ManualSafetyCheckFailed + " · " + message);
                }
                refresh = true;
                return;
            }

            var manual = review?.Candidate ?? row.Manual;
            if (remove)
            {
                if (!Current() || SelectedOverviewGeneration?.Key != row.Key) return;
                var (message, files) = RemovalPrompt(row, manual, preview.Overview.Manifest.Root ?? Root);
                if (!await _confirmRemoval(message, files) || ct.IsCancellationRequested || !Current() ||
                    SelectedOverviewGeneration?.Key != row.Key) return;
            }

            SetManualCleanupOutcome(null);
            refresh = true;
            if (remove && manual != null)
            {
                var reading = manual.Previous != null && manual.OriginalRevision == null;
                var total = review?.VerificationBytes ?? manual.Replacement.Files.Aggregate(manual.Bytes,
                    (sum, part) => StoreDiskSpaceHelper.SaturatingAdd(sum, part.Size));
                var progress = new Progress<long>(bytes =>
                {
                    if (reading && Current() && !ct.IsCancellationRequested && RemovalProgress.Length != 0)
                        RemovalProgress = PairProgress(bytes, total);
                });
                if (reading) RemovalProgress = PairProgress(0, total);
                var result = review == null
                    ? await _manifestStore.RemoveReviewedInstallerAsync(settings, preview, manual, Current, ct, progress)
                    : await _manifestStore.RemoveCheckedGenerationAsync(settings, preview, review, Current, ct, progress);
                reading = false;
                if (Current() && result.Removed.Count > 0) InvalidateLocalArchiveCheck();
                if (Current())
                {
                    var count = result.Removed.Count;
                    var replacement = OverviewGenerationRow.GetDisplayVersion(manual.Replacement);
                    var outcome = result.Status == GogArchiveCleanupRun.Finished
                        ? count == 1
                            ? Format("Cleanup.CheckedRemovalSingle", "1 file was removed from {0}. Replacement {1} was kept.", row.Version, replacement)
                            : Format("Cleanup.CheckedRemovalResult", "{0} files removed from {1}. Replacement {2} was kept.",
                                count, row.Version, replacement)
                        : count == 1
                            ? GogArchiveStrings.Get("Cleanup.ManualRemovedSingle", "1 file confirmed removed.")
                            : Format("Cleanup.ManualRemoved", "{0} files confirmed removed.", count);
                    if (result.Status != GogArchiveCleanupRun.Finished)
                    {
                        outcome += " · " + (result.Cancelled ? GogArchiveStrings.Get("Cleanup.Cancelled", "Installer operation cancelled.") :
                            result.Status == GogArchiveCleanupRun.Protected ? ManualSafetyCheckFailed : DescribeCleanupRun(result.Status));
                        if (review != null && !result.Cancelled)
                            outcome += " " + GogArchiveStrings.Get("Cleanup.ConfirmAgain", "Review the current installer details and confirm removal again.");
                    }
                    SetManualCleanupOutcome(outcome);
                    if (review != null)
                    {
                        SetCleanupFeedback(row.Key, Format("Cleanup.Checked", "{0} read for verification",
                            GogInstallSpaceService.FormatByteSize(result.CheckedBytes)));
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
                if (Current())
                {
                    var outcome = result == GogArchiveCleanupRun.Protected ? ManualSafetyCheckFailed : DescribeCleanupRun(result);
                    SetCleanupFeedback(row.Key, outcome);
                    if (result != GogArchiveCleanupRun.Finished) SetManualCleanupOutcome(outcome);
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

        bool Current() => !_disposed && settings == ConfirmedSelectionFor(Root) && ReferenceEquals(preview, _cleanupPreview);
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
        OnPropertyChanged(nameof(CanRemoveReviewedInstaller));
        OnPropertyChanged(nameof(CanRetryCleanup));
        OnPropertyChanged(nameof(CanCheckCleanup));
        OnPropertyChanged(nameof(CleanupCheckLabel));
        OnPropertyChanged(nameof(CleanupStatus));
    }

    private static bool CanApproveRemoval(GogArchiveCleanupRow? row) =>
        row is { Reason: GogArchiveCleanupReason.AdoptedConsentRequired, Replacement: { } replacement,
            Previous.Origin: GogArchiveReceiptOrigin.Adopted,
            Previous.Cleanup: { OriginalApproved: false, OriginalRevision: null, ReviewedOriginal: false, ImportedConsent: null } progress } &&
        progress.Replacement == replacement.GenerationId && !GogArchiveManifestStore.IsReviewedOriginalPair(row.Previous, replacement);

    private static bool CanRetryReviewedRemoval(GogArchiveCleanupRow? row) =>
        row is { RemovalReplacement: not null, Previous.Cleanup: { OriginalApproved: true } journal } &&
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

    private static (string Message, IReadOnlyList<string> Files) RemovalPrompt(OverviewGenerationRow row,
        GogArchiveManualCleanupRow? manual, string root)
    {
        var replacement = manual?.Replacement ?? row.Cleanup!.Replacement!;
        var previous = manual?.Previous ?? row.Cleanup?.Previous;
        var files = manual?.Files.Select(file => (file.Directory, file.Name, file.Stamp.Size)) ??
            row.Cleanup!.Previous.Files.Select(file => (row.Cleanup.Previous.SourceDirectory, file.RelativePath, file.Size));
        var all = files.ToArray();
        var imported = previous?.Origin == GogArchiveReceiptOrigin.Adopted;
        var introduction = manual is { Previous: null } ? GogArchiveStrings.Get("Cleanup.ManualConfirm",
            "Permanently remove the listed installer files once the replacement has been fully verified?") :
            imported ? GogArchiveStrings.Get("Cleanup.ConfirmImportedRemoval",
            "Permanently remove the listed files of this previously imported installer?") :
            GogArchiveStrings.Get("Cleanup.ConfirmRemoval", "Permanently remove the listed predecessor files?");
        var verification = manual is { Previous: null } ? "" : GogArchiveStrings.Get("Cleanup.ConfirmVerification",
            "Retromind will fully verify both installer sets after confirmation. The replacement will be kept.");
        var title = manual?.Assignment.ProductTitle ?? previous?.Assignment.ProductTitle ?? replacement.Assignment.ProductId;
        var variant = string.Join(" · ", new[] { title, replacement.Platform.ToString(), replacement.Language, replacement.GroupId }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        var message = string.Join(Environment.NewLine, new[] { introduction, verification, variant,
            manual is { Previous: null } ? GogArchiveStrings.Get("Cleanup.ManualNoProof", "There is no sufficient GOG evidence for this installer.") : "",
            GogArchiveStrings.CleanupPrevious + " · " + row.Version,
            GogArchiveStrings.CleanupReplacement + " · " + OverviewGenerationRow.GetDisplayVersion(replacement),
            Format("Cleanup.ConfirmFiles", "{0} files · {1} potentially reclaimable", all.Length,
                GogInstallSpaceService.FormatByteSize(all.Aggregate(0L, (sum, file) => StoreDiskSpaceHelper.SaturatingAdd(sum, file.Item3))))
        }.Where(line => line.Length != 0));
        var details = new[] { GogArchiveStrings.CleanupPrevious }
            .Concat(all.Select(f => FileLabel(Path.Combine(root, f.Item1), f.Item2, f.Item3)))
            .Append(GogArchiveStrings.CleanupReplacement)
            .Concat(replacement.Files.Select(f => FileLabel(Path.Combine(root, replacement.SourceDirectory), f.RelativePath, f.Size)))
            .ToArray();
        return (message, details);

        static string FileLabel(string path, string name, long size) =>
            $"{Path.Combine(path, name)} · {GogInstallSpaceService.FormatByteSize(size)}";
    }
}
