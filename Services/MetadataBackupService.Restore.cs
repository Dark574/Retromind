using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Services.LocalArchive;

namespace Retromind.Services;

[Flags]
public enum MetadataRestoreAreas { None = 0, Library = 1, Settings = 2, Gog = 4, Itch = 8, Local = 16 }

internal sealed record MetadataRestoreReview(string Path, string Fingerprint, MetadataRestoreAreas Areas,
    MetadataBackupInfo Info, int LibraryItems, PreparedArchiveRestore? Gog, PreparedProviderRestore? Itch, PreparedProviderRestore? Local)
{
    internal bool IsReady => Areas != MetadataRestoreAreas.None &&
        (!Areas.HasFlag(MetadataRestoreAreas.Gog) || Gog?.Plan is { } gog &&
            (gog.TargetStatus is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing ||
             gog.Entries.Any(entry => entry.CanSelect))) &&
        (!Areas.HasFlag(MetadataRestoreAreas.Itch) || Itch?.Review.Target == MetadataArchiveBackupStatus.Complete) &&
        (!Areas.HasFlag(MetadataRestoreAreas.Local) || Local?.Review.Target == MetadataArchiveBackupStatus.Complete);
}

public sealed partial class MetadataBackupService
{
    internal async Task<MetadataRestoreReview> PreviewRestoreAsync(string backupPath, MetadataRestoreAreas areas,
        DownloadSettings? settings, CancellationToken ct = default)
    {
        var backup = await ReadManagedBackupAsync(backupPath, materializeContent: true, materializeArchive: true, ct).ConfigureAwait(false);
        return await ReviewRestoreAsync(backupPath, backup, areas, settings, ct).ConfigureAwait(false);
    }

    private async Task<MetadataRestoreReview> ReviewRestoreAsync(string path, ValidatedBackup backup, MetadataRestoreAreas areas,
        DownloadSettings? settings, CancellationToken ct)
    {
        int items = 0;
        if (areas.HasFlag(MetadataRestoreAreas.Library))
        {
            items = await Task.Run(() =>
            {
                var roots = MediaDataService.ReadValidatedLibrary(backup.Content!.LibraryJson);
                var pending = new Stack<MediaNode>(roots);
                var count = 0;
                while (pending.TryPop(out var node))
                {
                    count += node.Items.Count;
                    foreach (var child in node.Children) pending.Push(child);
                }
                return count;
            }, ct).ConfigureAwait(false);
        }
        if (areas.HasFlag(MetadataRestoreAreas.Settings)) SettingsService.ValidateSerializedSettings(backup.Content!.SettingsJson);
        PreparedArchiveRestore? gog = null;
        PreparedProviderRestore? itch = null, local = null;
        if (settings != null)
        {
            if (areas.HasFlag(MetadataRestoreAreas.Gog) && backup.ArchiveData != null)
                gog = new(path, backup.Manifest.ArchiveIndexSha256!,
                    await _archiveStore.PreviewBackupRestoreAsync(ResolveArchiveSelection(settings), backup.ArchiveData, ct).ConfigureAwait(false));
            if (areas.HasFlag(MetadataRestoreAreas.Itch) && backup.Itch.Itch is { } itchData)
                itch = new(path, backup.Manifest.ItchSha256!, await new ItchArchiveStore(_dataRoot)
                    .PreviewBackupAsync(settings, itchData, ct).ConfigureAwait(false));
            if (areas.HasFlag(MetadataRestoreAreas.Local) && backup.Local.Local is { } localData)
                local = new(path, backup.Manifest.LocalSha256!, await CreateLocalStore(settings)
                    .PreviewBackupAsync(localData, ct).ConfigureAwait(false));
        }
        return new(path, ComputeSha256(JsonSerializer.SerializeToUtf8Bytes(backup.Manifest, ManifestJsonOptions)), areas,
            CreateBackupInfo(path, backup), items, gog, itch, local);
    }

