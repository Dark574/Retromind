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
    private Func<DownloadSettings, string?, CancellationToken,
        Task<GogArchiveCleanupRun>>? _runCleanup;

    public IAsyncRelayCommand CheckCleanup { get; private set; } = null!;
    public IAsyncRelayCommand RevokeOriginal { get; private set; } = null!;
    public IAsyncRelayCommand RetryCleanup { get; private set; } = null!;
    public IAsyncRelayCommand RemoveReviewedInstaller { get; private set; } = null!;
    public bool CanCheckCleanup => SelectedOverviewGeneration is { HasUncertainCleanup: true } or { HasCleanupWorkspace: true } ||
        SelectedOverviewGeneration?.Receipt?.Cleanup is { Steps.IsEmpty: false };
    public string CleanupCheckLabel => SelectedOverviewGeneration is { HasUncertainCleanup: true } or { HasCleanupWorkspace: true }
        ? GogArchiveStrings.Get("Cleanup.RecheckJournal", "Recheck cleanup status") : GogArchiveStrings.CleanupCheck;
    public bool CanRetryCleanup => _removal?.CanReturn == true || _cleanupPreview?.Overview.Manifest.Document?.Removal == null &&
        _removal?.SupersedesCleanup != true && _runCleanup != null && RetryTarget != null;
    public string RetryCleanupLabel => _removal?.CanReturn == true ? DeleteText("Return") : GogArchiveStrings.CleanupRetry;
    private string? RetryTarget => SelectedOverviewGeneration?.Cleanup is { Reason: GogArchiveCleanupReason.None, Previous.IsFullyRemoved: false } row &&
        row.Previous.Cleanup?.Steps.Any(s => s.State == GogArchiveCleanupStepState.Uncertain) != true ? row.Previous.GenerationId : null;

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
        : string.Empty);

    public IReadOnlyList<OverviewFilter> OverviewCleanupOptions { get; } =
    [
        AllFilter("Cleanup.All", "All installer sets"),
        new("Candidates", GogArchiveStrings.Get("Cleanup.Candidates", "GOG: superseded installers")),
        new("Attention", GogArchiveStrings.Get("Cleanup.Attention", "GOG: review cleanup")),
        new("Multiple", GogArchiveStrings.Get("Cleanup.Multiple", "GOG: multiple generations"))
    ];

    public OverviewFilter? CleanupFilter
    {
        get => _cleanupFilter;
        set { if (SetProperty(ref _cleanupFilter, value)) FilterOverview(); }
    }

    private bool MatchesCleanupFilter(OverviewProductRow product, OverviewGenerationRow row) => CleanupFilter?.Key switch
    {
        "Candidates" => row.IsCleanupCandidate,
        "Attention" => row.CleanupNeedsAttention || row.Cleanup?.Reason is
            GogArchiveCleanupReason.UnlinkedReplacement or GogArchiveCleanupReason.UnclearVersionOrder,
        "Multiple" => row.Receipt != null && !row.HasCompletedRemoval && product.InstallerSets.Any(other =>
            other.Receipt != null && !other.HasCompletedRemoval && other.Key != row.Key &&
            other.Platform == row.Platform && other.Language == row.Language),
        _ => true
    };

    private bool CanEditCleanup() => !_disposed && IsArchiveHome && !IsTargetLocked &&
        _cleanupPreview?.Overview.Manifest.Status == GogArchiveManifestStatus.Ready && ConfirmedSelectionFor(Root) != null;

    private void ConfigureCleanup(Func<DownloadSettings, string?, CancellationToken,
        Task<GogArchiveCleanupRun>>? runCleanup, Func<string, IReadOnlyList<string>, Task<bool>> confirmRemoval)
    {
        _runCleanup = runCleanup;
        _confirmRemoval = confirmRemoval;
        CheckCleanup = new AsyncRelayCommand(CheckCleanupAsync, () => CanEditCleanup() && CanCheckCleanup);
        RevokeOriginal = new AsyncRelayCommand(RevokeSelectedOriginalAsync, () => CanEditCleanup() && CanRevokeOriginal);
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
            if (_runCleanup != null && retry != null)
            {
                refresh = true;
                var result = await _runCleanup(settings, retry, ct);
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
        try
        {
            await _manifestStore.RefreshReviewedCleanupAsync(settings, ct);
            if (!_disposed && ReferenceEquals(preview, _cleanupPreview) && settings == ConfirmedSelectionFor(Root)) ArchiveMetadataChanged();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { SetCleanupFeedback(selected.Key, ManualSafetyCheckFailed); }
        finally { IsPackageBusy = false; RefreshCleanupCommands(); }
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

    private static string ManualSafetyCheckFailed =>
        GogArchiveStrings.Get("Cleanup.ManualSafetyCheckFailed", "Removal was stopped by a safety check.");

    private static string DescribeCleanupRun(GogArchiveCleanupRun result) =>
        GogArchiveStrings.Get("Cleanup.Run." + result, result == GogArchiveCleanupRun.Finished ? "Cleanup finished." : result.ToString());

}
