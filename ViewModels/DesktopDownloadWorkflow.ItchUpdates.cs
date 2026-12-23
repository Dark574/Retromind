using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Stores.Itch;

namespace Retromind.ViewModels;

internal sealed record ItchUpdateCheckRow(string Title, ItchUpdateResult Result, MediaItem? Item = null)
{
    internal bool CanQueue => Item != null && Result.State is ItchUpdateState.Available or ItchUpdateState.ArchivedAvailable or ItchUpdateState.DifferentBuild;
}

internal sealed partial class DesktopDownloadWorkflow
{
    private readonly SemaphoreSlim _itchUpdateGate = new(1, 1);

    private async Task CheckItchUpdatesInBackgroundAsync(CancellationToken ct)
    {
        if (itch == null)
            return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            do
            {
                try
                {
                    await UiThreadHelper.InvokeAsync(async () =>
                    {
                        await RefreshItchVersionsAsync(ct: ct);
                        await CheckItchUpdatesAsync(AllItems(), force: false, ct);
                    })
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    try
                    {
                        errors.Report(new ErrorReport("Downloads.ItchUpdateCheckFailed", ErrorSeverity.Warning,
                            nameof(DesktopDownloadWorkflow), "The itch.io update catalog could not be checked.",
                            Context: new Dictionary<string, string> { ["ExceptionType"] = ex.GetType().Name }));
                    }
                    catch { /* Diagnostics cannot stop future checks. */ }
                }
            } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task<IReadOnlyList<ItchUpdateCheckRow>> CheckItchUpdatesAsync(IEnumerable<MediaItem> items,
        bool force, CancellationToken ct, IProgress<DownloadUpdateProgress>? progress = null)
    {
        if (itch == null)
            return [];

        await _itchUpdateGate.WaitAsync(ct);
        try
        {
            if (!force && (!IsAutoEnabled || workspace.GetOperationInProgress()))
                return [];

            var now = DateTimeOffset.UtcNow;
            var interval = DownloadSettings.NormalizeGogUpdateInterval(workspace.Settings.Downloads?.GogUpdateCheckInterval ??
                GogUpdateInterval.Hours24);
            var rows = new List<ItchUpdateCheckRow>();
            var pending = new List<(MediaItem Item, ItchUpdateTarget Target)>();
            foreach (var item in items)
            {
                if (workspace.FindParentNode(item) == null || ItchUpdateTarget.Capture(item) is not { } target)
                    continue;
                if (IsExcluded(item))
                {
                    if (force)
                        rows.Add(new(item.Title, new(ItchUpdateState.Disabled)));
                }
                else if (force || IsItchCheckDue(item, now, TimeSpan.FromHours((int)interval)))
                    pending.Add((item, target));
            }
            if (pending.Count == 0)
                return rows;

            progress?.Report(new(DownloadUpdatePhase.ItchGames));
            Action<int, int, ItchUpdateTarget?>? report = null;
            if (progress != null)
            {
                var titles = pending.ToLookup(entry => entry.Target, entry => entry.Item.Title);
                report = (completed, total, target) => progress.Report(new(DownloadUpdatePhase.ItchGames,
                    completed, total, target == null ? null : titles[target].FirstOrDefault()));
            }
            var provider = itch.UpdateProvider;
            var accountRevision = provider?.AccountRevision;
            var local = await ReadItchArchiveSourcesAsync(workspace.Settings.Downloads, null, ct);
            var receipts = await Task.Run(() => pending.Select(entry => entry.Target).Distinct()
                .ToDictionary(target => target, target => target.ReadReceipt(AppPaths.DataRoot)), ct);
            var results = provider == null ? null : await provider.CheckInstalledUploadsAsync(AppPaths.DataRoot,
                pending.Select(entry => entry.Target).Distinct().ToArray(), ct, report);
            ct.ThrowIfCancellationRequested();

            if (!force && !IsAutoEnabled)
                return [];
            var checkedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            var changed = false;
            foreach (var (item, target) in pending)
            {
                if (workspace.FindParentNode(item) == null || ItchUpdateTarget.Capture(item) != target)
                    continue;
                if (IsExcluded(item))
                {
                    if (force)
                        rows.Add(new(item.Title, new(ItchUpdateState.Disabled)));
                    continue;
                }

                var result = accountRevision != provider?.AccountRevision ? new(ItchUpdateState.SignInRequired) :
                    results?.GetValueOrDefault(target) ?? new(ItchUpdateState.Unverified);
                var receipt = receipts[target];
                var entries = local[target.Installation.StoreGameId];
                var effective = EffectiveItchUpdate(receipt, entries, result);
                rows.Add(new(item.Title, effective, item));
                item.CustomFields = new(item.CustomFields, item.CustomFields.Comparer)
                {
                    [CustomFieldKeyHelper.StoreUpdateAvailable] = IsAvailable(effective) ? "true" : "false",
                    [CustomFieldKeyHelper.StoreItchArchivedUpdate] = effective.State == ItchUpdateState.ArchivedAvailable ? "true" : "false",
                    [CustomFieldKeyHelper.StoreItchOfferedBuild] = result.AvailableBuild?.ToString(CultureInfo.InvariantCulture) ?? "",
                    [CustomFieldKeyHelper.StoreItchUpdateContext] = provider?.ArchiveAccountContext ?? "",
                    [CustomFieldKeyHelper.StoreUpdateLastCheckedUtc] = checkedAt,
                    [CustomFieldKeyHelper.StoreUpdateLastStatus] = result.State.ToString()
                };
                changed = true;
            }
            if (changed)
            {
                workspace.MarkLibraryDirtyAndSaveSoon();
                workspace.RefreshActions();
            }
            return rows;
        }
        finally
        {
            _itchUpdateGate.Release();
        }
    }

    private static bool IsAvailable(ItchUpdateResult result) =>
        result.State is ItchUpdateState.Available or ItchUpdateState.ArchivedAvailable;

    internal static ItchUpdateResult EffectiveItchUpdate(ItchInstallReceipt? receipt, IEnumerable<ItchArchiveStore.Entry> entries, ItchUpdateResult provider)
    {
        if (receipt == null) return new(ItchUpdateState.ReceiptUnavailable);
        if (ItchUpdateResult.PreferredArchivedUpdate(receipt, entries) is { } preferred)
            return new(ItchUpdateState.ArchivedAvailable, receipt.Build, preferred.Observation?.BuildId ?? preferred.Receipt.BuildId);
        foreach (var entry in entries)
        {
            if (provider.State == ItchUpdateState.Available && provider.AvailableBuild is { } offered &&
                entry.Available && !entry.RemovalPending && entry.Receipt.Sha256 == receipt.Sha256 &&
                entry.Receipt.Platform == receipt.Platform && entry.Receipt.UploadId == receipt.Upload &&
                (entry.Observation?.BuildId == offered || entry.Receipt.BuildId == offered))
                provider = new(ItchUpdateState.Current);
        }
        return provider;
    }

    private static async Task<ILookup<string, ItchArchiveStore.Entry>> ReadItchArchiveSourcesAsync(DownloadSettings? settings,
        string? product, CancellationToken ct)
    {
        ItchArchiveStore.Entry[] entries = [];
        if (settings is { GameArchiveDisabled: false, ItchArchiveIdentity: not null })
        {
            try
            {
                entries = await Task.Run(() => new ItchArchiveStore(AppPaths.DataRoot).ListProduct(settings, product, ct), ct);
            }
            catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return entries.ToLookup(entry => entry.ProductKey);
    }

    private Dictionary<string, (MediaItem Item, ItchUpdateTarget Target, bool Excluded)> _itchInstallations = [];
    private ILookup<string, (MediaItem Item, ItchUpdateTarget Target, bool Excluded)> _itchInstallationsByGame =
        Array.Empty<(MediaItem Item, ItchUpdateTarget Target, bool Excluded)>().ToLookup(entry => entry.Target.Installation.StoreGameId);
    private Task _itchLocalRefresh = Task.CompletedTask;
    private readonly HashSet<string> _itchLocalProducts = [];
    private bool _itchRefreshAll;

    private void IndexItchInstallations(IEnumerable<MediaItem> items)
    {
        var indexed = items.Where(item => ItchUpdateTarget.Capture(item) != null)
            .GroupBy(item => item.Id).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group =>
            {
                var item = group.Single();
                return (Item: item, Target: ItchUpdateTarget.Capture(item)!, Excluded: IsExcluded(item));
            });
        foreach (var entry in indexed.Values)
            if (!_itchInstallations.TryGetValue(entry.Item.Id, out var previous) || previous.Target != entry.Target || previous.Excluded != entry.Excluded)
                _itchLocalProducts.Add(entry.Target.Installation.StoreGameId);
        _itchInstallations = indexed;
        _itchInstallationsByGame = indexed.Values.ToLookup(entry => entry.Target.Installation.StoreGameId);
        if (_running && _itchLocalProducts.Count != 0) StartItchLocalRefresh();
    }

    private void OnItchArchiveChanged(string? product) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (!_running) return;
        if (product == null) _itchRefreshAll = true;
        else _itchLocalProducts.Add(product);
        StartItchLocalRefresh();
    });

    private void OnItchAccountChanged() => OnItchArchiveChanged(null);

    private void StartItchLocalRefresh()
    {
        if (_itchLocalRefresh.IsCompleted && _checkCancellation is { } cancellation)
            _itchLocalRefresh = RefreshItchLocalAsync(cancellation.Token);
    }

    private async Task RefreshItchLocalAsync(CancellationToken ct)
    {
        try
        {
            await Task.Yield();
            while (_itchRefreshAll || _itchLocalProducts.Count != 0)
            {
                await _itchUpdateGate.WaitAsync(ct);
                try
                {
                    var all = _itchRefreshAll;
                    var products = _itchLocalProducts.ToArray();
                    _itchRefreshAll = false;
                    _itchLocalProducts.Clear();
                    var items = all ? _itchInstallations.Values.ToArray() :
                        products.SelectMany(product => _itchInstallationsByGame[product]).ToArray();
                    if (items.Length == 0) continue;
                    var settings = workspace.Settings.Downloads;
                    var sources = await ReadItchArchiveSourcesAsync(settings, !all && products.Length == 1 ? products[0] : null, ct);
                    var receipts = await Task.Run(() => items.Select(entry => entry.Target.ReadReceipt(AppPaths.DataRoot)).ToArray(), ct);
                    if (ItchTarget(settings) != ItchTarget(workspace.Settings.Downloads))
                    {
                        _itchRefreshAll = true;
                        continue;
                    }
                    var changed = false;
                    for (int index = 0; index < items.Length; index++)
                    {
                        var (item, target, _) = items[index];
                        if (workspace.FindParentNode(item) == null || ItchUpdateTarget.Capture(item) != target) continue;
                        if (receipts[index] is { ArchiveGeneration: { } generation } receipt &&
                            sources[target.Installation.StoreGameId].FirstOrDefault(entry => entry.Receipt.Generation == generation) is { } source)
                            changed |= ApplyInheritedItchVersion(item, receipt, source);
                        var fields = item.CustomFields;
                        var provider = new ItchUpdateResult(ItchUpdateState.Unverified);
                        if (fields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchUpdateContext) is { Length: > 0 } context &&
                            context == itch?.UpdateProvider?.ArchiveAccountContext &&
                            Enum.TryParse<ItchUpdateState>(fields.GetValueOrDefault(CustomFieldKeyHelper.StoreUpdateLastStatus), out var state))
                            provider = new(state, receipts[index]?.Build,
                                long.TryParse(fields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchOfferedBuild), out var offered) ? offered : null);
                        var effective = IsExcluded(item) ? new(ItchUpdateState.Disabled) :
                            EffectiveItchUpdate(receipts[index], sources[target.Installation.StoreGameId], provider);
                        var available = IsAvailable(effective) ? "true" : "false";
                        var archived = effective.State == ItchUpdateState.ArchivedAvailable ? "true" : "false";
                        if (fields.GetValueOrDefault(CustomFieldKeyHelper.StoreUpdateAvailable) == available &&
                            fields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchArchivedUpdate) == archived) continue;
                        item.CustomFields = new(fields, fields.Comparer)
                        {
                            [CustomFieldKeyHelper.StoreUpdateAvailable] = available,
                            [CustomFieldKeyHelper.StoreItchArchivedUpdate] = archived
                        };
                        changed = true;
                    }
                    if (changed)
                    {
                        workspace.MarkLibraryDirtyAndSaveSoon();
                        workspace.RefreshActions();
                    }
                }
                finally { _itchUpdateGate.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            try
            {
                errors.Report(new ErrorReport("Downloads.ItchUpdateCheckFailed", ErrorSeverity.Warning,
                    nameof(DesktopDownloadWorkflow), "The archived itch.io installation offers could not be refreshed.",
                    Context: new Dictionary<string, string> { ["ExceptionType"] = ex.GetType().Name }));
            }
            catch { }
        }
    }

    internal static bool IsItchCheckDue(MediaItem item, DateTimeOffset now, TimeSpan interval)
    {
        var fields = item.CustomFields;
        if (!DateTimeOffset.TryParseExact(fields.GetValueOrDefault(CustomFieldKeyHelper.StoreUpdateLastCheckedUtc), "O",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var previous) || previous > now)
            return true;
        var state = fields.GetValueOrDefault(CustomFieldKeyHelper.StoreUpdateLastStatus);
        var delay = state switch
        {
            nameof(ItchUpdateState.Failed) => TimeSpan.FromMinutes(15),
            nameof(ItchUpdateState.Offline) or nameof(ItchUpdateState.SignInRequired) or nameof(ItchUpdateState.AccessDenied) or
                nameof(ItchUpdateState.ReceiptUnavailable) or nameof(ItchUpdateState.RateLimited) => TimeSpan.FromMinutes(30),
            _ => interval
        };
        return now - previous >= delay;
    }
}