    // The complete ZIP is revalidated once before applying any area. Each provider then rechecks its
    // own preview with the existing write lease, allowing safe independent commits across media.
    internal async Task<MetadataBackupContent> ApplyArchiveAreasAsync(MetadataRestoreReview reviewed, DownloadSettings? settings,
        IReadOnlyCollection<string> gogChoices, Func<Task> beforeItchWrite, CancellationToken ct = default,
        Action<MetadataRestoreAreas>? progress = null)
    {
        var backup = await ReadManagedBackupAsync(reviewed.Path, true, true, ct).ConfigureAwait(false);
        var fresh = await ReviewRestoreAsync(reviewed.Path, backup, reviewed.Areas, settings, ct).ConfigureAwait(false);
        if (!fresh.IsReady || fresh.Fingerprint != reviewed.Fingerprint ||
            !SameProviderReview(reviewed.Itch, fresh.Itch) || !SameProviderReview(reviewed.Local, fresh.Local) ||
            !SameGogReview(reviewed.Gog, fresh.Gog))
            throw new InvalidOperationException("The restore preview has changed. Review the current backup and archive state again.");
        progress?.Invoke(MetadataRestoreAreas.None);
        if (reviewed.Itch?.Review.CanApply == true)
        {
            await beforeItchWrite().ConfigureAwait(false);
            settings = settings!.ProtectItchPackages();
        }
        if (fresh.Gog is { } gog && gogChoices.Count > 0)
        {
            var resolved = ResolveArchiveSelection(settings!);
            if (gogChoices.Contains(GogArchiveManifestStore.RestoreVolumeMarkerKey) &&
                !await MarkerRestoreRetentionIsSavedAsync(resolved, ct).ConfigureAwait(false))
                throw new InvalidOperationException("Save Keep all installer versions before restoring the volume marker.");
            var result = await _archiveStore.RestoreBackupAsync(resolved, gog.Plan, gogChoices, ct).ConfigureAwait(false);
            if (result.Status != GogArchiveRestoreStatus.Finished || result.Entries.Any(row => row.Outcome is not
                (GogArchiveRestoreOutcome.Restored or GogArchiveRestoreOutcome.Confirmed)))
                throw new InvalidOperationException("The GOG archive restore did not finish. Review the current archive before continuing.");
        }
        if (fresh.Gog != null) progress?.Invoke(MetadataRestoreAreas.Gog);
        if (fresh.Itch?.Review.CanApply == true)
            await new ItchArchiveStore(_dataRoot).RestoreBackupAsync(settings!, backup.Itch.Itch!,
                fresh.Itch.Review, ct, _checkpoint).ConfigureAwait(false);
        if (fresh.Itch != null) progress?.Invoke(MetadataRestoreAreas.Itch);
        if (fresh.Local?.Review.CanApply == true)
            await CreateLocalStore(settings!).RestoreBackupAsync(backup.Local.Local!, fresh.Local.Review, ct, _checkpoint).ConfigureAwait(false);
        if (fresh.Local != null) progress?.Invoke(MetadataRestoreAreas.Local);
        return backup.Content!;
    }

    private static bool SameProviderReview(PreparedProviderRestore? before, PreparedProviderRestore? after) => before == null
        ? after == null : after != null && before.Sha256 == after.Sha256 && ProviderArchiveBackup.IsSameReview(before.Review, after.Review);

    private static bool SameGogReview(PreparedArchiveRestore? before, PreparedArchiveRestore? after) => before == null
        ? after == null : after != null && before.IndexSha256 == after.IndexSha256 &&
            before.Plan.TargetStatus == after.Plan.TargetStatus && before.Plan.DirectoryIdentity == after.Plan.DirectoryIdentity &&
            before.Plan.ManifestStamp == after.Plan.ManifestStamp && before.Plan.Entries.Select(row => (row.Key, row.State, row.ReceiptToConfirm))
                .SequenceEqual(after.Plan.Entries.Select(row => (row.Key, row.State, row.ReceiptToConfirm)));
}
