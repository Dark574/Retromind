using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private readonly GogArchiveManifestStore _manifestStore;
    private readonly Func<string, Task<bool>> _confirm;
    private GogArchiveManifestSnapshot? _manifest;
    private string _manifestStatus = string.Empty;
    private string _assignmentPath = string.Empty;
    private string _manualId = string.Empty;
    private IReadOnlyList<AssignmentRow> _assignments = [];
    private AssignmentRow? _selectedAssignment;
    private bool _manifestBusy;

    public IAsyncRelayCommand LoadAssignments { get; }
    public IAsyncRelayCommand Assign { get; }
    public IAsyncRelayCommand ClearAssignment { get; }
    public IAsyncRelayCommand RestoreManifest { get; }

    public bool IsManifestBusy
    {
        get => _manifestBusy;
        private set
        {
            if (!SetProperty(ref _manifestBusy, value))
                return;
            OnPropertyChanged(nameof(IsTargetLocked));
            Browse.NotifyCanExecuteChanged();
            RefreshAssignmentCommands();
        }
    }

    public string ManifestStatus { get => _manifestStatus; private set => SetProperty(ref _manifestStatus, value); }

    public IReadOnlyList<AssignmentRow> Assignments
    {
        get => _assignments;
        private set => SetProperty(ref _assignments, value);
    }

    public AssignmentRow? SelectedAssignment
    {
        get => _selectedAssignment;
        set
        {
            if (!SetProperty(ref _selectedAssignment, value))
                return;
            if (value != null)
            {
                AssignmentPath = value.Path;
                ManualId = value.Entry.ProductId;
            }
            ClearAssignment.NotifyCanExecuteChanged();
        }
    }

    public string AssignmentPath
    {
        get => _assignmentPath;
        set
        {
            if (SetProperty(ref _assignmentPath, value ?? string.Empty))
                Assign.NotifyCanExecuteChanged();
        }
    }

    public string ManualId
    {
        get => _manualId;
        set
        {
            if (SetProperty(ref _manualId, value ?? string.Empty))
                Assign.NotifyCanExecuteChanged();
        }
    }

    private bool CanWriteAssignments => !IsManifestBusy && !IsPackageBusy &&
        _manifest?.Status is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing;

    private bool CanAssign() => CanWriteAssignments && !string.IsNullOrWhiteSpace(AssignmentPath) &&
        SelectedProductId() != null;

    private DownloadSettings? ConfirmedSelectionFor(string path)
    {
        var settings = _settings();
        try
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            var chosen = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.ResolveDataPath(path)));
            var configured = string.IsNullOrWhiteSpace(settings.GogArchiveDirectory)
                ? GogInstallerArchive.DefaultRoot : AppPaths.ResolveDataPath(settings.GogArchiveDirectory);
            return FileSystemPathIdentity.Equals(chosen, Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured)))
                ? settings : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task LoadAssignmentsAsync(CancellationToken ct)
    {
        if (IsManifestBusy || IsPackageBusy || _disposed)
            return;
        var root = Root;
        var settings = ConfirmedSelectionFor(root);
        IsManifestBusy = true;
        try
        {
            await ReadOverviewAsync(settings, root, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { IsManifestBusy = false; }
    }

    private async Task SaveAssignmentAsync()
    {
        if (!CanAssign() || SelectedProductId() is not { } id)
            return;
        var previous = _manifest!.Assignments.FirstOrDefault(entry => entry.ProductId == id);
        var product = LookupProduct(id);
        var knownTitle = product?.Title is { } title && title != $"GOG {id}" ? title : previous?.ProductTitle;
        var assignment = new GogArchiveAssignment(id, knownTitle, AssignmentPath, product?.BaseProductId ?? previous?.BaseProductId);
        var confirmation = previous != null && previous.RelativePath != assignment.RelativePath
            ? Format("ConfirmCorrection", "Change the saved folder for {0} from {1} to {2}?",
                id, previous.RelativePath, assignment.RelativePath)
            : null;
        await WriteAsync((settings, snapshot) => _manifestStore.SaveAsync(settings, snapshot, assignment), confirmation);
    }

    private Task RemoveAssignmentAsync() => SelectedAssignment is { } selected
        ? WriteAsync((settings, snapshot) => _manifestStore.RemoveAsync(settings, snapshot, selected.Entry.ProductId),
            Format("ConfirmRemoval", "Remove the saved folder assignment for {0}?", selected.Product))
        : Task.CompletedTask;

    private Task RestoreManifestAsync() =>
        WriteAsync(_manifestStore.RestoreAsync, GogArchiveStrings.Get("ConfirmRestore", "Restore the validated previous manifest?"));

    private async Task WriteAsync(
        Func<DownloadSettings, GogArchiveManifestSnapshot, Task<GogArchiveManifestWriteResult>> change,
        string? confirmation)
    {
        if (IsManifestBusy || IsPackageBusy || _manifest is not { } snapshot || _disposed)
            return;
        var root = Root;
        IsManifestBusy = true;
        try
        {
            if (confirmation != null && !await _confirm(confirmation))
                return;
            if (_disposed || root != Root)
                return;
            var settings = ConfirmedSelectionFor(root);
            if (settings == null)
            {
                SetManifest(new GogArchiveManifestSnapshot(GogArchiveManifestStatus.Unconfirmed));
                return;
            }
            var result = await change(settings, snapshot);
            if (_disposed || root != Root)
                return;
            if (result.Status is GogArchiveManifestWriteStatus.Saved or GogArchiveManifestWriteStatus.Stale or
                GogArchiveManifestWriteStatus.Uncertain)
                await ReadOverviewAsync(settings, root, CancellationToken.None);
            if (_disposed || root != Root)
                return;
            var outcome = GogArchiveStrings.Get("Write." + result.Status, result.Status.ToString());
            ManifestStatus = result.Snapshot is { } found && result.Status != GogArchiveManifestWriteStatus.Saved
                ? outcome + " · " + Describe(found) : outcome;
        }
        finally { IsManifestBusy = false; }
    }

    private void SetManifest(GogArchiveManifestSnapshot? snapshot)
    {
        _manifest = snapshot;
        if (_importPreview == null)
        {
            UpdateIgnoredImportRows(snapshot);
            FilterImportRows();
        }
        ResetOverview();
        _recoveryPlan = null;
        RecoveryRows = [];
        ReceiptRows = [];
        PackageStatus = string.Empty;
        var selection = SelectedAssignment?.Entry.ProductId;
        Assignments = snapshot?.Status == GogArchiveManifestStatus.Ready
            ? snapshot.Assignments.Select(entry => new AssignmentRow(entry)).ToArray() : [];
        SelectedAssignment = selection == null ? null : Assignments.FirstOrDefault(row => row.Entry.ProductId == selection);
        ManifestStatus = snapshot == null ? string.Empty : Describe(snapshot);
        RefreshAssignmentCommands();
    }

    private static string Describe(GogArchiveManifestSnapshot snapshot)
    {
        var key = snapshot.Status == GogArchiveManifestStatus.Recoverable
            ? "Recoverable" + snapshot.RecoveryCause : snapshot.Status.ToString();
        return GogArchiveStrings.Get("Manifest." + key, key);
    }

    private void RefreshAssignmentCommands()
    {
        LoadAssignments.NotifyCanExecuteChanged();
        Assign.NotifyCanExecuteChanged();
        ClearAssignment.NotifyCanExecuteChanged();
        RestoreManifest.NotifyCanExecuteChanged();
        RefreshPackageCommands();
    }

    private static string Format(string key, string fallback, params object?[] values) =>
        string.Format(CultureInfo.CurrentCulture, GogArchiveStrings.Get(key, fallback), values);

    public sealed class AssignmentRow
    {
        internal AssignmentRow(GogArchiveAssignment entry) => Entry = entry;

        internal GogArchiveAssignment Entry { get; }
        public string Path => Entry.RelativePath;
        public string Product => Entry.ProductTitle == null ? $"GOG {Entry.ProductId}" : $"{Entry.ProductTitle} ({Entry.ProductId})";
    }
}
