using System;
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
    private readonly Func<Task<string?>> _chooseFolder;
    private readonly Func<string, CancellationToken, Task<bool>>? _openFolder;
    private GogArchiveManifestSnapshot? _manifest;
    private string _manifestStatus = string.Empty;
    private bool _manifestBusy;

    public IAsyncRelayCommand LoadAssignments { get; }
    public IAsyncRelayCommand<ArchiveTableRow> ChangeProductFolder { get; }
    public IAsyncRelayCommand<ArchiveTableRow> RemoveProductAssignment { get; }
    public IAsyncRelayCommand<ArchiveTableRow> OpenProductFolder { get; }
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

    private bool CanEditFolderAssignments => !_disposed && !IsManifestBusy && !IsPackageBusy &&
        _manifest?.Status == GogArchiveManifestStatus.Ready && ConfirmedSelectionFor(Root) != null;

    private bool CanManageProductFolder(ArchiveTableRow? row) => !IsTargetLocked && CanEditFolderAssignments && row != null &&
        ArchiveRows.Contains(row) && _manifest!.Assignments.Any(entry => entry.ProductId == row.Product.Id);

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

    private async Task ChangeProductFolderAsync(ArchiveTableRow? row, CancellationToken ct)
    {
        if (!CanManageProductFolder(row) || _manifest is not { } expected)
            return;
        var previous = expected.Assignments.First(entry => entry.ProductId == row!.Product.Id);
        if (await _chooseFolder() is not { } chosen || ct.IsCancellationRequested || !CanEditFolderAssignments ||
            !ReferenceEquals(_manifest, expected) || expected.Root is not { } archiveRoot)
            return;
        var folder = Path.GetRelativePath(archiveRoot, chosen);
        if (!GogArchiveManifestStore.IsRelativeDirectory(folder))
        {
            OverviewStatus = GogArchiveStrings.Get("AssignmentOutsideArchive", "Choose a folder inside the confirmed archive.");
            return;
        }
        if (folder == previous.RelativePath)
            return;
        var moved = GogArchiveManifestStore.WithFolder(previous, folder);
        var confirmation = Format("ConfirmFolderChange", "Change the archive folder for {0} from {1} to {2}?",
            previous.ProductTitle ?? $"GOG {previous.ProductId}", previous.RelativePath, moved.RelativePath);
        var removed = previous.BoundInstallers.Length - moved.BoundInstallers.Length;
        if (removed > 0)
            confirmation += Environment.NewLine + Format("ConfirmFolderChangeBindings",
                "{0} installer set assignments outside the new folder will be removed. Use the import assistant to correct individual sets.", removed);
        confirmation += Environment.NewLine + GogArchiveStrings.Get("ConfirmFolderFilesStay",
            "Installer files and package receipts stay in place. Receipts for the former folder will no longer apply to this assignment.");
        await WriteAsync((settings, snapshot) => _manifestStore.ChangeFolderAsync(settings, snapshot, moved),
            confirmation, outcome => OverviewStatus = outcome);
    }

    private Task RemoveAssignmentAsync(ArchiveTableRow? row, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !CanManageProductFolder(row))
            return Task.CompletedTask;
        var product = row!.Product;
        var entry = _manifest!.Assignments.First(item => item.ProductId == product.Id);
        var confirmation = Format("ConfirmProductRemoval",
            "Remove the folder assignment for {0} ({1})? Its installer set assignments will be removed and its package receipts will no longer apply. Installer files and package receipts stay in place.",
            product.Title, entry.RelativePath);
        return WriteAsync((settings, snapshot) => _manifestStore.RemoveAsync(settings, snapshot, product.Id),
            confirmation, outcome => OverviewStatus = outcome);
    }

    private async Task OpenProductFolderAsync(ArchiveTableRow? row, CancellationToken ct)
    {
        if (!CanManageProductFolder(row) || _manifest is not { } expected || _openFolder == null ||
            ConfirmedSelectionFor(Root) is not { } settings)
            return;
        string? folder = null;
        try
        {
            folder = await _manifestStore.ResolveAssignmentFolderAsync(settings, expected, row!.Product.Id, ct);
            if (ct.IsCancellationRequested || _disposed || !ReferenceEquals(_manifest, expected))
                return;
            if (folder != null && await _openFolder(folder, ct))
                return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        if (ct.IsCancellationRequested || _disposed || !ReferenceEquals(_manifest, expected))
            return;
        OverviewStatus = folder == null
            ? GogArchiveStrings.Get("OpenArchiveFolderUnavailable", "The assigned folder is unavailable. Check that the archive medium is connected.")
            : Format("OpenArchiveFolderFailed", "The file manager could not open this archive folder: {0}", folder);
    }

    private async Task RestoreManifestAsync()
    {
        if (_manifest is not { } expected || ConfirmedSelectionFor(Root) is not { } settings)
            return;
        LinuxFileSystemHelper.FileStamp? previous = null;
        if (expected.Status == GogArchiveManifestStatus.Ready)
        {
            previous = await _manifestStore.ReadPreviousManifestAsync(settings, expected);
            if (_disposed || !ReferenceEquals(_manifest, expected))
                return;
            if (previous == null)
            {
                ManifestStatus = GogArchiveStrings.Get("PreviousManifestUnavailable", "There is no valid previous archive manifest.");
                return;
            }
        }
        await WriteAsync((selection, snapshot) => _manifestStore.RestoreAsync(selection, snapshot, previous),
            GogArchiveStrings.Get("ConfirmRestore", "Restore the validated previous manifest?"));
    }

    private async Task WriteAsync(
        Func<DownloadSettings, GogArchiveManifestSnapshot, Task<GogArchiveManifestWriteResult>> change,
        string? confirmation, Action<string>? report = null)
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
            if (_importPreview is { } preview && _manifest?.PrimaryIdentity != preview.Manifest.PrimaryIdentity)
                ResetImportPreview();
            var outcome = GogArchiveStrings.Get("Write." + result.Status, result.Status.ToString());
            ManifestStatus = result.Snapshot is { } found && result.Status != GogArchiveManifestWriteStatus.Saved
                ? outcome + " · " + Describe(found) : outcome;
            report?.Invoke(ManifestStatus);
        }
        finally { IsManifestBusy = false; }
    }

    private void SetManifest(GogArchiveManifestSnapshot? snapshot, bool resetOverview = true)
    {
        _manifest = snapshot;
        if (_importPreview == null)
        {
            UpdateIgnoredImportRows(snapshot);
            FilterImportRows();
        }
        if (resetOverview) ResetOverview();
        _recoveryPlan = null;
        RecoveryRows = [];
        ReceiptRows = [];
        PackageStatus = string.Empty;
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
        ChangeProductFolder.NotifyCanExecuteChanged();
        RemoveProductAssignment.NotifyCanExecuteChanged();
        OpenProductFolder.NotifyCanExecuteChanged();
        RestoreManifest.NotifyCanExecuteChanged();
        RefreshPackageCommands();
    }

    private static string Format(string key, string fallback, params object?[] values) =>
        string.Format(CultureInfo.CurrentCulture, GogArchiveStrings.Get(key, fallback), values);

}
