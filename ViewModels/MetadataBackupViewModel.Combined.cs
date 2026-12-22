using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Services;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class MetadataBackupViewModel
{
    private MetadataRestoreReview? _combinedReview;
    internal Func<MetadataRestoreReview, IReadOnlyCollection<string>, Task>? CombinedRestore { get; set; }
    internal MetadataRestoreAreas DefaultRestoreAreas { get; set; } = MetadataRestoreAreas.Library;
    public bool IsCombinedMode => CombinedRestore != null;
    public bool IsLegacyMode => !IsCombinedMode && !IsArchiveOnly;
    public bool HasCombinedPreview => _combinedReview != null;
    public string CombinedPreviewText => T("MetadataBackup.Preview", "Preview …");
    public string AllAreasText => T("MetadataBackup.AllAreas", "All available areas");
    public string DetailsText => T("MetadataBackup.Details", "Details");
    public string StatusHeader => T("MetadataBackup.Status", "Status / areas");
    public IAsyncRelayCommand PreviewCombinedCommand { get; }
    public IRelayCommand SelectAllAreasCommand { get; }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasAreaOptions))] private IReadOnlyList<RestoreAreaOption> _areas = [];
    public bool HasAreaOptions => Areas.Count > 0;
    [ObservableProperty] private string _combinedSummary = string.Empty;
    [ObservableProperty] private IReadOnlyList<ProviderReviewRow> _providerRows = [];
    public bool HasProviderRows => ProviderRows.Count > 0;
    partial void OnProviderRowsChanged(IReadOnlyList<ProviderReviewRow> value) => OnPropertyChanged(nameof(HasProviderRows));

    private bool CanRestoreCombined => _combinedReview is { IsReady: true } reviewed &&
        (reviewed.Gog == null || reviewed.Gog.Plan.TargetStatus is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing ||
            ArchiveRows.Any(row => row.Chosen)) &&
        ((reviewed.Areas & (MetadataRestoreAreas.Library | MetadataRestoreAreas.Settings)) != 0 ||
            reviewed.Itch?.Review.CanApply == true || reviewed.Local?.Review.CanApply == true || ArchiveRows.Any(row => row.Chosen));

    private MetadataRestoreAreas SelectedAreas => Areas.Where(option => option.Chosen).Aggregate(MetadataRestoreAreas.None, (areas, option) => areas | option.Area);

    internal static string DescribeBackup(MetadataBackupInfo backup)
    {
        if (!backup.IsValid) return T("MetadataBackup.Reason.Invalid", "Invalid backup");
        var historical = new[] { backup.Archive, backup.ItchArchive, backup.LocalArchive }
            .Any(info => info.Status == MetadataArchiveBackupStatus.Legacy);
        var status = backup.IsComplete ? T("MetadataBackup.Complete", "Complete") : historical ?
            T("MetadataBackup.OlderFormat", "Older format") : T("MetadataBackup.Partial", "Partial");
        var areas = new List<string> { T("MetadataBackup.Area.Library", "Library"), T("MetadataBackup.Area.Settings", "Settings") };
        foreach (var (provider, info) in new[] { ("GOG", backup.Archive), ("itch.io", backup.ItchArchive), (T("MetadataBackup.Area.Local", "Local"), backup.LocalArchive) })
            if (info.CapturedUtc != null) areas.Add(provider);
        return status + " · " + string.Join(" · ", areas);
    }

    private void UpdateAreas()
    {
        if (!IsCombinedMode || SelectedBackup is not { IsValid: true } row)
        {
            Areas = [];
            return;
        }
        var backup = row.Backup;
        var current = _currentArchiveSelection?.Invoke();
        Areas = [
            new(MetadataRestoreAreas.Library, T("MetadataBackup.Area.Library", "Library"), true, "", AreaChanged, DefaultRestoreAreas.HasFlag(MetadataRestoreAreas.Library)),
            new(MetadataRestoreAreas.Settings, T("MetadataBackup.Area.Settings", "Settings"), true, "", AreaChanged, DefaultRestoreAreas.HasFlag(MetadataRestoreAreas.Settings)),
            ProviderOption(MetadataRestoreAreas.Gog, "GOG", backup.Archive),
            ProviderOption(MetadataRestoreAreas.Itch, "itch.io", backup.ItchArchive),
            ProviderOption(MetadataRestoreAreas.Local, T("MetadataBackup.Area.Local", "Local"), backup.LocalArchive)
        ];
        SelectAllAreasCommand.NotifyCanExecuteChanged();

        RestoreAreaOption ProviderOption(MetadataRestoreAreas area, string name, MetadataArchiveBackupInfo info) =>
            new(area, name, current != null && info.CapturedUtc != null,
                DescribeAreaStatus(info), AreaChanged);
    }

    private static string DescribeAreaStatus(MetadataArchiveBackupInfo info)
    {
        if (info.Status == MetadataArchiveBackupStatus.Complete && info.Assignments == 0 && info.PackageReceipts == 0)
            return T("MetadataBackup.AreaStatus.Empty", "Empty · saved");
        var status = T("MetadataBackup.AreaStatus." + info.Status, info.Status.ToString());
        return info.CapturedUtc != null ? status + " · " + string.Format(CultureInfo.CurrentCulture,
            T("MetadataBackup.PackageCount", "{0} packages"), info.PackageReceipts) : status;
    }

    private void AreaChanged()
    {
        ClearArchiveReview();
        ClearCombinedReview();
        PreviewCombinedCommand.NotifyCanExecuteChanged();
        RestoreBackupCommand.NotifyCanExecuteChanged();
    }

    private void SelectAllAreas()
    {
        foreach (var area in Areas.Where(area => area.Available)) area.Chosen = true;
    }

    private void ClearCombinedReview()
    {
        _combinedReview = null;
        CombinedSummary = "";
        ProviderRows = [];
        OnPropertyChanged(nameof(HasCombinedPreview));
        RestoreBackupCommand.NotifyCanExecuteChanged();
    }

    private async Task PreviewCombinedAsync(CancellationToken ct)
    {
        var selected = SelectedBackup;
        var scope = SelectedAreas;
        if (selected == null || scope == MetadataRestoreAreas.None) return;
        await RunBusyAsync(async () =>
        {
            ClearArchiveReview();
            ClearCombinedReview();
            MetadataRestoreReview review;
            try { review = await _backupService.PreviewRestoreAsync(selected.Backup.FilePath, scope, _currentArchiveSelection?.Invoke(), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            { StatusText = T("MetadataBackup.Archive.PreviewCancelled", "The restore preview was cancelled."); return; }
            if (selected != SelectedBackup || scope != SelectedAreas) return;
            var lines = new List<string> { string.Format(CultureInfo.CurrentCulture, T("MetadataBackup.PreviewDate", "Backup from {0}"), selected.CreatedText) };
            ArchiveRestoreRow[] preparedRows = [];
            if (scope.HasFlag(MetadataRestoreAreas.Library)) lines.Add(string.Format(CultureInfo.CurrentCulture,
                T("MetadataBackup.LibraryItems", "Library: {0} entries"), review.LibraryItems));
            if (scope.HasFlag(MetadataRestoreAreas.Settings)) lines.Add(T("MetadataBackup.SettingsRestoreNotice",
                "Settings: archive connections stay as configured. Automatic cleanup approvals are revoked."));
            if (scope.HasFlag(MetadataRestoreAreas.Gog))
            {
                if (review.Gog is { } gog)
                {
                    preparedRows = await Task.Run(() => gog.Plan.Entries.Select(row => new ArchiveRestoreRow(row,
                        RestoreBackupCommand.NotifyCanExecuteChanged, chosen: row.CanSelect && row.Key is not
                        (GogArchiveEmergencyReview.EntryKey or GogArchiveManifestStore.RestoreVolumeMarkerKey))).ToArray(), ct);
                    lines.Add("GOG · " + (gog.Plan.TargetStatus == GogArchiveManifestStatus.Ready ? T("MetadataBackup.Ready", "Ready") : T("GogArchive.Manifest." + gog.Plan.TargetStatus, gog.Plan.TargetStatus.ToString())) + " · " +
                        string.Format(CultureInfo.CurrentCulture, T("MetadataBackup.GogCounts", "{0} recoverable · {1} unchanged · {2} protected or conflicting"),
                            gog.Plan.Entries.Count(row => row.CanSelect), gog.Plan.Entries.Count(row => row.State == GogArchiveRestoreState.Identical),
                            gog.Plan.Entries.Count(row => !row.CanSelect && row.State != GogArchiveRestoreState.Identical)));
                    if (preparedRows.Any(row => row.Chosen)) lines.Add(T("GogArchive.Recovery.RevokeAffected", "Automatic removal approvals for affected installers will be invalidated."));
                }
                else lines.Add("GOG · " + T("MetadataBackup.Archive.NoPreview", "The archive backup or a confirmed destination is unavailable."));
            }
            var providerEntries = new List<(string Name, IReadOnlyList<ProviderRestoreEntry> Entries)>();
            AddProvider(MetadataRestoreAreas.Itch, "itch.io", review.Itch);
            AddProvider(MetadataRestoreAreas.Local, T("MetadataBackup.Area.Local", "Local"), review.Local);
            if (review.Itch?.Review.CanApply == true) lines.Add(T("MetadataBackup.ItchRestoreNotice", "Restoring itch.io metadata revokes its current automatic cleanup approval."));
            if (!review.IsReady) lines.Add(T("MetadataBackup.SelectAvailable", "Adjust the selection to include only areas that can be restored."));
            var detailRows = await Task.Run(() => providerEntries.SelectMany(group => group.Entries.Select(entry =>
                new ProviderReviewRow(group.Name + " · " + entry.Path, DescribeProviderState(entry.State)))).ToArray(), ct);
            if (selected != SelectedBackup || scope != SelectedAreas) return;
            _archiveReview = review.Gog;
            ArchiveRows = preparedRows;
            CombinedSummary = string.Join(Environment.NewLine, lines);
            ProviderRows = detailRows;
            _combinedReview = review;
            OnPropertyChanged(nameof(HasCombinedPreview));
            RestoreBackupCommand.NotifyCanExecuteChanged();

            void AddProvider(MetadataRestoreAreas area, string name, PreparedProviderRestore? prepared)
            {
                if (!scope.HasFlag(area)) return;
                if (prepared == null)
                {
                    lines.Add(name + " · " + T("MetadataBackup.Archive.NoPreview", "The archive backup or a confirmed destination is unavailable."));
                    return;
                }
                if (prepared.Review.RebuildManifest) lines.Add(name + " · " + T("MetadataBackup.RebuildManifest", "Rebuild the missing or damaged manifest from verified registrations; preserve any damaged original."));
                var reviewEntries = prepared.Review.Entries;
                lines.Add(name + " · " + T("MetadataBackup.AreaStatus." + prepared.Review.Target, prepared.Review.Target.ToString()) + " · " +
                    string.Join(" · ", reviewEntries.GroupBy(entry => entry.State).Select(group => group.Count() + " " + DescribeProviderState(group.Key))));
                providerEntries.Add((name, reviewEntries));
            }
        });
    }

    private async Task RestoreCombinedAsync()
    {
        if (_combinedReview is not { IsReady: true } review || CombinedRestore == null) return;
        var choices = ArchiveRows.Where(row => row.Chosen).Select(row => row.Entry.Key).ToArray();
        var message = string.Format(CultureInfo.CurrentCulture, T("MetadataBackup.RestoreScopeConfirm", "Restore the selected areas from the backup dated {0}?"), SelectedBackup!.CreatedText) +
            Environment.NewLine + string.Join(" · ", Areas.Where(area => area.Chosen).Select(area => area.Label)) + Environment.NewLine + Environment.NewLine +
            T("MetadataBackup.RestoreMetadataOnly", "Only metadata is restored. Installer files and installed games stay in place. Conflicting or missing files remain protected.") + Environment.NewLine +
            (_createsSafetyBackupBeforeRestore ? T("MetadataBackup.RestoreSafetyEnabled", "If current metadata was loaded successfully, it will be backed up first.") :
                T("MetadataBackup.RestoreSafetyDisabled", "Automatic pre-restore backups are disabled. No additional safety backup will be created.")) + Environment.NewLine +
            T("MetadataBackup.RestoreCloseNotice", "Retromind will then close.");
        if (choices.Contains(GogArchiveEmergencyReview.EntryKey)) message += Environment.NewLine +
            T("MetadataBackup.Archive.Emergency.Confirm", "Replace the damaged manifest with the entire archived assignment list? The damaged original will be kept.");
        if (review.Itch?.Review.RebuildManifest == true || review.Local?.Review.RebuildManifest == true)
            message += Environment.NewLine + T("MetadataBackup.RebuildManifest", "Rebuild the missing or damaged manifest from verified registrations; preserve any damaged original.");
        if (review.Areas.HasFlag(MetadataRestoreAreas.Settings) || review.Itch?.Review.CanApply == true || choices.Length > 0)
            message += Environment.NewLine + T("MetadataBackup.RestoreApprovals", "The affected automatic cleanup approvals are revoked.");
        if (!await ConfirmAsync(message) || !ReferenceEquals(_combinedReview, review)) return;
        await RunBusyAsync(async () =>
        {
            try
            {
                await CombinedRestore(review, choices);
                RequestClose?.Invoke(true);
            }
            finally { ClearCombinedReview(); ClearArchiveReview(); }
        });
    }

    private static string DescribeProviderState(ProviderRestoreState state) => T("MetadataBackup.ProviderRestore." + state, state.ToString());

    public sealed class RestoreAreaOption : ObservableObject
    {
        private bool _chosen;
        private readonly Action _changed;
        internal RestoreAreaOption(MetadataRestoreAreas area, string label, bool available, string status, Action changed, bool chosen = false)
        { Area = area; Label = label; Available = available; Status = status; _changed = changed; _chosen = available && chosen; }
        internal MetadataRestoreAreas Area { get; }
        public string Label { get; }
        public string Status { get; }
        public bool Available { get; }
        public bool Chosen { get => _chosen; set { if (Available && SetProperty(ref _chosen, value)) _changed(); } }
    }

    public sealed record ProviderReviewRow(string Label, string Status);
}
