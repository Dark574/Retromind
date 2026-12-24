using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private GogArchiveIgnoredInventory? _ignoredInventory;
    private IgnoredRow[] _allIgnoredRows = [];
    private IReadOnlyList<IgnoredRow> _visibleIgnoredRows = [];
    private HashSet<IgnoredRow> _visibleIgnoredSet = [];
    private readonly HashSet<IgnoredRow> _selectedIgnoredRows = [];
    private string _ignoredSearch = "", _ignoredStatus = "";
    private bool _missingIgnoresOnly, _ignoredDescending, _ignoredSelectionBatch;
    private string _ignoredSort = "Name";
    private int? _knownIgnoreCount;
    private string? _knownIgnoreRoot;
    private string? _knownIgnoreArchive;

    public bool IsIgnoredPage => SelectedArchiveTab == 6;
    public string IgnoredCounter => !_ignoreCountUnconfirmed && _manifest?.Status == GogArchiveManifestStatus.Ready
        ? Format("Ignored.Count", "Ignored files ({0:N0} entries)", _manifest.IgnoredImports.Length)
        : _knownIgnoreRoot == Root && _knownIgnoreCount is { } count
            ? Format("Ignored.LastCount", "Ignored files (last known: {0:N0} entries)", count)
            : IgnoredText("UnknownCount", "Ignored files (unknown)");
    public string IgnoredStatus { get => _ignoredStatus; private set => SetProperty(ref _ignoredStatus, value); }
    public string IgnoredSearch
    {
        get => _ignoredSearch;
        set { if (SetProperty(ref _ignoredSearch, value ?? "")) FilterIgnoredRows(); }
    }
    public bool MissingIgnoresOnly
    {
        get => _missingIgnoresOnly;
        set { if (SetProperty(ref _missingIgnoresOnly, value)) FilterIgnoredRows(); }
    }
    public IReadOnlyList<IgnoredRow> VisibleIgnoredRows
    {
        get => _visibleIgnoredRows;
        private set => SetProperty(ref _visibleIgnoredRows, value);
    }
    public string IgnoredSummary => _ignoredInventory?.Manifest?.Status == GogArchiveManifestStatus.Ready
        ? Format("Ignored.Summary", "{0:N0} of {1:N0} entries · {2}", VisibleIgnoredRows.Count, _allIgnoredRows.Length,
            IgnoredVolume(VisibleIgnoredRows)) : IgnoredCounter;
    public string IgnoredNameHeader => IgnoredHeader("Name", GogArchiveStrings.IgnoredName);
    public string IgnoredFolderHeader => IgnoredHeader("Folder", GogArchiveStrings.IgnoredFolder);
    public string IgnoredSizeHeader => IgnoredHeader("Size", GogArchiveStrings.IgnoredSize);
    public string IgnoredStateHeader => IgnoredHeader("State", GogArchiveStrings.IgnoredState);
    private string IgnoredHeader(string column, string title) => _ignoredSort == column
        ? title + (_ignoredDescending ? " ↓" : " ↑") : title;

    public string IgnoredSelectionSummary => _ignoredInventory?.Manifest?.Status == GogArchiveManifestStatus.Ready
        ? Format("Ignored.Selection", "{0:N0} selected · {1}", _selectedIgnoredRows.Count, IgnoredVolume(_selectedIgnoredRows)) : "";
    public ImportColumnLayout IgnoredColumns { get; } = new()
    {
        Installer = new(350, GridUnitType.Star), Folder = new(310, GridUnitType.Star),
        Kind = new(115, GridUnitType.Star), Status = new(165, GridUnitType.Star)
    };

    public IAsyncRelayCommand OpenIgnoredInventory { get; private set; } = null!;
    public IAsyncRelayCommand RefreshIgnoredInventory { get; private set; } = null!;
    public IAsyncRelayCommand ReleaseIgnoredSelection { get; private set; } = null!;
    public IAsyncRelayCommand OpenIgnoredFolder { get; private set; } = null!;
    public IAsyncRelayCommand IgnoreArchiveFinding { get; private set; } = null!;
    public IAsyncRelayCommand IgnoreProductFinding { get; private set; } = null!;
    public IAsyncRelayCommand TransferIgnoredSelection { get; private set; } = null!;
    public IAsyncRelayCommand TransferArchiveFinding { get; private set; } = null!;
    public IAsyncRelayCommand TransferProductFinding { get; private set; } = null!;
    private Func<string[], Task>? _transferLocal;
    internal void ConfigureLocalTransfer(Func<string[], Task> open)
    {
        _transferLocal = open;
        RefreshIgnoredCommands();
    }
    public string TransferSelectedLabel => LocalArchiveStrings.Get("TransferSelected");
    private bool CanTransferFinding(ArchiveFindingRow? row) => _transferLocal != null && CanIgnoreFinding(row);
    private bool CanTransferIgnored => _transferLocal != null && !_disposed && !IsTargetLocked && IsIgnoredPage &&
        _ignoredInventory?.Manifest?.Root != null && _selectedIgnoredRows.Count > 0 &&
        _selectedIgnoredRows.All(row => !row.Evidence.Conflict && !row.Evidence.ReceiptUncertain &&
            row.Evidence.Parts.All(part => part.Stamp != null && part.Links == 1));

    private async Task TransferFindingAsync(ArchiveFindingRow? row)
    {
        if (!CanTransferFinding(row) || row?.Finding is not { } finding || _manifest?.Root is not { } root) return;
        var paths = (finding.Installer?.Parts ?? [finding.Path]).Select(path => Path.Combine(root, path)).ToArray();
        await _transferLocal!(paths);
    }

    private async Task TransferIgnoredAsync()
    {
        if (!CanTransferIgnored || _ignoredInventory?.Manifest?.Root is not { } root) return;
        var paths = _selectedIgnoredRows.SelectMany(row => row.Evidence.Entry.Files.Select(name =>
            Path.Combine(root, row.Evidence.Entry.Directory, name))).Distinct(StringComparer.Ordinal).ToArray();
        var entries = await Task.Run(() => paths.Where(Retromind.Services.LocalArchive.LocalArchiveZip.IsInstaller).ToArray());
        if (_disposed || !CanTransferIgnored || _ignoredInventory?.Manifest?.Root != root ||
            !paths.ToHashSet(StringComparer.Ordinal).SetEquals(_selectedIgnoredRows.SelectMany(row => row.Evidence.Entry.Files.Select(name =>
                Path.Combine(root, row.Evidence.Entry.Directory, name))))) return;
        if (entries.Length > 1)
        {
            IgnoredStatus = LocalArchiveStrings.Get("SelectOneInstaller") + Environment.NewLine +
                string.Join(Environment.NewLine, entries.Select(path => Path.GetRelativePath(root, path)));
            return;
        }
        await _transferLocal!(paths);
    }

    internal async Task RefreshTransferredGogPathsAsync(IReadOnlySet<string> paths)
    {
        if (_disposed || paths.Count == 0 || _manifest is not { } previous || ConfirmedSelectionFor(Root) is not { } selection)
            return;
        try
        {
            var result = await _manifestStore.ReadAfterLocalTransferAsync(selection, CancellationToken.None);
            if (_disposed || result.Snapshot is not { } latest || latest.ArchiveId != previous.ArchiveId ||
                latest.DirectoryIdentity != previous.DirectoryIdentity || selection != ConfirmedSelectionFor(Root)) return;
            var references = previous.IgnoredImports.Where(entry => entry.Files.Any(name => paths.Contains(
                entry.Directory == "." ? name : entry.Directory + "/" + name))).Select(entry => entry.Reference).ToHashSet();
            references.UnionWith(_allImportRows.Where(row => row.Installer is { } installer &&
                installer.Files.Any(name => paths.Contains(installer.Reference.Directory == "." ? name :
                    installer.Reference.Directory + "/" + name))).Select(row => row.Installer!.Reference));
            var reloadIgnored = IsIgnoredPage && !ApplyTransferredIgnoredRows(previous, latest, paths);
            await ApplyIgnoredMutationAsync(previous, result, references, true, paths);
            if (reloadIgnored)
                await LoadIgnoredInventoryAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            OverviewStatus = LocalArchiveStrings.Get("RegisteredRefresh");
        }
    }
    private bool ApplyTransferredIgnoredRows(GogArchiveManifestSnapshot previous, GogArchiveManifestSnapshot latest,
        IReadOnlySet<string> paths)
    {
        if (_ignoredInventory is not { Manifest: { } observed } inventory ||
            observed.ArchiveId != previous.ArchiveId || observed.PrimaryIdentity != previous.PrimaryIdentity)
            return false;
        var rows = inventory.Rows.Select(row =>
        {
            var members = row.Entry.Files.Where(name => !paths.Contains(
                row.Entry.Directory == "." ? name : row.Entry.Directory + "/" + name)).ToImmutableArray();
            return row with { Entry = row.Entry with { Files = members },
                Parts = row.Parts.Where(part => members.Contains(part.Name, StringComparer.Ordinal)).ToArray() };
        }).Where(row => !row.Entry.Files.IsEmpty).ToDictionary(row => row.Entry.Reference);
        if (rows.Count != latest.IgnoredImports.Length || latest.IgnoredImports.Any(entry =>
            !rows.TryGetValue(entry.Reference, out var row) || !row.Entry.Files.SequenceEqual(entry.Files)))
            return false;
        var selected = _selectedIgnoredRows.Select(row => row.Evidence.Entry.Reference).ToHashSet();
        SetIgnoredInventory(new(inventory.Status, latest, latest.IgnoredImports.Select(entry => rows[entry.Reference]).ToArray()));
        SetIgnoredSelection(_allIgnoredRows.Where(row => selected.Contains(row.Evidence.Entry.Reference)));
        IgnoredStatus = LocalArchiveStrings.Get("Registered");
        return true;
    }

    public IRelayCommand SelectAllIgnored { get; private set; } = null!;
    public IRelayCommand ClearIgnoredSelection { get; private set; } = null!;
    public IRelayCommand<string> SortIgnored { get; private set; } = null!;
    public bool CanIgnoreArchiveFinding => IsIgnorableFinding(SelectedArchiveFinding);
    public bool CanIgnoreProductFinding => IsIgnorableFinding(SelectedProductFinding);

    private static string IgnoredText(string key, string fallback) => GogArchiveStrings.Get("Ignored." + key, fallback);

    private void ConfigureIgnoredInventory()
    {
        OpenIgnoredInventory = new AsyncRelayCommand(async ct =>
        {
            if (_disposed || IsTargetLocked) return;
            SelectedArchiveTab = 6;
            await LoadIgnoredInventoryAsync(ct);
        }, () => !_disposed && !IsTargetLocked);
        RefreshIgnoredInventory = new AsyncRelayCommand(async ct =>
        {
            if (_disposed || IsTargetLocked || !IsIgnoredPage) return;
            if ((_ignoreCountUnconfirmed || _manifest?.Status != GogArchiveManifestStatus.Ready) && LoadAssignments.CanExecute(null))
                await LoadAssignments.ExecuteAsync(null);
            if (!ct.IsCancellationRequested && !_disposed && IsIgnoredPage) await LoadIgnoredInventoryAsync(ct);
        }, () => !_disposed && !IsTargetLocked && IsIgnoredPage);
        ReleaseIgnoredSelection = new AsyncRelayCommand(ReleaseIgnoredSelectionAsync,
            () => !_disposed && !IsTargetLocked && IsIgnoredPage && _ignoredInventory?.Manifest is { Status: GogArchiveManifestStatus.Ready } &&
                _selectedIgnoredRows.Count != 0 && ConfirmedSelectionFor(Root) != null);
        OpenIgnoredFolder = new AsyncRelayCommand(OpenIgnoredFolderAsync,
            () => !_disposed && !IsTargetLocked && _openFolder != null && _selectedIgnoredRows.Count == 1 &&
                _selectedIgnoredRows.First().Evidence.Directory != null);
        SelectAllIgnored = new RelayCommand(() => SetIgnoredSelection(VisibleIgnoredRows),
            () => !IsTargetLocked && VisibleIgnoredRows.Count > 0);
        ClearIgnoredSelection = new RelayCommand(() => SetIgnoredSelection([]), () => !IsTargetLocked && _selectedIgnoredRows.Count != 0);
        SortIgnored = new RelayCommand<string>(column =>
        {
            if (column == null) return;
            _ignoredDescending = _ignoredSort == column && !_ignoredDescending;
            _ignoredSort = column;
            OnPropertyChanged(nameof(IgnoredNameHeader));
            OnPropertyChanged(nameof(IgnoredFolderHeader));
            OnPropertyChanged(nameof(IgnoredSizeHeader));
            OnPropertyChanged(nameof(IgnoredStateHeader));
            FilterIgnoredRows();
        }, _ => !IsTargetLocked);
        TransferIgnoredSelection = new AsyncRelayCommand(TransferIgnoredAsync, () => CanTransferIgnored);
        TransferArchiveFinding = new AsyncRelayCommand(() => TransferFindingAsync(SelectedArchiveFinding), () => CanTransferFinding(SelectedArchiveFinding));
        TransferProductFinding = new AsyncRelayCommand(() => TransferFindingAsync(SelectedProductFinding), () => CanTransferFinding(SelectedProductFinding));
        IgnoreArchiveFinding = new AsyncRelayCommand(ct => IgnoreFindingAsync(SelectedArchiveFinding, ct), () => CanIgnoreFinding(SelectedArchiveFinding));
        IgnoreProductFinding = new AsyncRelayCommand(ct => IgnoreFindingAsync(SelectedProductFinding, ct), () => CanIgnoreFinding(SelectedProductFinding));
    }

    private void RefreshIgnoredCounter()
    {
        if (_knownIgnoreRoot != Root || _manifest?.ArchiveId is { } id && _knownIgnoreArchive != id)
        {
            _knownIgnoreCount = null;
            _knownIgnoreRoot = Root;
        }
        if (_manifest is { Status: GogArchiveManifestStatus.Ready } current)
        {
            _ignoreCountUnconfirmed = false;
            _knownIgnoreArchive = current.ArchiveId;
            _knownIgnoreCount = current.IgnoredImports.Length;
        }
        OnPropertyChanged(nameof(IgnoredCounter));
        if (_ignoredInventory == null) OnPropertyChanged(nameof(IgnoredSummary));
    }

    private void RefreshIgnoredCommands()
    {
        OpenIgnoredInventory?.NotifyCanExecuteChanged();
        RefreshIgnoredInventory?.NotifyCanExecuteChanged();
        ReleaseIgnoredSelection?.NotifyCanExecuteChanged();
        OpenIgnoredFolder?.NotifyCanExecuteChanged();
        SelectAllIgnored?.NotifyCanExecuteChanged();
        ClearIgnoredSelection?.NotifyCanExecuteChanged();
        SortIgnored?.NotifyCanExecuteChanged();
        IgnoreArchiveFinding?.NotifyCanExecuteChanged();
        IgnoreProductFinding?.NotifyCanExecuteChanged();
        TransferIgnoredSelection?.NotifyCanExecuteChanged();
        TransferArchiveFinding?.NotifyCanExecuteChanged();
        TransferProductFinding?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanIgnoreArchiveFinding));
        OnPropertyChanged(nameof(CanIgnoreProductFinding));
        BackToArchive?.NotifyCanExecuteChanged();
    }

    private async Task LoadIgnoredInventoryAsync(CancellationToken ct)
    {
        if (_disposed || IsTargetLocked || !IsIgnoredPage) return;
        var root = Root;
        var settings = ConfirmedSelectionFor(root);
        IsPackageBusy = true;
        try
        {
            IgnoredStatus = IgnoredText("Loading", "Reading ignored file observations…");
            SetIgnoredInventory(null);
            if (settings == null)
            {
                IgnoredStatus = IgnoredText("Unavailable", "The confirmed GOG archive is unavailable.");
                return;
            }
            var expected = _manifest?.Status == GogArchiveManifestStatus.Ready ? _manifest : null;
            var result = await _manifestStore.ReadIgnoredInventoryAsync(settings, expected,
                _storedChecks.Local?.History.Observation ?? _lastLocalCheck?.Observation, ct);
            if (_disposed || root != Root || settings != ConfirmedSelectionFor(root) || !IsIgnoredPage) return;
            SetIgnoredInventory(result);
            if (result.Manifest is { Status: GogArchiveManifestStatus.Ready } current)
            {
                _ignoreCountUnconfirmed = false;
                if (expected == null)
                {
                    _knownIgnoreRoot = root;
                    _knownIgnoreArchive = current.ArchiveId;
                    _knownIgnoreCount = current.IgnoredImports.Length;
                }
                OnPropertyChanged(nameof(IgnoredCounter));
            }
            else if (result.Status is GogArchiveLocalStatus.Unavailable or GogArchiveLocalStatus.Changed)
            {
                _ignoreCountUnconfirmed = true;
                OnPropertyChanged(nameof(IgnoredCounter));
            }
            OnPropertyChanged(nameof(IgnoredSummary));
            IgnoredStatus = result.Status switch
            {
                GogArchiveLocalStatus.Complete => result.Rows.Length == 0 ? IgnoredText("Empty", "No ignored entries.") : "",
                GogArchiveLocalStatus.Partial => IgnoredText("PartialRead", "Some paths could not be verified."),
                GogArchiveLocalStatus.Busy => IgnoredText("Busy", "The archive is being changed. Refresh when it is available."),
                GogArchiveLocalStatus.Unavailable when result.Manifest?.Status is GogArchiveManifestStatus.VolumeDifferent => Describe(result.Manifest),
                GogArchiveLocalStatus.Changed => IgnoredText("ArchiveChanged", "The archive or its manifest changed. Return to the overview and reload it."),
                _ => IgnoredText("Unavailable", "The confirmed GOG archive is unavailable.")
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { IgnoredStatus = GogArchiveStrings.Get("Cancelled", "Cancelled."); }
        finally { IsPackageBusy = false; }
    }

    private bool _ignoreCountUnconfirmed;

    private void SetIgnoredInventory(GogArchiveIgnoredInventory? inventory)
    {
        SetIgnoredSelection([]);
        _ignoredInventory = inventory;
        _allIgnoredRows = inventory?.Rows.Select(row => new IgnoredRow(row, IgnoredColumns, IgnoredMarkChanged)).ToArray() ?? [];
        FilterIgnoredRows();
    }

    private void LeaveIgnoredInventory()
    {
        SetIgnoredInventory(null);
        _selectedIgnoredRows.TrimExcess();
        IgnoredStatus = "";
    }

    private void FilterIgnoredRows()
    {
        IEnumerable<IgnoredRow> rows = _allIgnoredRows.Where(row =>
            (!MissingIgnoresOnly || row.Evidence.HasMissing) &&
            (IgnoredSearch.Length == 0 || row.Paths.Contains(IgnoredSearch, StringComparison.CurrentCultureIgnoreCase) ||
                row.Evidence.ProductTitle?.Contains(IgnoredSearch, StringComparison.CurrentCultureIgnoreCase) == true));
        IOrderedEnumerable<IgnoredRow> Order<T>(Func<IgnoredRow, T> key) =>
            _ignoredDescending ? rows.OrderByDescending(key) : rows.OrderBy(key);
        var sorted = _ignoredSort switch
        {
            "Folder" => Order(row => row.Folder),
            "Size" => rows.OrderBy(row => row.Bytes == null).ThenBy(row =>
                _ignoredDescending ? -row.Bytes.GetValueOrDefault() : row.Bytes.GetValueOrDefault()),
            "State" => Order(row => row.State),
            _ => Order(row => row.Name)
        };
        var visible = sorted.ThenBy(row => row.Paths, StringComparer.Ordinal).ToArray();
        _visibleIgnoredSet = visible.ToHashSet();
        SetIgnoredSelection(_selectedIgnoredRows.Where(_visibleIgnoredSet.Contains).ToArray());
        VisibleIgnoredRows = visible;
        OnPropertyChanged(nameof(IgnoredSummary));
        RefreshIgnoredCommands();
    }

    internal void SetIgnoredSelection(IEnumerable<IgnoredRow> rows)
    {
        var next = rows.Where(_visibleIgnoredSet.Contains).ToHashSet();
        _ignoredSelectionBatch = true;
        try
        {
            foreach (var row in _selectedIgnoredRows.Except(next).ToArray()) row.Marked = false;
            foreach (var row in next.Except(_selectedIgnoredRows).ToArray()) row.Marked = true;
            _selectedIgnoredRows.Clear();
            _selectedIgnoredRows.UnionWith(next);
        }
        finally { _ignoredSelectionBatch = false; }
        RefreshIgnoredSelection();
    }

    private void IgnoredMarkChanged(IgnoredRow row)
    {
        if (_ignoredSelectionBatch) return;
        if (row.Marked && !_visibleIgnoredSet.Contains(row))
        {
            row.Marked = false;
            return;
        }
        if (row.Marked) _selectedIgnoredRows.Add(row);
        else _selectedIgnoredRows.Remove(row);
        RefreshIgnoredSelection();
    }

    private void RefreshIgnoredSelection()
    {
        OnPropertyChanged(nameof(IgnoredSelectionSummary));
        RefreshIgnoredCommands();
    }

    private static string IgnoredVolume(IEnumerable<IgnoredRow> rows)
    {
        var files = rows.SelectMany(row => row.Evidence.Parts).ToArray();
        var known = files.Where(part => part.Stamp != null).DistinctBy(part => part.Stamp!.Value.Identity).ToArray();
        var missing = files.Count(part => part.Problem == GogArchiveIgnoredProblem.Missing);
        var unknown = files.Count(part => part.Stamp == null && part.Problem != GogArchiveIgnoredProblem.Missing);
        var size = known.Length == 0 && unknown > 0 ? IgnoredText("UnknownSize", "Unknown size") :
            FormatInstallerSize(known.Sum(part => (decimal)part.Stamp!.Value.Size), false);
        var result = Format(files.Length == 1 ? "Ignored.VolumeSingle" : "Ignored.Volume", "{0:N0} files · {1}", files.Length, size);
        if (missing > 0) result += " · " + Format(missing == 1 ? "Ignored.MissingSingle" : "Ignored.MissingCount", "{0:N0} missing", missing);
        if (unknown > 0) result += " · " + Format("Ignored.UnknownSizeCount", "{0:N0} unknown size", unknown);
        if (known.Length < files.Count(part => part.Stamp != null))
            result += " · " + IgnoredText("HardlinksCountedOnce", "Shared inodes counted once");
        return result;
    }

    private async Task ReleaseIgnoredSelectionAsync(CancellationToken ct)
    {
        if (_disposed || IsTargetLocked || !IsIgnoredPage || _ignoredInventory?.Manifest is not { } expected ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        var selected = VisibleIgnoredRows.Where(row => row.Marked).ToArray();
        if (selected.Length == 0) return;
        var evidence = selected.Select(row => row.Evidence).ToArray();
        IsPackageBusy = true;
        try
        {
            if (!await _confirm(Format("Ignored.ReleaseConfirm",
                    "Remove the selected {0:N0} ignore entries ({1:N0} file paths)?\n\nThe files remain in place and may be detected by the next import check.",
                    selected.Length, evidence.Sum(row => row.Parts.Length))) || ct.IsCancellationRequested || _disposed ||
                    settings != ConfirmedSelectionFor(Root) || _ignoredInventory?.Manifest != expected)
                return;
            var result = await _manifestStore.ChangeImportIgnoresAsync(settings, expected,
                evidence.Select(row => row.Entry.Reference), true, null, ct, evidence);
            if (_disposed || settings != ConfirmedSelectionFor(Root)) return;
            if (result is not { Status: GogArchiveManifestWriteStatus.Saved, Snapshot: { } latest })
            {
                IgnoredStatus = DescribeIgnoreWrite(result);
                if (result.Status is GogArchiveManifestWriteStatus.Stale or GogArchiveManifestWriteStatus.Uncertain)
                {
                    _ignoreCountUnconfirmed = true;
                    OnPropertyChanged(nameof(IgnoredCounter));
                }
                return;
            }
            var removed = evidence.Select(row => row.Entry.Reference).ToHashSet();
            // The observations of unselected entries remain valid for presentation. Each
            // subsequent write revalidates the selected entries against the disk.
            SetIgnoredInventory(new(_ignoredInventory.Status, latest,
                _ignoredInventory.Rows.Where(row => !removed.Contains(row.Entry.Reference)).ToArray()));
            await ApplyIgnoredMutationAsync(expected, result, removed, true);
            IgnoredStatus = Format("Ignored.Released", "Removed {0:N0} ignore entries.", selected.Length);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { IgnoredStatus = GogArchiveStrings.Get("Cancelled", "Cancelled."); }
        finally { IsPackageBusy = false; }
    }

    private async Task OpenIgnoredFolderAsync(CancellationToken ct)
    {
        if (_disposed || IsTargetLocked || !IsIgnoredPage || _ignoredInventory?.Manifest is not { } expected || _selectedIgnoredRows.Count != 1 ||
            ConfirmedSelectionFor(Root) is not { } settings || _openFolder == null) return;
        var entry = _selectedIgnoredRows.First().Evidence.Entry;
        try
        {
            var folder = await _manifestStore.ResolveIgnoredFolderAsync(settings, expected, entry.Reference, ct);
            if (_disposed || !IsIgnoredPage || ct.IsCancellationRequested || settings != ConfirmedSelectionFor(Root)) return;
            if (folder != null && await _openFolder(folder, ct)) return;
            IgnoredStatus = GogArchiveStrings.Get("OpenArchiveFolderUnavailable", "The archive folder is unavailable.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { IgnoredStatus = IgnoredText("Unavailable", "The confirmed GOG archive is unavailable."); }
    }

    private static bool IsIgnorableFinding(ArchiveFindingRow? row) =>
        row?.Finding is { Kind: GogArchiveLocalFindingKind.InstallerCandidate, Installer: not { HasExplicitBinding: true } };
    private bool CanIgnoreFinding(ArchiveFindingRow? row) => IsIgnorableFinding(row) && CanEditFolderAssignments;

    private async Task IgnoreFindingAsync(ArchiveFindingRow? row, CancellationToken ct)
    {
        if (!CanIgnoreFinding(row) || row?.Finding is not { } finding || _manifest is not { } expected ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        IsPackageBusy = true;
        try
        {
            var reference = ReferenceForFinding(finding);
            var preview = await _inventory.PreviewImportAsync(_manifestStore, settings, ct: ct, localIgnore: reference);
            if (_disposed || settings != ConfirmedSelectionFor(Root) || _manifest != expected) return;
            if (preview.Rows.SingleOrDefault() is not { } candidate || !GogArchiveManifestStore.CanIgnoreImportRow(candidate) ||
                candidate.Installer is not { PartIdentities: not null } installer)
            {
                OverviewStatus = IgnoredText("FindingBlocked", "The installer set could not be safely identified or is already registered.");
                return;
            }
            var paths = string.Join(Environment.NewLine, installer.Files.Select(name =>
                installer.Reference.Directory == "." ? name : installer.Reference.Directory + "/" + name));
            if (!await _confirm(Format("Ignored.AddConfirm",
                    "Ignore this installer set during future GOG import checks?\n\n{0}\n\nThe files and existing assignments remain in place.", paths)) ||
                ct.IsCancellationRequested || _disposed || settings != ConfirmedSelectionFor(Root) || _manifest != expected) return;
            var result = await _manifestStore.ChangeImportIgnoresAsync(settings, expected, [installer.Reference], false, preview, ct);
            if (_disposed || settings != ConfirmedSelectionFor(Root)) return;
            if (result.Status == GogArchiveManifestWriteStatus.Saved && result.Snapshot != null)
            {
                await ApplyIgnoredMutationAsync(expected, result, new HashSet<GogArchiveInstallerReference> { installer.Reference }, false);
                OverviewStatus = IgnoredText("Added", "Installer set ignored.");
            }
            else OverviewStatus = DescribeIgnoreWrite(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { OverviewStatus = GogArchiveStrings.Get("Cancelled", "Cancelled."); }
        finally { IsPackageBusy = false; }
    }

    private static string DescribeIgnoreWrite(GogArchiveManifestWriteResult result) =>
        GogArchiveStrings.Get("Write." + result.Status, result.Status.ToString()) +
        (result.StorageFailure is { } failure ? " · " + GogArchiveVolume.Message(failure) : "");

    public sealed class IgnoredRow : ViewModelBase
    {
        private readonly Action<IgnoredRow> _changed;
        internal IgnoredRow(GogArchiveIgnoredRow evidence, ImportColumnLayout columns, Action<IgnoredRow> changed)
        {
            Evidence = evidence;
            Columns = columns;
            _changed = changed;
            Name = string.Join(Environment.NewLine, evidence.Entry.Files);
            Paths = string.Join(Environment.NewLine, evidence.Entry.Files.Select(name =>
                evidence.Entry.Directory == "." ? name : evidence.Entry.Directory + "/" + name));
            Bytes = evidence.Parts.Any(part => part.Stamp != null) &&
                evidence.Parts.All(part => part.Stamp != null || part.Problem == GogArchiveIgnoredProblem.Missing)
                ? evidence.Parts.Where(part => part.Stamp != null).DistinctBy(part => part.Stamp!.Value.Identity)
                    .Sum(part => (decimal)part.Stamp!.Value.Size) : null;
        }
        private bool _marked;
        internal GogArchiveIgnoredRow Evidence { get; }
        public ImportColumnLayout Columns { get; }
        public string Name { get; }
        public string Folder => Evidence.Entry.Directory;
        public string Paths { get; }
        internal decimal? Bytes { get; }
        public string Size => Evidence.Parts.All(part => part.Problem == GogArchiveIgnoredProblem.Missing) ? "—" :
            Bytes is { } bytes ? FormatInstallerSize(bytes, false) : IgnoredText("UnknownSize", "Unknown size");
        public string State => IgnoredText("State." + Evidence.State, Evidence.State.ToString());
        public string Details => string.Join(Environment.NewLine, Evidence.Parts.Select(part =>
            part.Name + " · " + IgnoredText("Problem." + part.Problem, part.Problem.ToString()))) +
            (Evidence.ReceiptUncertain ? Environment.NewLine + IgnoredText("ReceiptUncertain", "Package metadata could not be verified.") : "") +
            (Evidence.ProductTitle is { } title ? Environment.NewLine + Format("Ignored.RegisteredProduct", "Registered product: {0}", title) : "");
        public bool Marked
        {
            get => _marked;
            set { if (SetProperty(ref _marked, value)) _changed(this); }
        }
    }
}
