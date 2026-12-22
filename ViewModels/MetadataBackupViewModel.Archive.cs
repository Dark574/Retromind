using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class MetadataBackupViewModel
{
    private readonly Func<DownloadSettings?>? _currentArchiveSelection;
    private PreparedArchiveRestore? _archiveReview;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArchiveReview))]
    private string _archiveReviewText = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<ArchiveRestoreRow> _archiveRows = [];

    public string ArchivePreviewText => T("MetadataBackup.Archive.Preview", "Preview GOG archive restore");
    public string ApplyArchiveText => ArchiveRows.Any(row => row.Entry.ReceiptToConfirm != null && row.CanSelect)
        ? T("MetadataBackup.Archive.ApplyOrConfirm", "Restore or confirm selected metadata")
        : T("MetadataBackup.Archive.Apply", "Restore selected archive metadata");
    public string SelectMissingText => T("MetadataBackup.Archive.SelectMissing", "Select missing metadata");
    public string CancelArchiveText => T("Button.Cancel", "Cancel");
    public bool HasArchiveReview => ArchiveReviewText.Length > 0;
    public bool HasArchiveRows => ArchiveRows.Count > 0;
    public bool HasSelectableArchiveEntries => ArchiveRows.Any(row => row.CanSelect);
    public bool HasOrdinaryArchiveEntries => ArchiveRows.Any(CanSelectMissing);
    public bool CanRestoreArchiveInSession => _currentArchiveSelection != null;
    public string SelectedArchiveStatus => SelectedBackup is { IsValid: true } selected
        ? DescribeArchive(selected.Backup.Archive) : string.Empty;
    public string LastArchiveBackup
    {
        get
        {
            var identity = _currentArchiveSelection?.Invoke()?.GogArchiveIdentity?.Split(':');
            var id = identity is { Length: 3 } ? identity[1] : null;
            var complete = Backups.Select(row => row.Backup.Archive)
                .Where(summary => summary.Status == MetadataArchiveBackupStatus.Complete && (id == null || summary.ArchiveId == id))
                .OrderByDescending(summary => summary.CapturedUtc).FirstOrDefault();
            return complete?.CapturedUtc is { } time
                ? F("LastComplete", "Latest complete GOG archive backup from {0:g} · {1}", time.ToLocalTime(), complete.ArchiveId)
                : T("MetadataBackup.Archive.NoComplete", "No complete GOG archive backup is available.");
        }
    }

    public IAsyncRelayCommand PreviewArchiveCommand { get; }
    public IAsyncRelayCommand ApplyArchiveCommand { get; }
    public IRelayCommand SelectMissingArchiveEntriesCommand { get; }
    public IRelayCommand CancelArchiveCommand { get; }

    partial void OnSelectedBackupChanged(MetadataBackupRow? value)
    {
        ClearArchiveReview();
        ClearCombinedReview();
        UpdateAreas();
        if (!IsBusy) StatusText = string.Empty;
    }
    partial void OnArchiveRowsChanged(IReadOnlyList<ArchiveRestoreRow> value)
    {
        OnPropertyChanged(nameof(HasArchiveRows));
        OnPropertyChanged(nameof(HasSelectableArchiveEntries));
        OnPropertyChanged(nameof(HasOrdinaryArchiveEntries));
        OnPropertyChanged(nameof(ApplyArchiveText));
    }

    private bool CanPreviewArchive() => !IsBusy && CanRestoreArchiveInSession && SelectedBackup is { IsValid: true } selected &&
        selected.Backup.Archive is { ArchiveId: not null, CapturedUtc: not null };

    private bool CanSelectArchiveEntries() => !IsBusy && _archiveReview != null &&
        ArchiveRows.Any(CanSelectMissing);
    private bool CanApplyArchive() => !IsBusy && _archiveReview != null && ArchiveRows.Any(row => row.Chosen);

    private static bool CanSelectMissing(ArchiveRestoreRow row) => row.CanSelect && row.Entry.CanSelect &&
        row.Entry.Key is not (GogArchiveEmergencyReview.EntryKey or GogArchiveManifestStore.RestoreVolumeMarkerKey);

    private void SelectMissingArchiveEntries()
    {
        foreach (var row in ArchiveRows.Where(CanSelectMissing))
            row.Chosen = true;
    }

    private void CancelArchive()
    {
        PreviewArchiveCommand.Cancel();
        ApplyArchiveCommand.Cancel();
        PreviewCombinedCommand.Cancel();
        CreateBackupCommand.Cancel();
    }

    private void ClearArchiveReview()
    {
        _archiveReview = null;
        ArchiveRows = [];
        ArchiveReviewText = string.Empty;
        SelectMissingArchiveEntriesCommand.NotifyCanExecuteChanged();
        ApplyArchiveCommand.NotifyCanExecuteChanged();
    }

    private async Task PreviewArchiveAsync(CancellationToken ct)
    {
        if (!CanPreviewArchive() || SelectedBackup is not { } selected)
            return;
        await RunBusyAsync(async () =>
        {
            ClearArchiveReview();
            try
            {
                if (_currentArchiveSelection?.Invoke() is not { } selection ||
                    await _backupService.PreviewArchiveRestoreAsync(selected.Backup.FilePath, selection, ct) is not { } reviewed)
                {
                    ArchiveReviewText = T("MetadataBackup.Archive.NoPreview", "The archive backup or a confirmed destination is unavailable.");
                    return;
                }
                if (!ReferenceEquals(selected, SelectedBackup))
                    return;
                _archiveReview = reviewed;
                ArchiveRows = reviewed.Plan.Entries.Select(row => new ArchiveRestoreRow(row,
                    ApplyArchiveCommand.NotifyCanExecuteChanged)).ToArray();
                var target = reviewed.Plan.TargetStatus;
                var summary = reviewed.Plan.Backup.Info;
                ArchiveReviewText = F("ReviewSummary", "{0:g} · archive {1} · {2} assignments · {3} package receipts · {4} historical files",
                    summary.CapturedUtc?.ToLocalTime(), summary.ArchiveId, summary.Assignments, summary.PackageReceipts,
                    summary.HistoricalFiles) + Environment.NewLine +
                    T("GogArchive.Manifest." + target, target.ToString());
                if (summary.Skipped > 0)
                    ArchiveReviewText += " · " + F("SkippedSource", "{0} entries could not be backed up", summary.Skipped);
                if (reviewed.Plan.Emergency is { } emergency)
                    ArchiveReviewText += Environment.NewLine + T("MetadataBackup.Archive.Emergency." + emergency.State, emergency.State.ToString());
                else if (ArchiveRows.FirstOrDefault(row => row.Entry.Key == GogArchiveManifestStore.RestoreVolumeMarkerKey) is { } marker)
                    ArchiveReviewText += Environment.NewLine + (marker.CanSelect
                        ? F("VolumeMarker.Ready", "The volume marker is missing. The archive at {0} matches the backup.", reviewed.Plan.Root)
                        : T("MetadataBackup.Archive.VolumeMarker.Retention",
                            "To restore the volume marker, save “Keep all installer versions” in Download settings first."));
                else if (ArchiveRows.Count > 0)
                    ArchiveReviewText += Environment.NewLine + T("MetadataBackup.Archive.ReviewNotice",
                        "Select entries to add. The backup may contain assignments that were deliberately removed later. Restored receipts retain their original verification date.");
                if (ArchiveRows.Any(row => row.Entry.ReceiptToConfirm != null))
                    ArchiveReviewText += Environment.NewLine + T("MetadataBackup.Archive.ConfirmNotice",
                        "Select a matching package receipt to confirm that it was written to disk.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ArchiveReviewText = T("MetadataBackup.Archive.PreviewCancelled", "The archive restore preview was cancelled.");
            }
        });
    }

    private async Task ApplyArchiveAsync(CancellationToken ct)
    {
        if (!CanApplyArchive() || _archiveReview is not { } reviewed)
            return;
        var choices = ArchiveRows.Where(row => row.Chosen).Select(row => row.Entry.Key).ToArray();
        var emergency = choices.Contains(GogArchiveEmergencyReview.EntryKey, StringComparer.Ordinal);
        var confirmations = ArchiveRows.Count(row => row.Chosen && row.Entry.ReceiptToConfirm != null);
        await RunBusyAsync(async () =>
        {
            var prompt = emergency
                ? T("MetadataBackup.Archive.Emergency.Confirm", "Replace the damaged manifest with the entire archived assignment list? The damaged original will be kept. Assignments removed since the backup may return.")
                : choices.Contains(GogArchiveManifestStore.RestoreVolumeMarkerKey, StringComparer.Ordinal)
                ? F("VolumeMarker.Confirm", "Restore the missing GOG archive volume marker at {0}?", reviewed.Plan.Root)
                : confirmations == 0 ? F("Confirm", "Restore the {0} selected GOG archive metadata entries?", choices.Length)
                : confirmations == choices.Length ? F("ConfirmDurability", "Confirm that {0} matching package receipts are written to disk?", confirmations)
                : F("ConfirmMixed", "Restore {0} missing entries and confirm {1} matching package receipts?", choices.Length - confirmations, confirmations);
            if (confirmations != choices.Length)
                prompt += Environment.NewLine + Environment.NewLine + (emergency
                ? T("GogArchive.Recovery.RevokeAll", "Existing automatic removal approvals will be invalidated.")
                : choices.Contains(GogArchiveManifestStore.RestoreVolumeMarkerKey, StringComparer.Ordinal)
                ? T("GogArchive.Recovery.KeepVersions", "The archive keeps all installer versions after restoring the marker.")
                : T("GogArchive.Recovery.RevokeAffected", "Automatic removal approvals for affected installers will be invalidated."));
            prompt += Environment.NewLine + T("GogArchive.Recovery.KeepFiles", "Installer files stay in place.");
            if (!await ConfirmAsync(prompt) ||
                ct.IsCancellationRequested || !ReferenceEquals(_archiveReview, reviewed))
                return;
            if (_currentArchiveSelection?.Invoke() is not { } selection)
                return;
            var result = await _backupService.RestoreArchiveMetadataAsync(reviewed, selection, choices, ct);
            var restored = result.Entries.Count(row => row.Outcome == GogArchiveRestoreOutcome.Restored);
            var confirmed = result.Entries.Count(row => row.Outcome == GogArchiveRestoreOutcome.Confirmed);
            var uncertain = result.Entries.Count(row => row.Outcome is GogArchiveRestoreOutcome.Failed or GogArchiveRestoreOutcome.Uncertain);
            var skipped = choices.Length - restored - confirmed - uncertain;
            ArchiveReviewText = T("MetadataBackup.Archive.Result." + result.Status, result.Status.ToString()) + " · " +
                (confirmations == 0 ? F("ResultSummary", "{0} restored · {1} failed or uncertain · {2} skipped or cancelled",
                    restored, uncertain, skipped) : F("ResultSummaryWithConfirmation",
                    "{0} restored · {1} confirmed · {2} failed or uncertain · {3} skipped or cancelled", restored, confirmed, uncertain, skipped));
            if (result.StorageFailure is { } storageFailure)
                ArchiveReviewText += Environment.NewLine + GogArchiveVolume.Message(storageFailure);
            if (result.QuarantinePath is { } quarantine)
                ArchiveReviewText += Environment.NewLine + F("Emergency.Quarantine", "Damaged original kept in {0}", quarantine);
            var outcomes = result.Entries.ToDictionary(row => row.Key, row => row.Outcome, StringComparer.Ordinal);
            ArchiveRows = ArchiveRows.Select(row => new ArchiveRestoreRow(row.Entry, ApplyArchiveCommand.NotifyCanExecuteChanged,
                selectable: false, outcome: outcomes.TryGetValue(row.Entry.Key, out var found) ? found : null)).ToArray();
            _archiveReview = null;
        });
    }

    private static string DescribeArchive(MetadataArchiveBackupInfo info)
    {
        var description = T("MetadataBackup.Archive.Status." + info.Status, info.Status.ToString());
        return info.CapturedUtc is { } time ? description + " · " +
            F("Recorded", "{0:g} · {1} assignments · {2} package receipts", time.ToLocalTime(), info.Assignments, info.PackageReceipts) : description;
    }

    private static string F(string key, string fallback, params object?[] values) =>
        string.Format(CultureInfo.CurrentCulture, T("MetadataBackup.Archive." + key, fallback), values);

    public sealed class ArchiveRestoreRow : ObservableObject
    {
        private readonly Action _selectionChanged;
        private bool _chosen;

        internal ArchiveRestoreRow(GogArchiveRestoreEntry entry, Action selectionChanged,
            bool selectable = true, GogArchiveRestoreOutcome? outcome = null, bool chosen = false)
        {
            Entry = entry;
            _selectionChanged = selectionChanged;
            Label = entry.Key == GogArchiveEmergencyReview.EntryKey
                ? T("MetadataBackup.Archive.Emergency.Entry", "Replace damaged archive manifest from this backup")
                : entry.Key == GogArchiveManifestStore.RestoreVolumeMarkerKey
                ? T("MetadataBackup.Archive.VolumeMarker.Entry", "Restore missing archive volume marker")
                : entry.Assignment is { } assignment
                ? F("Assignment", "{0} · folder assignment to {1}", assignment.ProductTitle ?? $"GOG {assignment.ProductId}", entry.Path)
                : entry.IgnoredImport != null
                ? F("IgnoredImport", "Ignored import · {0}", entry.Path)
                : entry.Path;
            Status = outcome is { } result ? T("MetadataBackup.Archive.Outcome." + result, result.ToString())
                : entry.ReceiptToConfirm != null ? T("MetadataBackup.Archive.Entry.ConfirmReceipt", "Matching receipt · confirm on disk")
                : T("MetadataBackup.Archive.Entry." + entry.State, entry.State.ToString());
            CanSelect = selectable && (entry.CanSelect || entry.ReceiptToConfirm != null);
            _chosen = CanSelect && chosen;
        }

        internal GogArchiveRestoreEntry Entry { get; }
        public string Label { get; }
        public string Status { get; }
        public bool CanSelect { get; }
        public bool Chosen
        {
            get => _chosen;
            set { if (CanSelect && SetProperty(ref _chosen, value)) _selectionChanged(); }
        }
    }
}
