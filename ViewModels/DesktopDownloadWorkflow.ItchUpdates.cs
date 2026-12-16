using System;
using System.Collections.Generic;
using System.Globalization;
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
    internal bool CanQueue => Item != null && Result.State is ItchUpdateState.Available or ItchUpdateState.DifferentBuild;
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
                    await UiThreadHelper.InvokeAsync(async () => await CheckItchUpdatesAsync(AllItems(), force: false, ct))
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
            var results = provider == null ? null : await provider.CheckInstalledUploadsAsync(AppPaths.DataRoot,
                pending.Select(entry => entry.Target).ToArray(), ct, report);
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
                    results?.GetValueOrDefault(target) ?? new(ItchUpdateState.Failed);
                rows.Add(new(item.Title, result, item));
                item.CustomFields = new(item.CustomFields, item.CustomFields.Comparer)
                {
                    [CustomFieldKeyHelper.StoreUpdateAvailable] = result.State == ItchUpdateState.Available ? "true" : "false",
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
