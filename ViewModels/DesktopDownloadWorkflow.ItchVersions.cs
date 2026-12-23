using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Itch;
using static Retromind.Helpers.CustomFieldKeyHelper;

namespace Retromind.ViewModels;

internal sealed partial class DesktopDownloadWorkflow
{
    private (ItchArchiveTarget Target, LinuxFileSystemHelper.FileStamp Stamp)? _itchVersionCatalog;

    // A generation and digest come from the installed receipt. The library version
    // field caches the inherited value for detached media, and an individual
    // version is stored only when it is explicitly selected.
    internal static bool ApplyInheritedItchVersion(MediaItem item, ItchInstallReceipt installed, ItchArchiveStore.Entry entry)
    {
        if (installed.ArchiveGeneration != entry.Receipt.Generation || installed.Sha256 != entry.Receipt.Sha256 ||
            installed.Platform != entry.Receipt.Platform)
            return false;
        var current = item.CustomFields;
        var fields = new Dictionary<string, string>(current, current.Comparer);
        var generation = entry.Receipt.Generation.ToString("N");
        if (fields.GetValueOrDefault(StoreItchArchiveVersionGeneration) != generation)
        {
            // Older library profiles saved a copy of the receipt version. A
            // different value is evidence of an individual edit, including null.
            if (fields.GetValueOrDefault(StoreItchDisplayVersion) != installed.DisplayVersion &&
                !fields.ContainsKey(StoreItchVersionOverride))
                fields[StoreItchVersionOverride] = fields.GetValueOrDefault(StoreItchDisplayVersion) ?? "";
            fields[StoreItchArchiveVersionGeneration] = generation;
        }
        if (entry.DisplayVersion is { } version) fields[StoreItchDisplayVersion] = version;
        else fields.Remove(StoreItchDisplayVersion);
        if (current.Count == fields.Count && fields.All(pair => current.GetValueOrDefault(pair.Key) == pair.Value))
            return false;
        item.CustomFields = fields;
        return true;
    }

    private async Task RefreshItchVersionsAsync(ItchArchiveStore.Entry? edited = null, CancellationToken ct = default, ItchArchiveStore.Entry? prior = null)
    {
        try
        {
            await _itchUpdateGate.WaitAsync(ct);
            try
            {
                if (!_running || ItchTarget(workspace.Settings.Downloads) is not { } target || _itchInstallations.Count == 0) return;
                var settings = workspace.Settings.Downloads;
                Dictionary<Guid, ItchArchiveStore.Entry> versions;
                if (edited != null)
                {
                    if (edited.Target != target) return;
                    versions = new() { [edited.Receipt.Generation] = edited };
                }
                else
                {
                    var snapshot = await Task.Run(() => new ItchArchiveStore(AppPaths.DataRoot)
                        .ReadVersionCatalog(settings, _itchVersionCatalog), ct);
                    if (snapshot == null) return;
                    var catalog = snapshot.Value;
                    versions = catalog.Manifest.Packages.ToDictionary(receipt => receipt.Generation,
                        receipt => new ItchArchiveStore.Entry(catalog.Target, receipt, false) { Snapshot = catalog.Manifest });
                    _itchVersionCatalog = (catalog.Target, catalog.Stamp);
                }
                var candidates = _itchInstallations.Values.Where(entry =>
                    Guid.TryParseExact(entry.Item.CustomFields.GetValueOrDefault(StoreItchArchiveVersionGeneration), "N", out var generation)
                        ? versions.ContainsKey(generation)
                        : edited == null || entry.Target.Installation.StoreGameId == edited.ProductKey ||
                            entry.Target.Installation.StoreGameId == edited.DisplayProductKey).ToArray();
                var receipts = await Task.Run(() => candidates.Select(entry => entry.Target.ReadReceipt(AppPaths.DataRoot)).ToArray(), ct);
                if (!_running || target != ItchTarget(workspace.Settings.Downloads))
                {
                    _itchVersionCatalog = null;
                    return;
                }
                var changed = false;
                for (var index = 0; index < candidates.Length; index++)
                {
                    var (item, installation, _) = candidates[index];
                    if (workspace.FindParentNode(item) != null && ItchUpdateTarget.Capture(item) == installation &&
                        receipts[index] is { ArchiveGeneration: { } generation } receipt &&
                        versions.TryGetValue(generation, out var source))
                        changed |= ApplyInheritedItchVersion(item, receipt, source);
                }
                if (edited?.Catalog is { } updated && prior?.Catalog is { } previous &&
                    _itchVersionCatalog == (target, previous.Stamp))
                    _itchVersionCatalog = (target, updated.Stamp);
                if (changed)
                {
                    workspace.MarkLibraryDirtyAndSaveSoon();
                    workspace.RefreshActions();
                }
            }
            finally { _itchUpdateGate.Release(); }
        }
        catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException)
        {
            // Keep the last confirmed value while a medium is detached, and
            // revisit it on the next existing background check.
            _itchVersionCatalog = null;
        }
    }
}
