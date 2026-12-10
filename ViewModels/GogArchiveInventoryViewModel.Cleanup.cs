using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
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

    public IAsyncRelayCommand OpenCleanupPreview { get; private set; } = null!;
    public IAsyncRelayCommand LoadCleanupPreview { get; private set; } = null!;
    public IAsyncRelayCommand CheckCleanup { get; private set; } = null!;
    public IReadOnlyList<CleanupRow> CleanupRows { get => _cleanupRows; private set => SetProperty(ref _cleanupRows, value); }
    public IReadOnlyList<string> CleanupIssues { get => _cleanupIssues; private set => SetProperty(ref _cleanupIssues, value); }
    public string CleanupStatus { get => _cleanupStatus; private set => SetProperty(ref _cleanupStatus, value); }
    public int SelectedArchiveTab { get => _selectedArchiveTab; set => SetProperty(ref _selectedArchiveTab, value); }
    public CleanupRow? SelectedCleanup
    {
        get => _selectedCleanup;
        set
        {
            if (SetProperty(ref _selectedCleanup, value))
                CheckCleanup.NotifyCanExecuteChanged();
        }
    }

    private void ConfigureCleanup()
    {
        OpenCleanupPreview = new AsyncRelayCommand(async ct =>
        {
            SelectedArchiveTab = 1;
            await ReadCleanupPreviewAsync(ct);
        }, CanLoadCleanup);
        LoadCleanupPreview = new AsyncRelayCommand(ReadCleanupPreviewAsync, CanLoadCleanup);
        CheckCleanup = new AsyncRelayCommand(CheckCleanupAsync,
            () => CanLoadCleanup() && ConfirmedSelectionFor(Root) != null && SelectedCleanup?.Result.CanCheck == true);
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
    }

    public sealed class CleanupRow
    {
        internal CleanupRow(GogArchiveCleanupRow result) => Result = result;
        internal GogArchiveCleanupRow Result { get; }
        public string Title => Result.Previous.Assignment.ProductTitle ?? $"GOG {Result.Previous.Assignment.ProductId}";
        public string Variant => Result.Previous.Platform + " · " +
            (Result.Previous.Language ?? GogArchiveStrings.Get("OverviewUnknown", "Unknown"));
        public string Status => GogArchiveStrings.Get("Cleanup.Status." + Result.Status, Result.Status.ToString());
        public string Reason => Result.Reason == GogArchiveCleanupReason.None ? string.Empty :
            GogArchiveStrings.Get("Cleanup.Reason." + Result.Reason, Result.Reason.ToString());
        public string Origin => GogArchiveStrings.Get("Cleanup.Origin." + Result.Previous.Origin, Result.Previous.Origin.ToString());
        public string Previous => DescribeGeneration(Result.Previous);
        public string Replacement => Result.Replacement == null ? string.Empty : DescribeGeneration(Result.Replacement);
        public bool HasReplacement => Result.Replacement != null;
        public string Size => Format("Cleanup.Size", "{0} documented", GogInstallSpaceService.FormatByteSize(Result.DocumentedBytes));
        public string Checked => Result.CheckedBytes == 0 ? string.Empty :
            Format("Cleanup.Checked", "{0} read for verification", GogInstallSpaceService.FormatByteSize(Result.CheckedBytes));
        public string Files => ListFiles(Result.Previous);
        public string ReplacementFiles => Result.Replacement == null ? string.Empty : ListFiles(Result.Replacement);

        private static string DescribeGeneration(GogArchivePackageReceipt receipt) => string.Join(" · ",
            new[] { receipt.VersionLabel, receipt.GenerationId[..12], receipt.SourceDirectory }
                .Where(value => !string.IsNullOrEmpty(value)));

        private static string ListFiles(GogArchivePackageReceipt receipt) => string.Join(Environment.NewLine,
            receipt.Files.Select(file => $"{file.RelativePath} · {GogInstallSpaceService.FormatByteSize(file.Size)}"));
    }
}
