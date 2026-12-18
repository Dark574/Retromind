using System;
using System.Linq;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores.Gog;

namespace Retromind.Services.Downloads;

public sealed partial class DownloadManagerService
{
    private ArchivePackageKey? _removing;

    // Reserve before taking the nonblocking archive lease. No queue lock over archive I/O.
    internal IDisposable? ReserveRemoval(ArchivePackageKey key)
    {
        lock (_gate)
        {
            if (GetArchiveUse(key) != ArchiveUse.None || TryBeginExclusiveInstallAccess(null) is not { } access)
                return null;
            _removing = key;
            return access;
        }
    }

    private bool RemovalConflict(DownloadJob job) => _removing is { } key && job.Store == key.Provider &&
        (job.StoreGameId == key.Product || UsesPreparedSource(job, key.Archive, generation: key.Package) ||
         job.ArchiveDownload?.Generations.Contains(key.Package) == true);

    // Also called under the lease. Callers holding _gate must never wait for an archive lock.
    internal ArchiveUse GetArchiveUse(ArchivePackageKey key)
    {
        lock (_gate)
        {
            if (!_loaded || _persistenceFailed || _stopping) return ArchiveUse.QueueUnavailable;
            if (key.Provider == DownloadStore.Gog)
            {
                if (_active is { Job.Store: DownloadStore.Gog, Installing: false }) return ArchiveUse.Download;
                if (_pendingArchiveInstalls.Any(i => Matches(i.Archive.Target) && i.Archive.Generation == key.Package) ||
                    _pendingArchiveJobs.Any(ReferencesGog)) return ArchiveUse.Completion;
                if (_pendingGogStaging.Any(r => r.Archive is { } a && Matches(a.Target) &&
                    (a.RelativeReceipt == null ? r.GameId == key.Product :
                        a.RelativeReceipt.EndsWith(GogArchivePackageReceipt.Prefix + key.Package + ".json", StringComparison.Ordinal))))
                    return ArchiveUse.Staging;
            }

            foreach (var job in _jobs)
            {
                if (job.Store != key.Provider || CanRemoveHistory(job) && !job.GogArchivePendingAfterInstall) continue;
                if (job.Store == DownloadStore.Gog && ReferencesGog(job))
                    return job.ArchiveDownload != null ? ArchiveUse.Download :
                        job.HasUnconfirmedGogInstallation ? ArchiveUse.Completion : ArchiveUse.Installation;
                if (job.LocalArchive?.Source?.Key is { } local && local.Archive.ToString("N") == key.Archive &&
                    local.Product.ToString("N") == key.Product && local.Package.ToString("N") == key.Package)
                    return ArchiveUse.Installation;
                if (job.Itch?.ArchivedSource is { } source && source.Target.Id.ToString("N") == key.Archive &&
                    source.Generation.ToString("N") == key.Package) return ArchiveUse.Installation;
                if (job.Itch?.Archive is { } order && order.Target.Id.ToString("N") == key.Archive &&
                    job.StoreGameId == key.Product) return ArchiveUse.Download;
            }
            return ArchiveUse.None;
        }

        bool Matches(GogArchiveTarget? target) =>
            target?.Identity?.StartsWith("v1:" + key.Archive + ":", StringComparison.Ordinal) == true;

        bool ReferencesGog(DownloadJob job) =>
            UsesPreparedSource(job, key.Archive, generation: key.Package) ||
            Matches(job.ArchiveTarget ?? job.ArchiveDownload?.Target) &&
            (job.PublishedArchiveGeneration == key.Package || job.InstalledArchiveGeneration == key.Package ||
             job.PreparedOriginals?.Generation == key.Package || job.ArchiveDownload?.Generations.Contains(key.Package) == true ||
             job.StoreGameId == key.Product && (job.GogArchivePendingAfterInstall ||
                 job is { PublishedArchiveGeneration: null, InstalledArchiveGeneration: null, GogPlan: null }));
    }

    private static bool UsesPreparedSource(DownloadJob job, string archive, string? directory = null, string? generation = null) =>
        job.KeepsPreparedGogSources && job.GogPlan!.Components.Any(component =>
            component.Archive is { } source && source.Archive == archive &&
            (directory == null || source.Directory == directory) && (generation == null || source.Generation == generation));
}
