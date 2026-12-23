using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CommunityToolkit.Mvvm.Input;
using Retromind.Resources;
using Retromind.Services.Stores.Itch;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private ItchProvider? _itchUpdateProvider;
    private Action<string?>? _startItchUpdate;
    private Action? _cancelItchUpdate;
    private Action<string?, bool>? _startItchDownload;
    private Action<string?>? _downloadDetected;
    internal Action<string?>? ItchArchiveChanged { get; set; }
    internal Action<ItchArchiveStore.Entry, ItchArchiveStore.Entry>? ItchVersionChanged { get; set; }
    private string? _itchCheckContext;
    private Dictionary<ItchArchiveVariant, ItchArchiveCheck> _itchChecks = [];
    private Dictionary<ItchArchiveVariant, ItchArchivePackageRow[]> _itchVariants = [];
    private Dictionary<GameArchiveProductKey, ItchArchivePackageRow[]> _itchProductGroups = [];
    private KeyValuePair<GameArchiveProductKey, ItchArchivePackageRow[]>[] _orderedItchProducts = [];
    private Dictionary<GameArchiveProductKey, GameArchiveRow> _visibleItchProducts = [];
    private Dictionary<ItchArchiveVariant, ItchArchiveUpdate> _itchUpdates = [];
    private int _knownItchUpdates, _checkedItchVariants;
    private long _itchChecksRevision;

    public bool HasItchUpdateAction => _itchUpdateProvider != null;
    public IRelayCommand CheckItchArchiveUpdates { get; private set; } = null!;
    public IRelayCommand<GameArchiveRow> CheckItchProductUpdates { get; private set; } = null!;

    public IRelayCommand DownloadItchArchiveUpdates { get; private set; } = null!;
    public IRelayCommand<GameArchiveRow> DownloadItchProductUpdates { get; private set; } = null!;
    public IRelayCommand<GameArchiveRow> DownloadDetectedItchUpdate { get; private set; } = null!;

    private void InitializeItchUpdates()
    {
        DownloadItchArchiveUpdates = new RelayCommand(() => _startItchDownload?.Invoke(null, true),
            () => _startItchDownload != null && CanStartItchUpdates());
        DownloadItchProductUpdates = new RelayCommand<GameArchiveRow>(row =>
        {
            if (IsCurrentItchProduct(row) && CanStartItchUpdates()) _startItchDownload?.Invoke(row!.Key.Id, true);
        }, row => IsCurrentItchProduct(row) && _startItchDownload != null && CanStartItchUpdates());
        DownloadDetectedItchUpdate = new RelayCommand<GameArchiveRow>(row =>
        {
            if (CanDownloadDetected(row)) _downloadDetected?.Invoke(row!.Key.Id);
        }, CanDownloadDetected);
        CheckItchArchiveUpdates = new RelayCommand(() => _startItchUpdate?.Invoke(null), CanStartItchUpdates);
        CheckItchProductUpdates = new RelayCommand<GameArchiveRow>(row =>
        {
            if (IsCurrentItchProduct(row) && CanStartItchUpdates()) _startItchUpdate?.Invoke(row!.Key.Id);
        }, row => IsCurrentItchProduct(row) && CanStartItchUpdates());
    }

    private bool IsCurrentItchProduct(GameArchiveRow? row) => row is { Key.Source: GameArchiveSource.Itch, Historical: false } &&
        _visibleItchProducts.TryGetValue(row.Key, out var current) && ReferenceEquals(row, current);

    private bool CanDownloadDetected(GameArchiveRow? row) => IsCurrentItchProduct(row) && _downloadDetected != null &&
        CanStartItchUpdates() && _itchProductGroups.GetValueOrDefault(row!.Key)?.Any(package =>
            _itchUpdates.GetValueOrDefault(ItchArchiveVariant.From(package.Entry)) is
                { Status: ItchArchiveUpdateStatus.UpdateAvailable, Reason: not ItchArchiveUpdateReason.NewBuildVersionConflict }) == true;

    private bool CanStartItchUpdates() => _startItchUpdate != null && !_disposed && _itchConnected &&
        !ArchiveUpdateRunning && !IsTargetLocked;

    internal void ConfigureItchUpdates(ItchProvider? provider, Action<string?> start, Action cancel, Action<string?, bool>? download = null, Action<string?>? detected = null)
    {
        _itchUpdateProvider = provider;
        _startItchUpdate = provider == null ? null : start;
        _cancelItchUpdate = cancel;
        _startItchDownload = provider == null ? null : download;
        _downloadDetected = provider == null ? null : detected;
        OnPropertyChanged(nameof(HasItchUpdateAction));
        RefreshArchiveUpdateCommands();
    }

    private void RefreshItchUpdateCommands()
    {
        DownloadItchArchiveUpdates?.NotifyCanExecuteChanged();
        DownloadItchProductUpdates?.NotifyCanExecuteChanged();
        DownloadDetectedItchUpdate?.NotifyCanExecuteChanged();
        CheckItchArchiveUpdates?.NotifyCanExecuteChanged();
        CheckItchProductUpdates?.NotifyCanExecuteChanged();
    }

    internal void InvalidateItchAccount()
    {
        if (_disposed) return;
        _itchChecksRevision++;
        _itchChecks.Clear();
        _itchCheckContext = null;
        RefreshItchUpdateProjection();
        RebuildGameArchiveRows();
    }

    internal void ApplyItchUpdateBatch(ItchArchiveStore.UpdateBatch batch)
    {
        if (_disposed || !_itchConnected && _itchArchiveLoad == null ||
            (_itchTarget.Path, _itchTarget.Id, _itchTarget.Inode, _itchTarget.FileSystem) !=
            (batch.Target.Path, (Guid?)batch.Target.Id, batch.Target.Inode, batch.Target.FileSystem)) return;
        _itchChecksRevision++;
        // A newly reopened window may still be reading its local catalog.
        // Retain arriving results so that the older read cannot overwrite them.
        if (!_itchConnected)
        {
            if (_itchCheckContext != batch.Context) _itchChecks.Clear();
            _itchCheckContext = batch.Context;
            foreach (var key in batch.Removed ?? []) _itchChecks.Remove(key);
            foreach (var check in batch.Checks) _itchChecks[check.Variant] = check;
            return;
        }
        if (_itchCheckContext != batch.Context)
        {
            _itchChecks.Clear();
            _itchCheckContext = batch.Context;
            foreach (var check in batch.Checks) _itchChecks[check.Variant] = check;
            RefreshItchUpdateProjection();
            RebuildGameArchiveRows();
            return;
        }
        var affected = new HashSet<GameArchiveProductKey>();
        foreach (var removed in batch.Removed ?? [])
        {
            _itchChecks.Remove(removed);
            if (!_itchVariants.TryGetValue(removed, out var rows)) continue;
            EvaluateVariant(removed, rows);
            affected.Add(rows[0].Key.Product);
        }
        foreach (var check in batch.Checks)
        {
            _itchChecks[check.Variant] = check;
            if (!_itchVariants.TryGetValue(check.Variant, out var rows)) continue;
            EvaluateVariant(check.Variant, rows);
            affected.Add(rows[0].Key.Product);
        }
        // Ordinary progress updates the existing products in place. An active
        // update filter can change membership, so rebuild only affected itch rows.
        if (StatusFilter?.Key != null && affected.Count != 0)
        {
            var selection = SelectedGameArchiveRow;
            var priorIndex = IndexOfRow(GameArchiveRows, selection);
            var package = SelectedItchPackage?.Entry.Receipt.Generation;
            var rows = GameArchiveRows.Where(row => !affected.Contains(row.Key)).ToList();
            foreach (var key in affected)
                if (_itchProductGroups.TryGetValue(key, out var group) && BuildItchRow(key, group) is { } row)
                    rows.Add(row);
            ReplaceGameArchiveRows(rows, selection?.Key, package, priorIndex);
        }
        else
            foreach (var key in affected)
                if (_visibleItchProducts.TryGetValue(key, out var row)) row.RefreshItchUpdates();
        NotifyItchUpdateTotals();
    }

    private sealed record ItchProjection(Dictionary<ItchArchiveVariant, ItchArchivePackageRow[]> Variants,
        Dictionary<GameArchiveProductKey, ItchArchivePackageRow[]> Products,
        KeyValuePair<GameArchiveProductKey, ItchArchivePackageRow[]>[] OrderedProducts,
        Dictionary<ItchArchiveVariant, ItchArchiveUpdate> Updates,
        Dictionary<GameArchiveProductKey, (ItchRowFilter Filter, GameArchiveRow? Row)> Rows);

    private static ItchProjection BuildItchProjection(IReadOnlyList<ItchArchivePackageRow> packages,
        IReadOnlyDictionary<ItchArchiveVariant, ItchArchiveCheck> checks, bool connected,
        ImportColumnLayout columns, bool prepareRows, CancellationToken ct)
    {
        var variants = packages.GroupBy(row => ItchArchiveVariant.From(row.Entry))
            .ToDictionary(group => group.Key, group => group.ToArray());
        var products = packages.GroupBy(row => row.Key.Product).ToDictionary(group => group.Key, group => group.ToArray());
        var updates = new Dictionary<ItchArchiveVariant, ItchArchiveUpdate>(variants.Count);
        foreach (var (variant, members) in variants)
        {
            ct.ThrowIfCancellationRequested();
            var update = ReadVariantUpdate(variant, members, checks, connected);
            updates.Add(variant, update);
            foreach (var member in members) member.SetUpdate(update);
        }
        var ordered = OrderedItchProducts(products);
        var rows = new Dictionary<GameArchiveProductKey, (ItchRowFilter Filter, GameArchiveRow? Row)>();
        if (prepareRows)
        {
            var filter = new ItchRowFilter(default, null, connected);
            foreach (var (key, group) in ordered)
            {
                ct.ThrowIfCancellationRequested();
                rows.Add(key, (filter, CreateItchRow(key, group, filter, columns)));
            }
        }
        return new(variants, products, ordered, updates, rows);
    }

    private void RefreshItchUpdateProjection() => ApplyItchProjection(BuildItchProjection(_itchPackages, _itchChecks,
        _itchConnected, GameArchiveColumns, false, CancellationToken.None));

    private void ApplyItchProjection(ItchProjection projection)
    {
        _itchVariants = projection.Variants;
        _itchProductGroups = projection.Products;
        _orderedItchProducts = projection.OrderedProducts;
        _itchUpdates = projection.Updates;
        _itchRows = projection.Rows;
        _knownItchUpdates = _itchUpdates.Values.Count(update => update.Status == ItchArchiveUpdateStatus.UpdateAvailable);
        _checkedItchVariants = _itchUpdates.Values.Count(update => update.CheckedAt != null);
        NotifyItchUpdateTotals();
    }

    private void RefreshItchProductProjection(ItchArchivePackageRow[] replaced, ItchArchivePackageRow[] added)
    {
        foreach (var variant in replaced.Select(row => ItchArchiveVariant.From(row.Entry)).Distinct())
        {
            _itchVariants.Remove(variant);
            if (!_itchUpdates.Remove(variant, out var previous)) continue;
            if (previous.Status == ItchArchiveUpdateStatus.UpdateAvailable) _knownItchUpdates--;
            if (previous.CheckedAt != null) _checkedItchVariants--;
        }
        foreach (var group in added.GroupBy(row => ItchArchiveVariant.From(row.Entry)))
        {
            var rows = group.ToArray();
            _itchVariants[group.Key] = rows;
            EvaluateVariant(group.Key, rows);
        }
        var keys = replaced.Concat(added).Select(row => row.Key.Product).ToHashSet();
        var retired = replaced.ToHashSet();
        foreach (var key in keys)
        {
            _itchRows.Remove(key);
            var rows = (_itchProductGroups.GetValueOrDefault(key) ?? []).Where(row => !retired.Contains(row))
                .Concat(added.Where(row => row.Key.Product == key)).ToArray();
            if (rows.Length == 0) _itchProductGroups.Remove(key);
            else _itchProductGroups[key] = rows;
        }
        OrderItchProducts();

        var selection = SelectedGameArchiveRow;
        var index = IndexOfRow(GameArchiveRows, selection);
        var package = SelectedItchPackage?.Entry.Receipt.Generation;
        var visible = GameArchiveRows.Where(row => !keys.Contains(row.Key)).ToList();
        if (IncludesSource(GameArchiveSource.Itch))
            foreach (var key in keys)
                if (_itchProductGroups.TryGetValue(key, out var group) && BuildItchRow(key, group) is { } row)
                    visible.Add(row);
        ReplaceGameArchiveRows(visible, selection?.Key, package, index);
        NotifyItchUpdateTotals();
    }

    private void OrderItchProducts() => _orderedItchProducts = OrderedItchProducts(_itchProductGroups);

    private static KeyValuePair<GameArchiveProductKey, ItchArchivePackageRow[]>[] OrderedItchProducts(
        Dictionary<GameArchiveProductKey, ItchArchivePackageRow[]> products) => products
        .OrderBy(pair => pair.Value[0].Entry.Receipt.Title, StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(pair => pair.Key.Id, StringComparer.Ordinal).ToArray();

    private static ItchArchiveUpdate ReadVariantUpdate(ItchArchiveVariant variant, ItchArchivePackageRow[] rows,
        IReadOnlyDictionary<ItchArchiveVariant, ItchArchiveCheck> checks, bool connected) =>
        connected ? ItchArchiveUpdate.Evaluate(variant, rows.Select(row => row.Entry).ToArray(), checks.GetValueOrDefault(variant))
            : new(ItchArchiveUpdateStatus.Unchecked, ItchArchiveUpdateReason.Unchecked);

    private void EvaluateVariant(ItchArchiveVariant variant, ItchArchivePackageRow[] rows)
    {
        foreach (var row in rows) _itchRows.Remove(row.Key.Product);
        var update = ReadVariantUpdate(variant, rows, _itchChecks, _itchConnected);
        if (_itchUpdates.TryGetValue(variant, out var previous))
        {
            if (previous.Status == ItchArchiveUpdateStatus.UpdateAvailable) _knownItchUpdates--;
            if (previous.CheckedAt != null) _checkedItchVariants--;
        }
        _itchUpdates[variant] = update;
        if (update.Status == ItchArchiveUpdateStatus.UpdateAvailable) _knownItchUpdates++;
        if (update.CheckedAt != null) _checkedItchVariants++;
        foreach (var row in rows) row.SetUpdate(update);
    }

    private void NotifyItchUpdateTotals()
    {
        OnPropertyChanged(nameof(ArchiveSummary));
        OnPropertyChanged(nameof(ArchiveTotals));
        DownloadDetectedItchUpdate?.NotifyCanExecuteChanged();
    }

    private int KnownItchArchiveUpdates => _knownItchUpdates;
    private string ItchUpdateSummary => _checkedItchVariants != 0
        ? CountLabel(KnownItchArchiveUpdates, "Updates", "{0:N0} update", "{0:N0} updates")
        : Label("UpdatesUnchecked", "Updates unchecked");
}
