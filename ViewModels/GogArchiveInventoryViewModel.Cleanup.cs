using System;
using System.Collections.Generic;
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
    private IReadOnlyList<CleanupRow> _cleanupRows = [];
    private IReadOnlyList<string> _cleanupIssues = [];
    private CleanupRow? _selectedCleanup;
    private int _selectedArchiveTab;
    private string _cleanupStatus = string.Empty;
    private bool _refreshCleanupResults;
    private GogArchiveCleanupRun? _lastCleanupRun;
    private Func<DownloadSettings, string?, IReadOnlyList<GogArchiveCleanupApproval>?, CancellationToken,
        Task<GogArchiveCleanupRun>>? _runCleanup;

    public IAsyncRelayCommand OpenCleanupPreview { get; private set; } = null!;
    public IAsyncRelayCommand LoadCleanupPreview { get; private set; } = null!;
    public IAsyncRelayCommand CheckCleanup { get; private set; } = null!;
    public IAsyncRelayCommand ApproveCleanup { get; private set; } = null!;
    public IAsyncRelayCommand RetryCleanup { get; private set; } = null!;
    public IReadOnlyList<CleanupRow> CleanupRows { get => _cleanupRows; private set => SetProperty(ref _cleanupRows, value); }
    public IReadOnlyList<string> CleanupIssues { get => _cleanupIssues; private set => SetProperty(ref _cleanupIssues, value); }
    public string CleanupStatus { get => _cleanupStatus; private set => SetProperty(ref _cleanupStatus, value); }
    public int SelectedArchiveTab
    {
        get => _selectedArchiveTab;
        set { if (SetProperty(ref _selectedArchiveTab, value)) RefreshArchiveNavigation(); }
    }
    public CleanupRow? SelectedCleanup
    {
        get => _selectedCleanup;
        set
        {
            if (SetProperty(ref _selectedCleanup, value))
            {
                CheckCleanup.NotifyCanExecuteChanged();
                RetryCleanup.NotifyCanExecuteChanged();
            }
        }
    }

    private void ConfigureCleanup(Func<DownloadSettings, string?, IReadOnlyList<GogArchiveCleanupApproval>?,
        CancellationToken, Task<GogArchiveCleanupRun>>? runCleanup)
    {
        _runCleanup = runCleanup;
        OpenCleanupPreview = new AsyncRelayCommand(async ct =>
        {
            SelectedArchiveTab = 1;
            await ReadCleanupPreviewAsync(ct);
        }, CanLoadCleanup);
        LoadCleanupPreview = new AsyncRelayCommand(ReadCleanupPreviewAsync, CanLoadCleanup);
        CheckCleanup = new AsyncRelayCommand(CheckCleanupAsync,
            () => CanLoadCleanup() && ConfirmedSelectionFor(Root) != null && SelectedCleanup?.Result.CanCheck == true);
        ApproveCleanup = new AsyncRelayCommand(ApproveCleanupAsync,
            () => CanRunCleanup() && CleanupRows.Any(row => row.CanApprove));
        RetryCleanup = new AsyncRelayCommand(ct => RunCleanupAsync(SelectedCleanup?.Result.Previous.GenerationId, null, ct),
            () => CanRunCleanup() && SelectedCleanup?.CanRetry == true);
    }

    private bool CanRunCleanup() => _runCleanup != null && CanLoadCleanup() &&
        ConfirmedSelectionFor(Root)?.GogRetention == GogInstallerRetention.RemoveSuperseded;

    private async Task ApproveCleanupAsync(CancellationToken ct)
    {
        var marked = CleanupRows.Where(row => row.CanApprove && row.MarkForApproval).ToArray();
        if (marked.Length == 0)
        {
            CleanupStatus = GogArchiveStrings.Get("Cleanup.SelectOriginals", "Mark the original installer sets to approve.");
            return;
        }
        var preview = _cleanupPreview;
        var details = marked.Select(row => string.Join(Environment.NewLine, row.Title,
            GogArchiveStrings.CleanupPrevious + " · " + row.Previous,
            GogArchiveStrings.CleanupReplacement + " · " + row.Replacement, row.Size, row.Files, row.ReplacementFiles));
        if (!await _confirm(GogArchiveStrings.Get("Cleanup.ApprovePrompt", "Approve removal of these original installer files after verification?") +
            Environment.NewLine + string.Join(Environment.NewLine + Environment.NewLine, details)) ||
            ct.IsCancellationRequested || !ReferenceEquals(preview, _cleanupPreview))
            return;
        await RunCleanupAsync(null, marked.Select(row => new GogArchiveCleanupApproval(row.Result.Previous.GenerationId,
            row.Result.Previous.Cleanup!.Replacement, row.Result.Previous.Cleanup.JobId)).ToArray(), ct);
    }

    private async Task RunCleanupAsync(string? retry, IReadOnlyList<GogArchiveCleanupApproval>? approvals, CancellationToken ct)
    {
        if (!CanRunCleanup() || ConfirmedSelectionFor(Root) is not { } settings)
            return;
        GogArchiveCleanupRun result;
        IsPackageBusy = true;
        try { result = await _runCleanup!(settings, retry, approvals, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        finally { IsPackageBusy = false; }
        await ReadCleanupPreviewAsync(ct);
        if (!_disposed && result != GogArchiveCleanupRun.Finished)
            CleanupStatus += " · " + GogArchiveStrings.Get("Cleanup.Run." + result, result.ToString());
    }

    internal void RefreshCleanupResults(GogArchiveCleanupRun result)
    {
        if (_disposed)
            return;
        _lastCleanupRun = result;
        if (SelectedArchiveTab != 1)
            return;
        _refreshCleanupResults = true;
        RefreshCleanupCommands();
    }

    private bool CanLoadCleanup() => !_disposed && !IsTargetLocked && !string.IsNullOrWhiteSpace(Root);

    private async Task ReadCleanupPreviewAsync(CancellationToken ct)
    {
        if (!CanLoadCleanup())
            return;
        ResetCleanupPreview();
        if (ConfirmedSelectionFor(Root) is not { } settings)
        {
            CleanupStatus = Describe(new GogArchiveManifestSnapshot(GogArchiveManifestStatus.Unconfirmed));
            return;
        }
        IsPackageBusy = true;
        try
        {
            var preview = await _manifestStore.PreviewCleanupAsync(settings, ct);
            if (_disposed || ct.IsCancellationRequested || !Equals(settings, ConfirmedSelectionFor(Root)))
                return;
            _cleanupPreview = preview;
            CleanupRows = preview.Rows.OrderByDescending(row => row.IsCandidate)
                .ThenByDescending(row => row.CanCheck)
                .ThenBy(row => row.Previous.Assignment.ProductTitle, StringComparer.CurrentCulture)
                .Select(row => new CleanupRow(row)).ToArray();
            CleanupIssues = preview.Overview.Issues.Select(issue => issue.RelativePath + " · " +
                GogArchiveStrings.Get("ReceiptIssue." + issue.Problem, issue.Problem.ToString())).ToArray();
            SelectedCleanup = CleanupRows.FirstOrDefault();
            CleanupStatus = preview.Overview.Manifest.Status == GogArchiveManifestStatus.Ready
                ? CleanupSummary()
                : Describe(preview.Overview.Manifest);
            if (_lastCleanupRun is { } run && run != GogArchiveCleanupRun.Finished)
                CleanupStatus += " · " + GogArchiveStrings.Get("Cleanup.Run." + run, run.ToString());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { IsPackageBusy = false; }
    }

    private async Task CheckCleanupAsync(CancellationToken ct)
    {
        if (_cleanupPreview is not { } preview || SelectedCleanup is not { } selected ||
            ConfirmedSelectionFor(Root) is not { } settings)
            return;
        // A displayed check result is transient. A second check starts again with its metadata row.
        var row = preview.Rows.First(item => item.Previous.GenerationId == selected.Result.Previous.GenerationId);
        IsPackageBusy = true;
        var progress = new Progress<long>(bytes =>
        {
            if (!_disposed && IsPackageBusy && ReferenceEquals(preview, _cleanupPreview))
                CleanupStatus = Format("Cleanup.Progress", "Read {0} for the selected installer sets.",
                    GogInstallSpaceService.FormatByteSize(bytes));
        });
        try
        {
            var checkedRow = await _manifestStore.CheckCleanupAsync(settings, preview, row, progress, ct);
            if (_disposed || !ReferenceEquals(preview, _cleanupPreview) || !Equals(settings, ConfirmedSelectionFor(Root)))
                return;
            var updated = new CleanupRow(checkedRow);
            CleanupRows = CleanupRows.Select(item => ReferenceEquals(item, selected) ? updated : item).ToArray();
            SelectedCleanup = updated;
            CleanupStatus = CleanupSummary();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_disposed)
                CleanupStatus = GogArchiveStrings.Get("Cancelled", "Check cancelled.");
        }
        finally { IsPackageBusy = false; }
    }

    private string CleanupSummary() => Format("Cleanup.Summary", "{0} possible candidates · {1} documented",
        CleanupRows.Count(row => row.Result.IsCandidate), GogInstallSpaceService.FormatByteSize(
            CleanupRows.Where(row => row.Result.IsCandidate).Aggregate(0L,
                (sum, row) => StoreDiskSpaceHelper.SaturatingAdd(sum, row.Result.DocumentedBytes))));

    private void ResetCleanupPreview()
    {
        _cleanupPreview = null;
        CleanupRows = [];
        CleanupIssues = [];
        SelectedCleanup = null;
        CleanupStatus = string.Empty;
    }

    private void RefreshCleanupCommands()
    {
        OpenCleanupPreview.NotifyCanExecuteChanged();
        LoadCleanupPreview.NotifyCanExecuteChanged();
        CheckCleanup.NotifyCanExecuteChanged();
        ApproveCleanup.NotifyCanExecuteChanged();
        RetryCleanup.NotifyCanExecuteChanged();
        if (_refreshCleanupResults && LoadCleanupPreview.CanExecute(null))
        {
            _refreshCleanupResults = false;
            LoadCleanupPreview.Execute(null);
        }
    }

    public sealed class CleanupRow
    {
        internal CleanupRow(GogArchiveCleanupRow result) => Result = result;
        internal GogArchiveCleanupRow Result { get; }
        public string Title => Result.Previous.Assignment.ProductTitle ?? $"GOG {Result.Previous.Assignment.ProductId}";
        public string Variant => Result.Previous.Platform + " · " +
            (Result.Previous.Language ?? GogArchiveStrings.Get("OverviewUnknown", "Unknown"));
        public string Status => Result.Previous.Cleanup is { } progress
            ? progress.Block != GogArchiveCleanupBlock.None
                ? GogArchiveStrings.Get("Cleanup.Block." + progress.Block, progress.Block.ToString())
                : Format("Cleanup.Result", "{0} confirmed removed · {1} logical bytes · {2} pending",
                    progress.Steps.Count(step => step.State == GogArchiveCleanupStepState.Removed),
                    GogInstallSpaceService.FormatByteSize(progress.Steps.Where(step => step.State == GogArchiveCleanupStepState.Removed)
                        .Aggregate(0L, (sum, step) => StoreDiskSpaceHelper.SaturatingAdd(sum, Result.Previous.Files[step.Index].Size))),
                    Result.Previous.Files.Length - progress.Steps.Count(step => step.State != GogArchiveCleanupStepState.Pending))
            : GogArchiveStrings.Get("Cleanup.Status." + Result.Status, Result.Status.ToString());
        public string Reason => Result.Reason == GogArchiveCleanupReason.None ? string.Empty :
            GogArchiveStrings.Get("Cleanup.Reason." + Result.Reason, Result.Reason.ToString());
        public string Origin => GogArchiveStrings.Get("Cleanup.Origin." + Result.Previous.Origin, Result.Previous.Origin.ToString());
        public string Previous => DescribeGeneration(Result.Previous);
        public string Replacement => Result.Replacement == null ? string.Empty : DescribeGeneration(Result.Replacement);
        public bool HasReplacement => Result.Replacement != null;
        public bool MarkForApproval { get; set; }
        public bool CanApprove => Result.Reason == GogArchiveCleanupReason.AdoptedConsentRequired &&
            Result.Previous.Origin == GogArchiveReceiptOrigin.Adopted &&
            Result.Previous.Cleanup is { OriginalApproved: false } progress && progress.Replacement == Result.Replacement?.GenerationId;
        public bool CanRetry => Result.Reason == GogArchiveCleanupReason.None &&
            (Result.Previous.Cleanup is not { } progress || progress.Block != GogArchiveCleanupBlock.None ||
                progress.Steps.Length < Result.Previous.Files.Length ||
                progress.Steps.Any(step => step.State is not (GogArchiveCleanupStepState.Removed or GogArchiveCleanupStepState.Uncertain)));
        public string Size => Format("Cleanup.Size", "{0} documented", GogInstallSpaceService.FormatByteSize(Result.DocumentedBytes));
        public string Checked => Result.CheckedBytes == 0 ? string.Empty :
            Format("Cleanup.Checked", "{0} read for verification", GogInstallSpaceService.FormatByteSize(Result.CheckedBytes));
        public string Files => ListFiles(Result.Previous, showProgress: true);
        public string ReplacementFiles => Result.Replacement == null ? string.Empty : ListFiles(Result.Replacement);

        private static string DescribeGeneration(GogArchivePackageReceipt receipt) => string.Join(" · ",
            new[] { receipt.VersionLabel, receipt.GenerationId[..12], receipt.SourceDirectory }
                .Where(value => !string.IsNullOrEmpty(value)));

        private static string ListFiles(GogArchivePackageReceipt receipt, bool showProgress = false) => string.Join(Environment.NewLine,
            receipt.Files.Select((file, index) =>
            {
                var name = $"{file.RelativePath} · {GogInstallSpaceService.FormatByteSize(file.Size)}";
                if (!showProgress || receipt.Cleanup == null)
                    return name;
                var step = receipt.Cleanup.Steps.FirstOrDefault(step => step.Index == index);
                var state = step?.State ?? GogArchiveCleanupStepState.Pending;
                var reason = step?.Failure is { } failure and not GogArchiveCleanupFailure.None
                    ? " · " + GogArchiveStrings.Get("Cleanup.Failure." + failure, failure.ToString()) : string.Empty;
                return name + " · " + GogArchiveStrings.Get("Cleanup.Step." + state, state.ToString()) + reason;
            }));
    }
}
