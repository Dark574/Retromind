using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private readonly Dictionary<GogArchiveInstallerReference, ImportRow> _ignoredDrafts = [];
    private IReadOnlyList<ImportRow> _ignoredImportRows = [];
    private bool _showIgnoredImportRows;

    public IAsyncRelayCommand IgnoreSelectedImports { get; private set; } = null!;
    public IAsyncRelayCommand RestoreIgnoredImports { get; private set; } = null!;
    public string IgnoredImportCount => Format("Import.IgnoredCount", "{0} ignored", IgnoreManifest?.IgnoredImports.Length ?? 0);
    public bool ShowIgnoredImportRows
    {
        get => _showIgnoredImportRows;
        set
        {
            if (SetProperty(ref _showIgnoredImportRows, value))
            {
                UpdateIgnoredImportRows(IgnoreManifest);
                FilterImportRows();
            }
        }
    }

    private GogArchiveManifestSnapshot? IgnoreManifest => _importPreview?.Manifest ?? _manifest;

    private void ConfigureImportIgnores()
    {
        IgnoreSelectedImports = new AsyncRelayCommand(ct => ChangeIgnoredImportsAsync(remove: false, ct),
            () => CanChangeIgnoredImports(remove: false));
        RestoreIgnoredImports = new AsyncRelayCommand(ct => ChangeIgnoredImportsAsync(remove: true, ct),
            () => CanChangeIgnoredImports(remove: true));
    }

    private bool CanChangeIgnoredImports(bool remove) => CanReadImport() && ConfirmedSelectionFor(Root) != null &&
        (IgnoreManifest?.Status == GogArchiveManifestStatus.Ready || !remove && _importPreview?.CanInitializeIgnoreManifest == true) &&
        (remove || _importPreview != null) &&
        (ImportRows.Any(row => row.Chosen && CanChangeImportIgnore(row, remove)) ||
         SelectedImportRow is { } selected && CanChangeImportIgnore(selected, remove) && ImportRows.Contains(selected));

    private ImportRow[] ImportIgnoreSelection(bool remove)
    {
        var marked = ImportRows.Where(row => row.Chosen && CanChangeImportIgnore(row, remove)).ToArray();
        return marked.Length > 0 ? marked
            : SelectedImportRow is { } selected && ImportRows.Contains(selected) && CanChangeImportIgnore(selected, remove) ? [selected] : [];
    }

    private static bool CanChangeImportIgnore(ImportRow row, bool remove) => remove ? row.IsIgnored : row.CanIgnore;

    private void RefreshIgnoreCommands()
    {
        IgnoreSelectedImports.NotifyCanExecuteChanged();
        RestoreIgnoredImports.NotifyCanExecuteChanged();
    }

    private void UpdateIgnoredImportRows(GogArchiveManifestSnapshot? manifest)
    {
        _ignoredImportRows = !ShowIgnoredImportRows ? [] : (manifest?.IgnoredImports ?? []).Select(entry =>
            new ImportRow(new(entry.Directory, GogArchiveImportStatus.NotAssessed, [], GogArchiveImportHint.None,
                Installer: new(entry.Reference, entry.Files, null)), ImportColumns, ImportSelectionChanged,
                manifest!, isIgnored: true)).ToArray();
        OnPropertyChanged(nameof(IgnoredImportCount));
    }

    private async Task ChangeIgnoredImportsAsync(bool remove, CancellationToken ct)
    {
        var root = Root;
        if (!CanChangeIgnoredImports(remove) || IgnoreManifest is not { } expected ||
            ConfirmedSelectionFor(root) is not { } settings)
            return;
        var rows = ImportIgnoreSelection(remove);
        var preview = _importPreview;
        IsPackageBusy = true;
        try
        {
            var result = await _manifestStore.ChangeImportIgnoresAsync(settings, expected,
                rows.Select(row => row.Installer!.Reference), remove, preview, ct);
            if (_disposed || root != Root || !Equals(settings, ConfirmedSelectionFor(root)))
                return;
            if (result is not { Status: GogArchiveManifestWriteStatus.Saved, Snapshot: { } latest })
            {
                ImportStatus = GogArchiveStrings.Get("Write." + result.Status, result.Status.ToString());
                if (result.StorageFailure is { } storageFailure)
                    ImportStatus += " · " + GogArchiveVolume.Message(storageFailure);
                return;
            }

            await ApplyIgnoredMutationAsync(expected, result,
                rows.Select(row => row.Installer!.Reference).ToHashSet(), remove);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ImportStatus = GogArchiveStrings.Get("Cancelled", "Inventory cancelled.");
        }
        finally { IsPackageBusy = false; }
    }
    private async Task ApplyIgnoredMutationAsync(GogArchiveManifestSnapshot expected, GogArchiveManifestWriteResult result,
        IReadOnlySet<GogArchiveInstallerReference> references, bool remove, IReadOnlySet<string>? transferred = null)
    {
        var latest = result.Snapshot!;
        if (_importPreview is { } preview && preview.Manifest.ArchiveId == expected.ArchiveId &&
            preview.Manifest.PrimaryIdentity == expected.PrimaryIdentity)
        {
            var restored = new List<ImportRow>();
            if (transferred != null)
            {
                foreach (var reference in references) _ignoredDrafts.Remove(reference);
                _allImportRows = _allImportRows.Where(row => row.Installer == null || !references.Contains(row.Installer.Reference)).ToArray();
            }
            else if (remove)
            {
                foreach (var reference in references)
                    if (_ignoredDrafts.Remove(reference, out var draft))
                        restored.Add(draft);
                _allImportRows = _allImportRows.Concat(restored).OrderBy(row => row.Status)
                    .ThenBy(row => row.OriginalPath, FileSystemPathIdentity.Comparer)
                    .ThenBy(row => row.LocalFileName, FileSystemPathIdentity.Comparer).ToArray();
            }
            else
            {
                foreach (var row in _allImportRows.Where(row =>
                    row.Installer is { } installer && references.Contains(installer.Reference)))
                {
                    row.Chosen = false;
                    _ignoredDrafts[row.Installer!.Reference] = row;
                }
                _allImportRows = _allImportRows.Where(row =>
                    row.Installer == null || !references.Contains(row.Installer.Reference)).ToArray();
            }
            _importPreview = preview with { Manifest = latest, Rows = preview.Rows
                .Where(row => remove && transferred == null || row.Installer == null || !references.Contains(row.Installer.Reference))
                .Concat(restored.Select(row => row.Evidence)).ToArray() };
        }
        else
        {
            _importPreview = null;
            _allImportRows = [];
            _ignoredDrafts.Clear();
        }
        _manifest = latest;
        ManifestStatus = Describe(latest);
        RefreshIgnoredCounter();
        UpdateIgnoredImportRows(latest);
        FilterImportRows();
        ImportStatus = transferred != null ? LocalArchiveStrings.Get("Registered") : remove
            ? Format("Import.IgnoreRemoved", "Removed {0} exclusions. Find folder suggestions to evaluate restored entries again.", references.Count)
            : Format("Import.IgnoreSaved", "Ignored {0} entries in this archive.", references.Count);

        if (_overview is { } overview && overview.Manifest.ArchiveId == expected.ArchiveId &&
            overview.Manifest.PrimaryIdentity == expected.PrimaryIdentity && ConfirmedSelectionFor(Root) is { } settings)
        {
            var knownUpdates = CurrentArchiveUpdates == null ? null : _knownUpdates;
            var folders = references.Select(reference => reference.Directory)
                .Concat(transferred?.Select(RelativeParent) ?? []).ToHashSet(StringComparer.Ordinal);
            await ReadOverviewAsync(settings, Root, CancellationToken.None, changedFolders: folders);
            if (!_disposed && knownUpdates != null && _overview is { } updated &&
                updated.Manifest.PrimaryIdentity == latest.PrimaryIdentity)
                _knownUpdates = knownUpdates with { Overview = updated };
        }
        RefreshIgnoredCommands();
    }

}
