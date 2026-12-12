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
    private IReadOnlyList<CleanupRow> _allCleanupRows = [];
    private IReadOnlyList<CleanupRow> _cleanupRows = [];
    private bool _showProtectedCleanup;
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
    public IAsyncRelayCommand RemoveReviewedInstaller { get; private set; } = null!;
    public IReadOnlyList<CleanupRow> CleanupRows { get => _cleanupRows; private set => SetProperty(ref _cleanupRows, value); }
    public IReadOnlyList<string> OriginalCleanupStates => _cleanupPreview?.Originals.Select(s =>
        string.Join(" · ", new[] { s.Title, s.File, GogArchiveStrings.Get("Original.Cleanup." + s.State, s.State),
            s.Reason == null ? null : GogArchiveStrings.Get(s.Reason, s.Reason) }.Where(t => !string.IsNullOrEmpty(t)))).ToArray() ?? [];
    public bool HasOriginalCleanupStates => _cleanupPreview?.Originals.Count > 0;
    public IReadOnlyList<string> CleanupIssues { get => _cleanupIssues; private set => SetProperty(ref _cleanupIssues, value); }
    public string CleanupStatus { get => _cleanupStatus; private set => SetProperty(ref _cleanupStatus, value); }
    public bool ShowProtectedCleanup
    {
        get => _showProtectedCleanup;
        set
        {
            if (SetProperty(ref _showProtectedCleanup, value))
                FilterCleanupRows();
        }
    }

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
                RemoveReviewedInstaller.NotifyCanExecuteChanged();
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
        LoadCleanupPreview.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(IAsyncRelayCommand.IsRunning) && !LoadCleanupPreview.IsRunning)
                TryRefreshCleanupPreview();
        };
        CheckCleanup = new AsyncRelayCommand(CheckCleanupAsync,
            () => CanLoadCleanup() && ConfirmedSelectionFor(Root) != null && SelectedCleanup?.Result?.CanCheck == true);
        ApproveCleanup = new AsyncRelayCommand(ApproveCleanupAsync,
            () => CanRunCleanup() && CleanupRows.Any(row => row.CanApprove));
        RetryCleanup = new AsyncRelayCommand(ct => RunCleanupAsync(SelectedCleanup?.Result?.Previous.GenerationId, null, ct),
            () => CanRunCleanup() && SelectedCleanup?.CanRetry == true);
        RemoveReviewedInstaller = new AsyncRelayCommand(RemoveReviewedInstallerAsync,
            () => CanLoadCleanup() && ConfirmedSelectionFor(Root) != null && SelectedCleanup?.Manual != null);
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
        await RunCleanupAsync(null, marked.Select(row => row.Result!.Previous)
            .Select(receipt => new GogArchiveCleanupApproval(receipt.GenerationId,
                receipt.Cleanup!.Replacement, receipt.Cleanup.JobId)).ToArray(), ct);
    }

    private async Task RemoveReviewedInstallerAsync(CancellationToken ct)
    {
        if (!CanLoadCleanup() || _cleanupPreview is not { } preview || SelectedCleanup is not { Manual: { } candidate } row ||
            ConfirmedSelectionFor(Root) is not { } settings)
            return;

        var root = Root;
        IsPackageBusy = true;
        GogArchiveManualCleanupResult result;
        try
        {
            var prompt = GogArchiveStrings.Get("Cleanup.ManualConfirm",
                "Remove only the files listed below once the replacement has been fully verified?");
            if (candidate.Previous == null)
                prompt += Environment.NewLine + row.Origin;
            prompt += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, row.Title,
                row.Previous, row.Size, candidate.Installer.Directory, row.Files, string.Empty,
                GogArchiveStrings.CleanupReplacement + " · " + row.Replacement, row.ReplacementVariant, row.ReplacementFiles);
            if (!await _confirm(prompt) || ct.IsCancellationRequested || !Current() || !ReferenceEquals(preview, _cleanupPreview))
                return;
            result = await _manifestStore.RemoveReviewedInstallerAsync(settings, preview, candidate, Current, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        finally { IsPackageBusy = false; }

        if (!Current())
            return;
        await ReadCleanupPreviewAsync(CancellationToken.None);
        if (!Current())
            return;
        CleanupStatus += Environment.NewLine + Format("Cleanup.ManualRemoved", "{0} files confirmed removed.", result.Removed.Count);
        if (result.Removed.Count > 0)
            CleanupStatus += Environment.NewLine + string.Join(Environment.NewLine, result.Removed.Select(System.IO.Path.GetFileName));
        if (result.Status != GogArchiveCleanupRun.Finished)
            CleanupStatus += Environment.NewLine + GogArchiveStrings.Get("Cleanup.Run." + result.Status, result.Status.ToString());
        return;

        bool Current() => !_disposed && root == Root && Equals(settings, ConfirmedSelectionFor(root));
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
        RequestCleanupPreviewRefresh();
    }

    private void RequestCleanupPreviewRefresh()
    {
        if (!IsCleanupPage)
            return;
        _refreshCleanupResults = true;
        TryRefreshCleanupPreview();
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
            var preview = await _manifestStore.PreviewReviewedCleanupAsync(settings, ct);
            if (_disposed || _refreshCleanupResults || ct.IsCancellationRequested || !Equals(settings, ConfirmedSelectionFor(Root)))
                return;
            _cleanupPreview = preview;
            OnPropertyChanged(nameof(OriginalCleanupStates));
            OnPropertyChanged(nameof(HasOriginalCleanupStates));
            var reviewed = preview.ManualRows.Select(row => row.Previous?.GenerationId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            _allCleanupRows = preview.Rows.Where(row => !reviewed.Contains(row.Previous.GenerationId))
                .Select(row => new CleanupRow(row)).Concat(preview.ManualRows.Select(row => new CleanupRow(row)))
                .OrderByDescending(row => row.IsCandidate).ThenBy(row => row.Title, StringComparer.CurrentCulture).ToArray();
            CleanupIssues = preview.Overview.Issues.Select(issue => issue.RelativePath + " · " +
                GogArchiveStrings.Get("ReceiptIssue." + issue.Problem, issue.Problem.ToString())).ToArray();
            FilterCleanupRows();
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
        if (_cleanupPreview is not { } preview || SelectedCleanup is not { Result: { } selectedResult } selected ||
            ConfirmedSelectionFor(Root) is not { } settings)
            return;
        // A displayed check result is transient. A second check starts again with its metadata row.
        var row = preview.Rows.First(item => item.Previous.GenerationId == selectedResult.Previous.GenerationId);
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
            _allCleanupRows = _allCleanupRows.Select(item => ReferenceEquals(item, selected) ? updated : item).ToArray();
            FilterCleanupRows(updated);
            CleanupStatus = CleanupSummary();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_disposed)
                CleanupStatus = GogArchiveStrings.Get("Cancelled", "Check cancelled.");
        }
        finally { IsPackageBusy = false; }
    }

    private string CleanupSummary() => Format("Cleanup.Summary", "{0} possible candidates · {1} potentially reclaimable",
        _allCleanupRows.Count(row => row.IsCandidate), GogInstallSpaceService.FormatByteSize(
            _allCleanupRows.Where(row => row.IsCandidate).Aggregate(0L,
                (sum, row) => StoreDiskSpaceHelper.SaturatingAdd(sum, row.Bytes))));

    private void FilterCleanupRows(CleanupRow? preferred = null)
    {
        preferred ??= SelectedCleanup;
        CleanupRows = _allCleanupRows.Where(row => ShowProtectedCleanup || row.IsCandidate).ToArray();
        SelectedCleanup = preferred != null && CleanupRows.Contains(preferred) ? preferred : CleanupRows.FirstOrDefault();
        ApproveCleanup.NotifyCanExecuteChanged();
    }

    private void ResetCleanupPreview()
    {
        _cleanupPreview = null;
        OnPropertyChanged(nameof(OriginalCleanupStates));
        OnPropertyChanged(nameof(HasOriginalCleanupStates));
        _allCleanupRows = [];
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
        RemoveReviewedInstaller.NotifyCanExecuteChanged();
        TryRefreshCleanupPreview();
    }

    private void TryRefreshCleanupPreview()
    {
        if (!_refreshCleanupResults || !LoadCleanupPreview.CanExecute(null))
            return;
        _refreshCleanupResults = false;
        if (IsCleanupPage)
            LoadCleanupPreview.Execute(null);
    }

    public sealed class CleanupRow
    {
        internal CleanupRow(GogArchiveCleanupRow result) => Result = result;
        internal CleanupRow(GogArchiveManualCleanupRow manual) => Manual = manual;
        internal GogArchiveCleanupRow? Result { get; }
        internal GogArchiveManualCleanupRow? Manual { get; }
        private GogArchiveAssignment Assignment => Manual?.Assignment ?? Result!.Previous.Assignment;
        private GogArchivePackageReceipt? ReplacementReceipt => Manual?.Replacement ?? Result?.Replacement;
        public string Title => Assignment.ProductTitle ?? $"GOG {Assignment.ProductId}";
        public string Variant => Manual is { } manual ? manual.Replacement.Platform.ToString() : Result!.Previous.Platform + " · " +
            (Result.Previous.Language ?? GogArchiveStrings.Get("OverviewUnknown", "Unknown"));
        public string Status => Manual != null ? GogArchiveStrings.Get("Cleanup.ManualCandidate", "Review for manual removal") :
            Result!.Previous.Cleanup is { } progress
            ? progress.Block != GogArchiveCleanupBlock.None
                ? GogArchiveStrings.Get("Cleanup.Block." + progress.Block, progress.Block.ToString())
                : Format("Cleanup.Result", "{0} confirmed removed · {1} logical bytes · {2} pending",
                    progress.Steps.Count(step => step.State == GogArchiveCleanupStepState.Removed),
                    GogInstallSpaceService.FormatByteSize(progress.Steps.Where(step => step.State == GogArchiveCleanupStepState.Removed)
                        .Aggregate(0L, (sum, step) => StoreDiskSpaceHelper.SaturatingAdd(sum, Result.Previous.Files[step.Index].Size))),
                    Result.Previous.Files.Length - progress.Steps.Count(step => step.State != GogArchiveCleanupStepState.Pending))
            : GogArchiveStrings.Get("Cleanup.Status." + Result.Status, Result.Status.ToString());
        public string Reason => Result is { Reason: not GogArchiveCleanupReason.None } result
            ? GogArchiveStrings.Get("Cleanup.Reason." + result.Reason, result.Reason.ToString()) : string.Empty;
        public string Origin => Manual is { Previous: null }
            ? GogArchiveStrings.Get("Cleanup.ManualNoProof", "There is no sufficient GOG evidence for this installer.")
            : GogArchiveStrings.Get("Cleanup.Origin." + (Manual?.Previous ?? Result!.Previous).Origin,
                (Manual?.Previous ?? Result!.Previous).Origin.ToString());
        public string Previous => DescribeVersion(Manual?.Version ?? Result?.Previous.VersionLabel);
        public string Replacement => ReplacementReceipt is { } receipt ? DescribeVersion(receipt.VersionLabel) : string.Empty;
        public string ReplacementVariant => ReplacementReceipt is { } receipt
            ? string.Join(" · ", receipt.Platform,
                receipt.Language ?? GogArchiveStrings.Get("OverviewUnknown", "Unknown")) : string.Empty;
        public bool HasReplacement => ReplacementReceipt != null;
        public bool CanManualRemove => Manual != null;
        internal bool IsCandidate => CanManualRemove || Result?.IsCandidate == true || CanApprove ||
            Result?.Previous.Cleanup != null && CanRetry;
        public bool MarkForApproval { get; set; }
        public bool CanApprove => Result is { Reason: GogArchiveCleanupReason.AdoptedConsentRequired } &&
            Result.Previous.Origin == GogArchiveReceiptOrigin.Adopted &&
            Result.Previous.Cleanup is { OriginalApproved: false, OriginalRevision: null } progress && progress.Replacement == Result.Replacement?.GenerationId;
        public bool CanRetry => Result is { Reason: GogArchiveCleanupReason.None } &&
            (Result.Previous.Cleanup is not { } progress || progress.Block != GogArchiveCleanupBlock.None ||
                progress.Steps.Length < Result.Previous.Files.Length ||
                progress.Steps.Any(step => step.State is not (GogArchiveCleanupStepState.Removed or GogArchiveCleanupStepState.Uncertain)));
        internal long Bytes => Manual?.Bytes ?? Result!.DocumentedBytes;
        public string Size => IsCandidate
            ? Format("Cleanup.Reclaimable", "Potentially reclaimable space · {0}", GogInstallSpaceService.FormatByteSize(Bytes))
            : Format("Cleanup.Size", "{0} documented", GogInstallSpaceService.FormatByteSize(Bytes));
        public string Checked => Result is { CheckedBytes: > 0 } result
            ? Format("Cleanup.Checked", "{0} read for verification", GogInstallSpaceService.FormatByteSize(result.CheckedBytes)) : string.Empty;
        public string Files => Manual is { } manual
            ? string.Join(Environment.NewLine, manual.Files.Select(file => $"{file.Name} · {GogInstallSpaceService.FormatByteSize(file.Stamp.Size)}"))
            : ListFiles(Result!.Previous, showProgress: true);
        public string ReplacementFiles => ReplacementReceipt is { } receipt ? ListFiles(receipt) : string.Empty;
        public string ReplacementSize => ReplacementReceipt is { } receipt
            ? GogInstallSpaceService.FormatByteSize(receipt.Files.Aggregate(0L,
                (sum, file) => StoreDiskSpaceHelper.SaturatingAdd(sum, file.Size))) : string.Empty;

        private static string DescribeVersion(string? version) => string.IsNullOrWhiteSpace(version)
            ? GogArchiveStrings.Get("OverviewUnknownVersion", "Not specified") : version;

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
