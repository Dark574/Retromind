using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private MetadataBackupService? _backupService;
    private Func<string, Task>? _openBackupRestore;
    private GogArchiveRecoveryOverview? _recoveryOverview;
    private DownloadSettings? _recoverySelection;
    private IReadOnlyList<MetadataBackupInfo> _archiveBackups = [];
    private bool _backupsChecked;
    private string _recoveryResult = string.Empty;
    private IReadOnlyList<RecoveryRow> _recoveryRows = [];

    public IAsyncRelayCommand OpenRecovery { get; private set; } = null!;
    public IAsyncRelayCommand RestoreManifest { get; private set; } = null!;
    public IAsyncRelayCommand OpenBackupRestore { get; private set; } = null!;
    public IRelayCommand ReviewReconstruction { get; private set; } = null!;
    public IAsyncRelayCommand RecoverSelected { get; private set; } = null!;

    public bool HasRecoveryOverview => _recoveryOverview != null;
    public string RecoveryManifestStatus => _recoveryOverview is { } overview
        ? overview.Snapshot.Status == GogArchiveManifestStatus.Ready
            ? GogArchiveStrings.Get("Recovery.ManifestReady", "Valid") : Describe(overview.Snapshot)
        : string.Empty;
    public string RecoveryRecordedSets => _recoveryOverview?.RecordedSets is { } count ? count.ToString("N0") : RecoveryUnknown;
    public string RecoveryIssueCount => _recoveryOverview?.RecordedSets != null ? RecoveryIssues.Count.ToString("N0") : RecoveryUnknown;
    public IReadOnlyList<string> RecoveryIssues { get; private set; } = [];
    public bool HasRecoveryIssues => RecoveryIssues.Count > 0;
    public bool HasPreviousManifest => _recoveryOverview?.Previous != null;
    public string RecoveryPreviousSummary => _recoveryOverview?.Previous is { } previous
        ? Format("Recovery.AvailableDate", "Available from {0:g}", DateTimeOffset.FromUnixTimeSeconds(previous.WriteSeconds).ToLocalTime())
        : _recoveryOverview?.RecordedSets != null ? GogArchiveStrings.Get("Recovery.NotAvailable", "Unavailable") : RecoveryUnknown;
    public string RecoveryBackupSummary => _archiveBackups.FirstOrDefault(backup =>
            backup.Archive.Status == MetadataArchiveBackupStatus.Complete)?.Archive.CapturedUtc is { } date
        ? Format("Recovery.AvailableDate", "Available from {0:g}", date.ToLocalTime())
        : !_backupsChecked ? RecoveryUnknown
        : _archiveBackups.Count > 0 ? GogArchiveStrings.Get("Recovery.PartialOnly", "Partial backups available")
        : GogArchiveStrings.Get("Recovery.NotAvailable", "Unavailable");
    public bool HasBackupRestore => _archiveBackups.Count > 0 && _openBackupRestore != null;
    public bool HasReconstruction => _recoveryOverview?.Reconstruction?.Proposals.Count > 0;
    public bool HasRecoveryChoices => RecoveryRows.Count > 0;
    public bool HasSelectedRecoveryChoices => RecoveryRows.Any(row => row.Chosen);
    public bool ShowNoRecoverySource => HasRecoveryOverview && !HasPreviousManifest && !HasBackupRestore && !HasReconstruction;

    public string RecoveryResult { get => _recoveryResult; private set => SetProperty(ref _recoveryResult, value); }

    public IReadOnlyList<RecoveryRow> RecoveryRows
    {
        get => _recoveryRows;
        private set
        {
            if (!SetProperty(ref _recoveryRows, value)) return;
            OnPropertyChanged(nameof(HasRecoveryChoices));
            ReviewReconstruction.NotifyCanExecuteChanged();
            RecoveryChoiceChanged();
        }
    }

    private static string RecoveryUnknown => GogArchiveStrings.Get("Recovery.Unknown", "Could not determine");
    private bool CanEditRecovery => !_disposed && IsRecoveryPage && !IsTargetLocked;

    private void ConfigureRecovery(MetadataBackupService? backupService, Func<string, Task>? openBackupRestore)
    {
        _backupService = backupService;
        _openBackupRestore = openBackupRestore;
        OpenRecovery = new AsyncRelayCommand(async ct =>
        {
            if (_disposed || IsTargetLocked) return;
            SelectedArchiveTab = 5;
            RecoveryResult = string.Empty;
            ResetRecoveryOverview();
            await LoadRecoveryPageAsync(ct);
        }, () => !_disposed && !IsTargetLocked);
        RestoreManifest = new AsyncRelayCommand(RestorePreviousAsync, () => CanEditRecovery && HasPreviousManifest);
        OpenBackupRestore = new AsyncRelayCommand(ShowBackupRestoreAsync, () => CanEditRecovery && HasBackupRestore);
        ReviewReconstruction = new RelayCommand(() =>
        {
            if (CanEditRecovery && _recoveryOverview?.Reconstruction is { } plan)
                RecoveryRows = plan.Proposals.Select(proposal => new RecoveryRow(proposal, RecoveryChoiceChanged)).ToArray();
        }, () => CanEditRecovery && HasReconstruction && !HasRecoveryChoices);
        RecoverSelected = new AsyncRelayCommand(ReconstructAsync, () => CanEditRecovery && HasSelectedRecoveryChoices);
    }

    private async Task LoadRecoveryPageAsync(CancellationToken ct)
    {
        if (!CanEditRecovery) return;
        IsPackageBusy = true;
        try { await ReadRecoveryPageAsync(ConfirmedSelectionFor(Root), Root, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!_disposed && IsRecoveryPage)
                RecoveryResult = GogArchiveStrings.Get("Cancelled", "Check cancelled.");
        }
        finally { IsPackageBusy = false; }
    }

    private async Task ReadRecoveryPageAsync(DownloadSettings? selection, string root, CancellationToken ct)
    {
        var overview = selection != null ? await _manifestStore.ReadRecoveryOverviewAsync(selection, ct)
            : new GogArchiveRecoveryOverview(new(GogArchiveManifestStatus.Unconfirmed), null, null, []);
        IReadOnlyList<MetadataBackupInfo> backups = [];
        var backupsChecked = false;
        if (selection != null && _backupService is { } backupService &&
            GogArchiveVolume.TryReadConfirmedIdentity(selection, out var archiveId, out _))
        {
            try
            {
                var files = await Task.Run(() => backupService.GetBackupsAsync(ct), ct);
                backups = MetadataBackupService.ForArchive(files, archiveId).ToArray();
                backupsChecked = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (_disposed || !IsRecoveryPage || Root != root || ct.IsCancellationRequested || selection != ConfirmedSelectionFor(root))
            return;

        _recoverySelection = selection;
        _archiveBackups = backups;
        _backupsChecked = backupsChecked;
        _recoveryOverview = overview;
        RecoveryIssues = overview.Issues.Select(GogArchiveOverviewBuilder.DescribeIssue).ToArray();
        RecoveryRows = [];
        RefreshRecoveryPresentation();
    }

    private Task RestorePreviousAsync()
    {
        if (!CanEditRecovery || _recoveryOverview is not { Previous: { } previous } overview)
            return Task.CompletedTask;
        var prompt = Format("Recovery.ConfirmPrevious",
            "Restore the previous archive state from {0:g}? Later changes to assignments and ignored files may be lost.",
            DateTimeOffset.FromUnixTimeSeconds(previous.WriteSeconds).ToLocalTime());
        return ApplyRecoveryAsync((selection, _) => _manifestStore.RestoreAsync(selection, overview.Snapshot, previous), prompt);
    }

    private Task ReconstructAsync()
    {
        if (!CanEditRecovery || _recoveryOverview?.Reconstruction is not { } plan) return Task.CompletedTask;
        var chosen = RecoveryRows.Where(row => row.Chosen).Select(row => row.Proposal.Assignment).ToArray();
        if (chosen.Length == 0) return Task.CompletedTask;
        var prompt = Format("ConfirmReceiptRecovery",
            "Create an archive manifest with the {0} selected assignments? Assignments without package receipts may be lost.", chosen.Length);
        return ApplyRecoveryAsync((selection, _) => _manifestStore.RestoreFromPackagesAsync(selection, plan, chosen), prompt);
    }

    private async Task ApplyRecoveryAsync(Func<DownloadSettings, GogArchiveManifestSnapshot, Task<GogArchiveManifestWriteResult>> change,
        string prompt)
    {
        var reviewedSelection = _recoverySelection;
        var effects = Environment.NewLine + Environment.NewLine +
            GogArchiveStrings.Get("Recovery.RevokeAll", "Existing automatic removal approvals will be invalidated.") + Environment.NewLine +
            GogArchiveStrings.Get("Recovery.KeepFiles", "Installer files stay in place.");
        await WriteAsync((selection, snapshot) => selection == reviewedSelection
                ? change(selection, snapshot) : Task.FromResult(new GogArchiveManifestWriteResult(GogArchiveManifestWriteStatus.Stale)),
            prompt + effects, outcome => RecoveryResult = outcome);
        if (_recoveryOverview == null)
            await LoadRecoveryPageAsync(CancellationToken.None);
    }

    private async Task ShowBackupRestoreAsync()
    {
        if (!CanEditRecovery || !HasBackupRestore || _openBackupRestore is not { } open ||
            ConfirmedSelectionFor(Root) is not { } selection || selection != _recoverySelection ||
            !GogArchiveVolume.TryReadConfirmedIdentity(selection, out var archiveId, out _))
            return;
        var root = Root;
        IsPackageBusy = true;
        try
        {
            await open(archiveId);
            if (_disposed || Root != root || selection != ConfirmedSelectionFor(root)) return;
            await ReadOverviewAsync(selection, root, CancellationToken.None);
            await ReadRecoveryPageAsync(selection, root, CancellationToken.None);
        }
        finally { IsPackageBusy = false; }
    }

    private void ResetRecoveryOverview()
    {
        if (_recoveryOverview == null && !HasRecoveryChoices) return;
        _recoveryOverview = null;
        _recoverySelection = null;
        _archiveBackups = [];
        _backupsChecked = false;
        RecoveryIssues = [];
        RecoveryRows = [];
        RefreshRecoveryPresentation();
    }

    private void RefreshRecoveryPresentation()
    {
        OnPropertyChanged(nameof(HasRecoveryOverview));
        OnPropertyChanged(nameof(RecoveryManifestStatus));
        OnPropertyChanged(nameof(RecoveryRecordedSets));
        OnPropertyChanged(nameof(RecoveryIssueCount));
        OnPropertyChanged(nameof(RecoveryIssues));
        OnPropertyChanged(nameof(HasRecoveryIssues));
        OnPropertyChanged(nameof(HasPreviousManifest));
        OnPropertyChanged(nameof(RecoveryPreviousSummary));
        OnPropertyChanged(nameof(RecoveryBackupSummary));
        OnPropertyChanged(nameof(HasBackupRestore));
        OnPropertyChanged(nameof(HasReconstruction));
        OnPropertyChanged(nameof(ShowNoRecoverySource));
        RestoreManifest.NotifyCanExecuteChanged();
        OpenBackupRestore.NotifyCanExecuteChanged();
        ReviewReconstruction.NotifyCanExecuteChanged();
    }

    private void RecoveryChoiceChanged()
    {
        OnPropertyChanged(nameof(HasSelectedRecoveryChoices));
        RecoverSelected.NotifyCanExecuteChanged();
    }

    public sealed class RecoveryRow : ViewModelBase
    {
        private readonly Action _selectionChanged;
        private bool _chosen;

        internal RecoveryRow(GogArchiveRecoveryProposal proposal, Action selectionChanged)
        {
            Proposal = proposal;
            _selectionChanged = selectionChanged;
        }

        internal GogArchiveRecoveryProposal Proposal { get; }
        public bool Chosen
        {
            get => _chosen;
            set { if (SetProperty(ref _chosen, value)) _selectionChanged(); }
        }

        public string Label => (Proposal.Assignment.ProductTitle ?? $"GOG {Proposal.Assignment.ProductId}") + " · " +
            Proposal.Assignment.RelativePath + (Proposal.Conflicting ? " · " +
                GogArchiveStrings.Get("RecoveryConflict", "Conflicting proposal") : string.Empty);
    }
}
