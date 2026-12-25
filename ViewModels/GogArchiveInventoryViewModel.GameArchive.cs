using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using static Retromind.ViewModels.DesktopItchWorkflow;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private ItchArchiveStore? _itchArchiveStore;
    private CancellationTokenSource? _itchArchiveLoad;
    private IReadOnlyList<ItchArchivePackageRow> _itchPackages = [];
    private (string? Path, Guid? Id, ulong Inode, string? FileSystem) _itchTarget;
    private IReadOnlyList<OverviewProductRow> _lastGogProducts = [];
    private ILookup<string, OverviewProductRow> _lastGogFamilies = Array.Empty<OverviewProductRow>().ToLookup(row => row.FamilyId);
    private string? _lastGogRoot;
    private int _matchingHistoricalGogProducts;
    private IReadOnlyList<GameArchiveRow> _gameArchiveRows = [];
    private GameArchiveRow? _selectedGameArchiveRow;
    private ItchArchivePackageRow? _selectedItchPackage;
    private OverviewFilter? _archiveSourceFilter;
    private bool _changingGameArchiveRows, _itchConnected, _itchLoading;
    private string _itchStatus = "";

    public ImportColumnLayout GameArchiveColumns { get; } = new()
    {
        Installer = new(2.33, GridUnitType.Star), Folder = new(1.05, GridUnitType.Star),
        Kind = new(1.12, GridUnitType.Star), Product = new(0.9, GridUnitType.Star),
        Updates = new(1.25, GridUnitType.Star), Status = new(1.25, GridUnitType.Star)
    };

    public IReadOnlyList<OverviewFilter> ArchiveSourceOptions { get; } =
    [
        new(null, GameArchiveStrings.Get("AllSources", "All sources")),
        new(nameof(GameArchiveSource.Gog), "GOG"), new(nameof(GameArchiveSource.Itch), "itch.io"),
        new(nameof(GameArchiveSource.Local), GameArchiveStrings.Get("Local", "Local"))
    ];

    public OverviewFilter? ArchiveSourceFilter
    {
        get => _archiveSourceFilter;
        set => SetArchiveFilter(ref _archiveSourceFilter, value);
    }

    private bool IncludesSource(GameArchiveSource source) =>
        ArchiveSourceFilter?.Key is not { } key || key == source.ToString();

    public IReadOnlyList<GameArchiveRow> GameArchiveRows
    {
        get => _gameArchiveRows;
        private set => SetProperty(ref _gameArchiveRows, value);
    }

    public GameArchiveRow? SelectedGameArchiveRow
    {
        get => _selectedGameArchiveRow;
        set
        {
            if (_changingGameArchiveRows || value != null && !GameArchiveRows.Contains(value) ||
                !SetProperty(ref _selectedGameArchiveRow, value))
                return;
            SelectedArchiveRow = value?.Gog;
            var prior = SelectedItchPackage?.Key;
            OnPropertyChanged(nameof(SelectedItchPackages));
            SelectedItchPackage = SelectedItchPackages.FirstOrDefault(package => package.Key == prior) ??
                SelectedItchPackages.FirstOrDefault(package => package.Entry.Available) ?? SelectedItchPackages.FirstOrDefault();
            OnPropertyChanged(nameof(ShowGogDetails));
            OnPropertyChanged(nameof(ShowGogGroupDetails));
            OnPropertyChanged(nameof(ShowItchDetails));
            OnPropertyChanged(nameof(ShowHistoricalGogDetails));
            OnPropertyChanged(nameof(SelectedItchSize));
            OnPropertyChanged(nameof(ShowLocalDetails));
            OnPropertyChanged(nameof(SelectedLocalPackages));
            OnPropertyChanged(nameof(SelectedLocalSize));
            var selected = SelectedLocalPackage?.Key;
            SelectedLocalPackage = SelectedLocalPackages.FirstOrDefault(package => package.Key == selected) ??
                SelectedLocalPackages.FirstOrDefault();
            RefreshGameLinkPresentation();
            RefreshLocalCommands();
            PrepareRemoval();
        }
    }

    public bool ShowGogDetails => SelectedGameArchiveRow?.Gog is { Product.Registered: true };
    public bool ShowGogGroupDetails => SelectedGameArchiveRow?.GogGroup is { Product.Registered: false };
    public bool ShowItchDetails => SelectedGameArchiveRow?.Key.Source == GameArchiveSource.Itch;
    public bool ShowHistoricalGogDetails =>
        SelectedGameArchiveRow is { Historical: true, GogGroup.Product.Registered: true };
    public IReadOnlyList<ItchArchivePackageRow> SelectedItchPackages => SelectedGameArchiveRow?.Packages ?? [];
    public ItchArchivePackageRow? SelectedItchPackage
    {
        get => _selectedItchPackage;
        set
        {
            if (value != null && !SelectedItchPackages.Contains(value)) return;
            if (SetProperty(ref _selectedItchPackage, value))
            {
                ItchVersionInput = value?.Entry.ManualVersion;
                OnPropertyChanged(nameof(ItchVersionFallback));
                RefreshItchCommands();
            }
        }
    }

    public string SelectedItchSize
    {
        get
        {
            var bytes = SelectedItchPackages.Where(package => !SelectedGameArchiveRow!.Historical && package.Entry.Available)
                .Aggregate(0L, (total, package) => StoreDiskSpaceHelper.SaturatingAdd(total, package.Entry.Receipt.Length));
            if (bytes == 0) return "–";
            var size = GogInstallSpaceService.FormatByteSize(bytes);
            return SelectedItchPackages.All(package => package.Entry.Available) ? size :
                string.Format(GameArchiveStrings.Get("AtLeast", "At least {0}"), size);
        }
    }

    public string? SharedArchivePath => _settings().GameArchiveRoot is { } root
        && StoreInstallPathHelper.TryResolveStoredPath(root, out var path) ? path : null;
    public string GogArchiveConnection => "GOG · " + (ShowArchiveTable ? SharedArchivePath != null
        ? GameArchiveStrings.Get("Configuration.AvailableShort", "Available") : ArchivePathForDisplay :
        (_archiveOverviewLoaded ? GogConnectionText : GameArchiveStrings.Get("Loading", "Loading…")));
    private string GogConnectionText => _overview is { RequiresRecovery: true }
        ? GameArchiveStrings.Get("RecoveryRequired", "Archive recovery required") : _overview?.Manifest.Status switch
    {
        GogArchiveManifestStatus.VolumeMissing or GogArchiveManifestStatus.VolumeDifferent or GogArchiveManifestStatus.Unavailable =>
            GameArchiveStrings.Get("NotConnected", "Not connected"),
        GogArchiveManifestStatus.Unconfirmed => GameArchiveStrings.Get("NotConfigured", "Not configured"),
        GogArchiveManifestStatus.Missing => GameArchiveStrings.Get("ManifestMissing", "Archive manifest missing"),
        _ => ArchiveSetupError
    };
    public string GogArchiveConnectionDetails => ShowArchiveTable ? ArchivePathForDisplay :
        string.Join(Environment.NewLine, ArchivePathForDisplay, ArchiveSetupError,
            _overview is { Manifest.Status: GogArchiveManifestStatus.Missing, RequiresRecovery: false }
                ? GameArchiveStrings.Get("CheckMissingManifest", "Check the local archive or open GOG recovery to look for existing receipts.")
                : ArchiveSetupNotice);
    public bool HasItchArchiveActions => _itchArchiveStore != null;
    public string ItchArchiveConnection => "itch.io · " + (_itchLoading ? GameArchiveStrings.Get("Loading", "Loading…") : _itchStatus);
    public string ItchArchiveConnectionDetails => string.Join(Environment.NewLine, ItchArchiveConnection,
        StoreInstallPathHelper.TryResolveStoredPath(_itchTarget.Path, out var path) ? path : _itchTarget.Path);
    public bool GameArchiveEmpty => _archiveOverviewLoaded && !_itchLoading && !_localLoading && GameArchiveRows.Count == 0;
    private bool CanActOnItchPackage => _itchConnected && !IsTargetLocked &&
        SelectedGameArchiveRow is { Key.Source: GameArchiveSource.Itch, Historical: false } &&
        SelectedItchPackage is { Entry.Available: true } selected && selected.Entry.Catalog?.Manifest.Removal == null;

    public IAsyncRelayCommand OpenGameArchiveSettings { get; }
    public IAsyncRelayCommand DownloadItchArchive { get; private set; } = null!;
    public IAsyncRelayCommand ImportItchArchive { get; private set; } = null!;
    public bool IsManualItchPackage => SelectedItchPackage?.Entry.Receipt.Origin == ItchArchiveOrigin.Manual;
    public string ItchCleanupHint
    {
        get
        {
            if (SelectedItchPackage is not { Entry: var entry } || SelectedGameArchiveRow?.Historical != false) return string.Empty;
            if (entry.Receipt.Origin == ItchArchiveOrigin.Manual)
                return GameArchiveStrings.Get("ItchCleanup.Manual", "This package was added manually.");
            if (_settings().ConfirmedItchCleanupConsent == null) return string.Empty;
            if (entry.Catalog?.Manifest.Cleanup?.Values.Any(pending => pending.Previous == entry.Receipt.Generation) == true)
                return string.IsNullOrEmpty(RemovalHint) ? GameArchiveStrings.Get("ItchCleanup.Pending", "This package is waiting for safe removal.") : string.Empty;
            var variant = ItchArchiveVariant.From(entry);
            var siblings = SelectedItchPackages.Select(package => package.Entry).Where(other => other.Receipt.Generation != entry.Receipt.Generation &&
                ItchArchiveVariant.From(other) == variant).ToArray();
            if (siblings.Any(other => entry.Receipt.Origin != ItchArchiveOrigin.Wharf ||
                ItchArchiveUpdate.Compare(entry, new(other.Observation?.BuildId ?? other.Receipt.BuildId,
                    other.Observation?.Evidence.Offer ?? other.Receipt.Evidence.Offer, null)).Reason is
                    ItchArchiveUpdateReason.UnknownBuildOrder or ItchArchiveUpdateReason.ConflictingBuild or ItchArchiveUpdateReason.NewBuildVersionConflict))
                return GameArchiveStrings.Get("ItchCleanup.Unclear", "These versions are kept because the version order is uncertain.");
            return string.Empty;
        }
    }
    private string? _itchVersionInput;
    public string? ItchVersionInput
    {
        get => _itchVersionInput;
        set { if (SetProperty(ref _itchVersionInput, value)) SaveItchVersion?.NotifyCanExecuteChanged(); }
    }
    public string ItchVersionFallback => GameArchiveStrings.FormatItchVersion(null,
        SelectedItchPackage?.Entry.ProviderVersion, SelectedItchPackage?.Entry.DisplayBuild);
    public IAsyncRelayCommand SaveItchVersion { get; private set; } = null!;
    public IAsyncRelayCommand EditItchAssociation { get; private set; } = null!;
    public IAsyncRelayCommand InstallItchArchive { get; private set; } = null!;
    public IAsyncRelayCommand OpenItchArchiveFolder { get; private set; } = null!;
    public IAsyncRelayCommand ReloadGameArchive { get; private set; } = null!;
    public IAsyncRelayCommand CheckGameArchive { get; private set; } = null!;
    public IAsyncRelayCommand ReviewGogCleanup { get; private set; } = null!;

    private void ConfigureGameArchive(ItchArchiveStore? store, Func<ArchiveAction, ItchArchiveStore.Entry?, Task>? itchio,
        Func<string, Task>? showError)
    {
        _itchArchiveStore = store;
        _itchStatus = GameArchiveStrings.Get("NotConfigured", "Not configured");
        var savedWidths = _profileSettings?.GogArchiveOverviewColumnWidths;
        if (savedWidths is [var title, var platform, var version, var status])
            savedWidths = [title * 0.88, 0.12, platform * 0.88, version * 0.88, status * 0.44, status * 0.44];
        GameArchiveColumns.Restore(savedWidths, includeFolder: false, gameArchive: true);

        DownloadItchArchive = new AsyncRelayCommand(() => RunItch(ArchiveAction.Download), CanManageItch);
        ImportItchArchive = new AsyncRelayCommand(() => RunItch(ArchiveAction.Import), CanManageItch);
        EditItchAssociation = new AsyncRelayCommand(() => RunSelectedItch(ArchiveAction.Associate),
            () => itchio != null && CanManageItch() && IsManualItchPackage &&
                SelectedGameArchiveRow is { Historical: false } && SelectedItchPackage?.Entry.Catalog?.Manifest.Removal == null);
        SaveItchVersion = new AsyncRelayCommand(async () =>
        {
            if (store == null || SelectedItchPackage is not { } package) return;
            var settings = _settings();
            var version = ItchVersionInput;
            IsPackageBusy = true;
            try
            {
                await RemovalReady;
                var catalog = await Task.Run(() => store.SetVersion(settings, package.Entry, version));
                if (_disposed || SettingsTarget(_settings()) != SettingsTarget(settings)) return;
                ItchVersionChanged?.Invoke(package.Entry, package.Entry with { Catalog = catalog });
                // The metadata write changes the manifest stamp but does not touch any payload.
                var associationsChanged = _itchPackages.Any(row =>
                {
                    var updated = row.Entry with { Catalog = catalog };
                    return updated.Association != row.Entry.Association || updated.Observation != row.Entry.Observation;
                });
                if (associationsChanged || catalog.Manifest.Packages.Length != _itchPackages.Count ||
                    !catalog.Manifest.Packages.Select(receipt => receipt.Generation).ToHashSet().SetEquals(
                        _itchPackages.Select(row => row.Entry.Receipt.Generation)))
                {
                    await RefreshItchArchiveAsync();
                }
                else
                {
                    foreach (var row in _itchPackages)
                        if (row.UpdateCatalog(catalog)) _itchRows.Remove(row.Key.Product);
                    foreach (var row in GameArchiveRows.Where(row => row.Key.Source == GameArchiveSource.Itch &&
                        row.Packages.Any(candidate => candidate.Entry.Receipt.Generation == package.Entry.Receipt.Generation)))
                        row.RefreshItchVersions();
                    if (ReferenceEquals(package, SelectedItchPackage))
                    {
                        ItchVersionInput = package.Entry.ManualVersion;
                        OnPropertyChanged(nameof(ItchVersionFallback));
                    }
                    ResetRemoval();
                }
            }
            catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                if (!_disposed && showError != null)
                    await showError(ex switch
                    {
                        ItchException { Failure: ItchFailure.ArchiveCapacity } => T("Downloads.Reason.ItchArchiveCapacity", "The itch.io archive has reached its package or metadata capacity."),
                        ArgumentException => GameArchiveStrings.Get("VersionInvalid", "Enter up to 200 characters without control characters."),
                        _ => GameArchiveStrings.Get("VersionSaveFailed", "The version could not be saved. Check the entry and archive connection.")
                    });
            }
            finally { IsPackageBusy = false; }
        }, () => store != null && _itchConnected && !IsTargetLocked && SelectedGameArchiveRow is { Historical: false } &&
            SelectedItchPackage is { Entry: var entry } && entry.Catalog?.Manifest.Removal == null &&
            (string.IsNullOrWhiteSpace(ItchVersionInput) ? null : ItchVersionInput.Trim()) != entry.ManualVersion);
        InstallItchArchive = new AsyncRelayCommand(() => RunSelectedItch(ArchiveAction.Install),
            () => itchio != null && CanActOnItchPackage);

        async Task RunSelectedItch(ArchiveAction action)
        {
            var selected = SelectedItchPackage;
            IsPackageBusy = true;
            try
            {
                await RemovalReady;
                if (!_disposed && ReferenceEquals(selected, SelectedItchPackage)) await RunItch(action);
            }
            finally { IsPackageBusy = false; }
        }
        OpenItchArchiveFolder = new AsyncRelayCommand(async ct =>
        {
            if (store == null || _openFolder == null || SelectedItchPackage is not { } package)
                return;
            var settings = _settings();
            try
            {
                var folder = await Task.Run(() => store.ResolvePackageFolder(settings, package.Entry), ct);
                if (!_disposed && !ct.IsCancellationRequested && ReferenceEquals(package, SelectedItchPackage) &&
                    SettingsTarget(_settings()) == SettingsTarget(settings) && await _openFolder(folder, ct))
                    return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException or ArgumentException) { }
            if (!_disposed && !ct.IsCancellationRequested && showError != null)
                await showError(GameArchiveStrings.Get("FolderUnavailable", "The package folder could not be opened."));
        }, () => store != null && _openFolder != null && CanActOnItchPackage);
        ReloadGameArchive = new AsyncRelayCommand(async () =>
        {
            RefreshLibraryGameLinks();
            await Task.WhenAll(LoadAssignments.ExecuteAsync(null), RefreshItchArchiveAsync(), LoadLocalArchiveAsync());
        },
            () => !IsTargetLocked);
        CheckGameArchive = new AsyncRelayCommand(() => Task.WhenAll(
            RunLocalArchiveCheck.CanExecute(null) ? RunLocalArchiveCheck.ExecuteAsync(null) : Task.CompletedTask,
            _itchConnected ? RefreshItchArchiveAsync() : Task.CompletedTask, LoadLocalArchiveAsync(checkStock: true)),
            () => !IsTargetLocked && (_itchConnected || _localStore != null && !_localBusy && !_localLoading || RunLocalArchiveCheck.CanExecute(null)));
        ReviewGogCleanup = new AsyncRelayCommand(async ct =>
        {
            if (ConfirmedSelectionFor(Root) is { } settings)
            {
                var root = Root;
                IsManifestBusy = true;
                try
                {
                    await _manifestStore.RefreshReviewedCleanupAsync(settings, ct);
                    await ReadOverviewAsync(settings, root, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                finally { IsManifestBusy = false; }
            }
        }, () => !IsTargetLocked && ShowArchiveTable);
        RunLocalArchiveCheck.CanExecuteChanged += (_, _) => CheckGameArchive.NotifyCanExecuteChanged();
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(IsTargetLocked))
                RefreshItchCommands();
        };

        bool CanManageItch() => itchio != null && _itchConnected && !IsTargetLocked;
        Task RunItch(ArchiveAction action) => itchio?.Invoke(action,
            action is ArchiveAction.Install or ArchiveAction.Associate ? SelectedItchPackage?.Entry : null) ?? Task.CompletedTask;
    }

    internal Task RefreshItchArchiveAsync(long gameId) => RefreshItchArchiveAsync(gameId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal async Task RefreshItchArchiveAsync(string? gameId = null)
    {
        if (_disposed || _itchArchiveStore is not { } store)
            return;
        var settings = _settings();
        var target = SettingsTarget(settings);
        if (_itchArchiveLoad != null || !_itchConnected)
            gameId = null;
        _itchArchiveLoad?.Cancel();
        using var load = new CancellationTokenSource();
        _itchArchiveLoad = load;
        if (target != _itchTarget)
        {
            _itchPackages = [];
            _itchChecks.Clear();
            _itchUpdates.Clear();
            _itchVariants.Clear();
            _itchProductGroups.Clear();
            _orderedItchProducts = [];
            _itchRows.Clear();
            _itchConnected = false;
            _itchTarget = target;
            gameId = null;
        }
        ItchProjection? prepared = null;
        ItchArchivePackageRow[]? replaced = null;
        ItchArchivePackageRow[]? added = null;
        var wasConnected = _itchConnected;
        var hadPackages = _itchPackages.Count != 0;
        var availabilityChanged = false;
        try
        {
            _itchLoading = true;
            if (gameId == null)
            {
                OnPropertyChanged(nameof(SharedArchivePath));
                OnPropertyChanged(nameof(ItchArchiveConnection));
            }
            if (target.Id == null)
            {
                _itchStatus = GameArchiveStrings.Get("NotConfigured", "Not configured");
                return;
            }
            var checkRevision = _itchChecksRevision;
            var previousContext = _itchCheckContext;
            var columns = GameArchiveColumns;
            var prepareRows = IncludesSource(GameArchiveSource.Itch) && !HasVariantFilters && LocalStatusFilter?.Key == null;
            var result = await Task.Run(() =>
            {
                var packages = store.ListProduct(settings, gameId, load.Token)
                    .Select(entry => new ItchArchivePackageRow(entry)).ToArray();
                var context = _itchUpdateProvider?.ArchiveAccountContext;
                var checks = gameId == null || previousContext != context ? store.ReadUpdateChecks(settings, context) : null;
                // Full reads create new, unattached package rows. Prepare their
                // grouping, statuses and default presentation on the same worker.
                var projection = gameId == null && checks != null
                    ? BuildItchProjection(packages, checks, true, columns, prepareRows, load.Token) : null;
                return (packages, context, checks, projection);
            }, load.Token);
            var packages = result.packages;
            if (!Current()) return;
            var catalog = packages.FirstOrDefault()?.Entry.Catalog;
            var oldAvailability = _itchPackages.Where(package => gameId == null || package.Entry.ProductKey == gameId)
                .ToDictionary(package => package.Entry.Receipt.Generation, package => package.Entry.Available);
            availabilityChanged = packages.Any(package => oldAvailability.TryGetValue(package.Entry.Receipt.Generation, out var available)
                ? available != package.Entry.Available : !package.Entry.Available);
            if (!availabilityChanged && oldAvailability.Count > packages.Length)
            {
                var currentIds = packages.Select(package => package.Entry.Receipt.Generation).ToHashSet();
                availabilityChanged = oldAvailability.Any(pair => pair.Value && !currentIds.Contains(pair.Key));
            }
            if (gameId == null) _itchPackages = packages;
            else
            {
                replaced = _itchPackages.Where(package => package.Entry.ProductKey == gameId).ToArray();
                added = packages;
                var retained = _itchPackages.Where(package => package.Entry.ProductKey != gameId).ToArray();
                if (catalog != null)
                    foreach (var package in retained)
                        if (package.UpdateCatalog(catalog)) _itchRows.Remove(package.Key.Product);
                _itchPackages = retained.Concat(packages).ToArray();
            }
            _itchStatus = SharedArchivePath != null ? _itchPackages.Count == 0 ? GameArchiveStrings.Get("Configuration.Empty", "No packages registered") :
                GameArchiveStrings.Get("Configuration.AvailableShort", "Available") :
                StoreInstallPathHelper.TryResolveStoredPath(target.Path, out var path) ? path : target.Path ?? "";
            _itchConnected = true;
            if (!wasConnected && catalog?.Manifest.Cleanup != null) _removalQueue?.RequestItchArchiveCleanup();
            if (result.checks != null)
            {
                if (checkRevision == _itchChecksRevision)
                {
                    _itchCheckContext = result.context;
                    _itchChecks = result.checks;
                    prepared = result.projection;
                }
                else if (_itchCheckContext == result.context)
                    foreach (var check in result.checks.Values)
                        _itchChecks.TryAdd(check.Variant, check);
                if (previousContext != result.context) replaced = null;
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            if (!Current()) return;
            _itchConnected = false;
            _itchStatus = ex is ItchException { Failure: ItchFailure.ArchiveMissing or ItchFailure.ArchiveChanged }
                ? GameArchiveStrings.Get("NotConnected", "Not connected")
                : GameArchiveStrings.Get("Unavailable", "Archive unavailable");
        }
        finally
        {
            if (ReferenceEquals(_itchArchiveLoad, load))
            {
                _itchArchiveLoad = null;
                _itchLoading = false;
                if (Current())
                {
                    OnPropertyChanged(nameof(SharedArchivePath));
                    OnPropertyChanged(nameof(ItchArchiveConnection));
                    OnPropertyChanged(nameof(ItchArchiveConnectionDetails));
                    if (_itchConnected && replaced != null && added != null)
                        RefreshItchProductProjection(replaced, added);
                    else
                    {
                        if (_itchConnected && prepared != null) ApplyItchProjection(prepared);
                        else RefreshItchUpdateProjection();
                        RebuildGameArchiveRows();
                    }
                    RefreshItchCommands();
                    if (availabilityChanged || !_itchConnected || !wasConnected && hadPackages)
                        ItchArchiveChanged?.Invoke(gameId);
                }
            }
        }

        bool Current() => !_disposed && !load.IsCancellationRequested && target == SettingsTarget(_settings());
    }

    private static (string? Path, Guid? Id, ulong Inode, string? FileSystem) SettingsTarget(DownloadSettings selection) =>
        (selection.EffectiveItchArchiveDirectory, selection.ItchArchiveIdentity, selection.ItchArchiveInode, selection.ItchArchiveFileSystem);

    internal void RefreshConfiguredItchArchive()
    {
        if (_itchTarget != SettingsTarget(_settings()))
            _ = RefreshItchArchiveAsync();
        else OnPropertyChanged(nameof(ItchCleanupHint));
    }

    private void RefreshItchCommands()
    {
        RefreshItchUpdateCommands();
        DownloadItchArchive?.NotifyCanExecuteChanged();
        ImportItchArchive?.NotifyCanExecuteChanged();
        InstallItchArchive?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsManualItchPackage));
        OnPropertyChanged(nameof(ItchCleanupHint));
        EditItchAssociation?.NotifyCanExecuteChanged();
        SaveItchVersion?.NotifyCanExecuteChanged();
        OpenItchArchiveFolder?.NotifyCanExecuteChanged();
        ReloadGameArchive?.NotifyCanExecuteChanged();
        CheckGameArchive?.NotifyCanExecuteChanged();
        ReviewGogCleanup?.NotifyCanExecuteChanged();
        if (ShowItchDetails) PrepareRemoval();
    }

    private int ItchArchiveProducts => _itchProductGroups.Count;
    private int ItchLocalFindings => _itchConnected ? _itchPackages.Count(package => !package.Entry.Available) : 0;

    private GameArchiveLocalState UnavailableGogState => _overview?.Manifest.Status switch
    {
        GogArchiveManifestStatus.VolumeMissing or GogArchiveManifestStatus.VolumeDifferent or GogArchiveManifestStatus.Unavailable =>
            GameArchiveLocalState.Unavailable,
        GogArchiveManifestStatus.Unconfirmed or GogArchiveManifestStatus.Missing or null => GameArchiveLocalState.Unchecked,
        _ => GameArchiveLocalState.Problem
    };

    private void RebuildGameArchiveRows(GameArchiveProductKey? desired = null, Guid? packageId = null)
    {
        var selectedGeneration = desired == null ? SelectedItchPackage?.Entry.Receipt.Generation : null;
        var priorIndex = IndexOfRow(GameArchiveRows, SelectedGameArchiveRow);
        GameArchiveProductKey? selection = desired ??
            (_itchArchiveStore == null && SelectedGameArchiveRow?.Key.Source != GameArchiveSource.Local && SelectedArchiveRow is { } gog
                ? new(GameArchiveSource.Gog, gog.Product.Id) : SelectedGameArchiveRow?.Key);
        var gogRows = new List<GameArchiveRow>();
        _matchingHistoricalGogProducts = 0;
        if (ShowArchiveTable)
        {
            _lastGogProducts = _overviewProducts;
            _lastGogFamilies = _archiveFamilies;
            _lastGogRoot = Root;
            if (IncludesSource(GameArchiveSource.Gog))
                gogRows.AddRange(ArchiveRows.Select(row => row.GameRow(GameArchiveColumns)));
        }
        else if (_lastGogRoot == Root && IncludesSource(GameArchiveSource.Gog) && CleanupFilter?.Key == null &&
            StatusFilter?.Key is null or nameof(GogArchiveUpdateStatus.Unchecked) &&
            (LocalStatusFilter?.Key == null || LocalStatusFilter.Key == UnavailableGogState.ToString()))
        {
            var search = TitleSearch.Trim();
            var matching = _lastGogProducts.Where(row => row.Registered && MatchesProductSearch(row, search) &&
                row.Variants.Any(MatchesPlatformAndLanguage)).ToArray();
            _matchingHistoricalGogProducts = matching.Length;
            gogRows.AddRange(GroupArchiveProducts(_lastGogFamilies, matching, historical: true)
                .Select(row => row.GameRow(GameArchiveColumns, historical: true)));
        }

        var itchRows = new List<GameArchiveRow>();
        if (IncludesSource(GameArchiveSource.Itch) && CleanupFilter?.Key is null or "Multiple" && LanguageFilter?.Key == null)
            foreach (var (key, group) in _orderedItchProducts)
                if (BuildItchRow(key, group) is { } row) itchRows.Add(row);

        var localRows = new List<GameArchiveRow>();
        AddLocalGameRows(localRows);
        RefreshGameLinkIndex();
        PublishGameArchiveRows(MergeArchiveRows(MergeArchiveRows(gogRows, itchRows), localRows).ToArray(),
            selection, selectedGeneration, priorIndex, packageId);
    }

    // Each provider already supplies its matching rows in the established
    // group/title order. Merge those sequences without sorting the archive again.
    private static IEnumerable<GameArchiveRow> MergeArchiveRows(IEnumerable<GameArchiveRow> first, IEnumerable<GameArchiveRow> second)
    {
        using var left = first.GetEnumerator();
        using var right = second.GetEnumerator();
        var comparer = StringComparer.CurrentCultureIgnoreCase;
        var hasLeft = left.MoveNext();
        var hasRight = right.MoveNext();
        while (hasLeft && hasRight)
        {
            if (CompareArchiveRows(left.Current, right.Current, comparer) <= 0)
            {
                yield return left.Current;
                hasLeft = left.MoveNext();
            }
            else
            {
                yield return right.Current;
                hasRight = right.MoveNext();
            }
        }
        while (hasLeft) { yield return left.Current; hasLeft = left.MoveNext(); }
        while (hasRight) { yield return right.Current; hasRight = right.MoveNext(); }
    }

    private static int CompareArchiveRows(GameArchiveRow left, GameArchiveRow right, StringComparer comparer)
    {
        var group = comparer.Compare(left.Group, right.Group);
        if (group != 0) return group;
        var source = (int)left.Key.Source - (int)right.Key.Source;
        return source != 0 ? source : StringComparer.Ordinal.Compare(left.GroupId, right.GroupId);
    }

    private readonly record struct ItchRowFilter(VariantFilters Variants, string? Local, bool Connected);
    private Dictionary<GameArchiveProductKey, (ItchRowFilter Filter, GameArchiveRow? Row)> _itchRows = [];

    private GameArchiveRow? BuildItchRow(GameArchiveProductKey key, ItchArchivePackageRow[] group)
    {
        if (!IncludesSource(GameArchiveSource.Itch) || CleanupFilter?.Key is not (null or "Multiple") || LanguageFilter?.Key != null) return null;
        var title = group[0].Entry.Receipt.Title;
        var search = TitleSearch.Trim();
        if (!title.Contains(search, StringComparison.CurrentCultureIgnoreCase) && !key.Id.Contains(search, StringComparison.Ordinal))
            return null;
        var filter = new ItchRowFilter(CurrentVariantFilters, LocalStatusFilter?.Key, _itchConnected);
        if (_itchRows.TryGetValue(key, out var cached) && cached.Filter == filter) return cached.Row;
        var result = CreateItchRow(key, group, filter, GameArchiveColumns);
        _itchRows[key] = (filter, result);
        return result;
    }

    private static GameArchiveRow? CreateItchRow(GameArchiveProductKey key, ItchArchivePackageRow[] group,
        ItchRowFilter filter, ImportColumnLayout columns)
    {
        var variants = filter.Variants;
        var packages = group.GroupBy(package => ItchArchiveVariant.From(package.Entry))
            .Where(variant => (variants.Cleanup != "Multiple" || variant.Count() > 1) &&
                (variants.Platform == null || string.Equals(variant.First().PlatformKey, variants.Platform, StringComparison.OrdinalIgnoreCase)) &&
                (variants.Status == null || variant.First().Update.Status.ToString() == variants.Status ||
                    variants.Status == nameof(GogArchiveUpdateStatus.MetadataError) && variant.First().Update.Failure != null) &&
                (filter.Local == null || ItchLocalState(variant, filter.Connected).ToString() == filter.Local))
            .SelectMany(variant => variant).ToArray();
        if (packages.Length == 0) return null;
        var state = ItchLocalState(packages, filter.Connected);
        if (!filter.Connected)
            packages = packages.Select(package => new ItchArchivePackageRow(package.Entry, historical: true)).ToArray();
        var title = group[0].Entry.Receipt.Title;
        return new(key, title, title, key.Id, columns, packages: packages,
            historical: !filter.Connected, localState: state);
    }

    private static GameArchiveLocalState ItchLocalState(IEnumerable<ItchArchivePackageRow> packages, bool connected) =>
        !connected ? GameArchiveLocalState.Unavailable :
            packages.Any(package => package.Entry.Local == ItchArchiveStore.Availability.Unassessable) ? GameArchiveLocalState.Problem :
            packages.Any(package => package.Entry.Local == ItchArchiveStore.Availability.Missing) ? GameArchiveLocalState.Incomplete : GameArchiveLocalState.Ok;

    private void ReplaceGameArchiveRows(List<GameArchiveRow> rows, GameArchiveProductKey? selection,
        Guid? selectedGeneration, int priorIndex, Guid? packageId = null)
    {
        var ordered = rows.OrderBy(row => row.Group, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Key.Source).ThenBy(row => row.GroupId, StringComparer.Ordinal).ToArray();
        PublishGameArchiveRows(ordered, selection, selectedGeneration, priorIndex, packageId);
    }

    private void PublishGameArchiveRows(GameArchiveRow[] ordered, GameArchiveProductKey? selection,
        Guid? selectedGeneration, int priorIndex, Guid? packageId)
    {
        var changed = !GameArchiveRows.SequenceEqual(ordered);
        if (changed)
        {
            _visibleItchProducts = ordered.Where(row => row.Key.Source == GameArchiveSource.Itch).ToDictionary(row => row.Key);
            _changingGameArchiveRows = true;
            try { GameArchiveRows = ordered; }
            finally { _changingGameArchiveRows = false; }
        }
        var next = (selectedGeneration == null ? null : ordered.FirstOrDefault(row =>
            row.Key.Source == GameArchiveSource.Itch && row.Packages.Any(package => package.Entry.Receipt.Generation == selectedGeneration))) ??
            ordered.FirstOrDefault(row => row.Key == selection) ??
            NearestArchiveMatch(ordered, priorIndex, row => !row.Context);
        if (ReferenceEquals(next, SelectedGameArchiveRow))
        {
            if (changed) OnPropertyChanged(nameof(SelectedGameArchiveRow));
        }
        else SelectedGameArchiveRow = next;
        if (selectedGeneration != null && SelectedItchPackages.FirstOrDefault(package => package.Entry.Receipt.Generation == selectedGeneration) is { } selectedItch)
            SelectedItchPackage = selectedItch;
        if (packageId != null && SelectedLocalPackages.FirstOrDefault(package => package.Key.Package == packageId) is { } moved)
            SelectedLocalPackage = moved;
        OnPropertyChanged(nameof(GameArchiveEmpty));
        OnPropertyChanged(nameof(ArchiveFilterTotal));

    }
}
