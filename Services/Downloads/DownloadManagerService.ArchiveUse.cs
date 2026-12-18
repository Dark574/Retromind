using System;
using System.Linq;
using System.Collections.Generic;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores.Gog;

namespace Retromind.Services.Downloads;

public sealed partial class DownloadManagerService
{
    private ArchivePackageKey? _removing;

    // Reserve before taking the nonblocking archive lease. No queue lock over archive I/O.
    internal IDisposable? ReserveRemoval(ArchivePackageKey key) => ReserveRemoval(key, [], [], null);

    // A transfer acknowledged under the archive lease no longer needs the source.
    // The durable receipt already carries its completion, even before the queue is saved.
    internal IDisposable? ReserveRemoval(ArchivePackageKey key, IReadOnlyCollection<DownloadJob> acknowledged,
        IReadOnlyCollection<GogArchiveLibraryCompletion> installations, GogArchivePackageReceipt? replacement)
    {
        lock (_gate)
        {
            if (GetArchiveUse(key, acknowledged, installations, replacement) != ArchiveUse.None || TryBeginExclusiveInstallAccess(null) is not { } access)
                return null;
            _removing = key;
            return access;
        }
    }

    private bool RemovalConflict(DownloadJob job) => _removing is { } key && job.Store == key.Provider &&
        (job.StoreGameId == key.Product || UsesPreparedSource(job, key.Archive, generation: key.Package) ||
         job.ArchiveDownload?.Generations.Contains(key.Package) == true);

    // Also called under the lease. Callers holding _gate must never wait for an archive lock.
    internal ArchiveUse GetArchiveUse(ArchivePackageKey key) => GetArchiveUse(key, [], [], null);

    private ArchiveUse GetArchiveUse(ArchivePackageKey key, IReadOnlyCollection<DownloadJob> acknowledged,
        IReadOnlyCollection<GogArchiveLibraryCompletion> installations, GogArchivePackageReceipt? replacement)
    {
        lock (_gate)
        {
            if (!_loaded || _persistenceFailed || _stopping) return ArchiveUse.QueueUnavailable;
            if (key.Provider == DownloadStore.Gog)
            {
                foreach (var proof in _pendingArchiveInstalls)
                    if (!installations.Contains(proof) && Matches(proof.Archive.Target) && proof.Archive.Generation == key.Package)
                        return proof.Published ? ArchiveUse.Completion : ArchiveUse.SavePending;

                // A handoff acknowledges receipt metadata. Never use the active-job
                // product fallback for a historic installation without a generation.
                // An unfinished InstallCleanup operation is protected by the receipt itself.
                if (_pendingArchiveJobs.Any(job => !acknowledged.Contains(job) && (ExactReference(job) ||
                    job.HasPreparedOriginalCompletion && job.PreparedOriginals?.Generation == null &&
                    Matches(job.ArchiveTarget) && SameRevision(job.StoreGameId, job.Revision))))
                    return ArchiveUse.Completion;
                if (_pendingGogStaging.Any(r => r.Archive is { } a && Matches(a.Target) &&
                    (a.RelativeReceipt == null ? SameRevision(r.GameId, r.Revision) :
                        a.RelativeReceipt.EndsWith(GogArchivePackageReceipt.Prefix + key.Package + ".json", StringComparison.Ordinal))))
                    return ArchiveUse.Staging;
            }

            foreach (var job in _jobs)
            {
                if (job.Store != key.Provider || CanRemoveHistory(job) && !job.GogArchivePendingAfterInstall) continue;
                if (job.Store == DownloadStore.Gog)
                {
                    if (!ExactReference(job) && !NeedsUnboundSource(job)) continue;
                    if (job.HasUnconfirmedGogInstallation) return ArchiveUse.SavePending;
                    if (job.GogArchivePendingAfterInstall) return ArchiveUse.ArchiveRetry;
                    if (job.State == DownloadState.Paused) return ArchiveUse.Paused;
                    if (job.State is DownloadState.RepairRequired or DownloadState.Failed) return ArchiveUse.Recovery;
                    if (job.ArchiveDownload != null) return ArchiveUse.Download;
                    if (job.State == DownloadState.InstallationPending) return ArchiveUse.PendingInstallation;
                    return ArchiveUse.Installation;
                }
                if (job.LocalArchive?.Source?.Key is { } local && local.Archive.ToString("N") == key.Archive &&
                    local.Product.ToString("N") == key.Product && local.Package.ToString("N") == key.Package)
                    return ArchiveUse.Installation;
                if (job.Itch?.ArchivedSource is { } source && source.Target.Id.ToString("N") == key.Archive &&
                    source.Generation.ToString("N") == key.Package) return ArchiveUse.Installation;
                if (job.Itch?.Archive is { } order && order.Target.Id.ToString("N") == key.Archive &&
                    job.StoreGameId == key.Product) return ArchiveUse.Download;
            }
            // A transfer can still publish new sources before its final job is known.
            if (key.Provider == DownloadStore.Gog && _active is { Job.Store: DownloadStore.Gog, Installing: false })
                return ArchiveUse.ActiveTransfer;
            if (key.Provider == DownloadStore.Gog && (_active?.Installing == true ||
                _exclusiveInstallAccess && _removing == null))
                return ArchiveUse.Reserved;
            return ArchiveUse.None;
        }

        bool Matches(GogArchiveTarget? target) =>
            target?.Identity?.StartsWith("v1:" + key.Archive + ":", StringComparison.Ordinal) == true;

        bool SameRevision(string? product, string revision) =>
            product == key.Product && (key.Revision == null || revision.Length == 0 || revision == key.Revision);

        bool NeedsUnboundSource(DownloadJob job)
        {
            if (!Matches(job.ArchiveTarget ?? job.ArchiveDownload?.Target) ||
                job.PublishedArchiveGeneration != null || job.InstalledArchiveGeneration != null ||
                job.PreparedOriginals?.Generation != null) return false;
            if (job.GogArchivePendingAfterInstall) return SameRevision(job.StoreGameId, job.Revision);
            if (job.ArchiveDownload is { } download)
                return download.Generations.IsEmpty && SameRevision(download.Product.Id, download.ProviderRevision);
            // Without a plan a pending library save compares only the installation token.
            // Other unfinished legacy jobs may still resolve a source for the whole product.
            return job.GogPlan == null && job.State != DownloadState.Completed && job.StoreGameId == key.Product &&
                !HasPreparedReplacement(job);
        }

        // An unregistered original has no package revision to compare against.
        // A legacy pending installation with the exact replacement identity can use
        // that separate package. Cleanup still verifies both complete sets under the
        // archive lease before moving anything. Unresolved jobs remain protected.
        bool HasPreparedReplacement(DownloadJob job) =>
            replacement is { Evidence: GogArchiveReceiptEvidence.Provider, Management: GogArchiveManagement.Confirmed } &&
            job is { State: DownloadState.InstallationPending, PayloadReady: true, HasUnconfirmedGogInstallation: false } &&
            replacement.ArchiveId == key.Archive && replacement.Assignment.ProductId == key.Product &&
            job.Platform == GogInstallerArchive.GetPlatformName(replacement.Platform) && job.Revision == replacement.PackageRevision &&
            (job.PayloadRevision == replacement.PayloadRevision || job.PayloadRevision == replacement.PackageRevision);

        bool ExactReference(DownloadJob job) =>
            UsesPreparedSource(job, key.Archive, generation: key.Package) ||
            Matches(job.ArchiveTarget ?? job.ArchiveDownload?.Target) &&
            (job.PublishedArchiveGeneration == key.Package || job.InstalledArchiveGeneration == key.Package ||
             job.PreparedOriginals?.Generation == key.Package || job.ArchiveDownload?.Generations.Contains(key.Package) == true);
    }

    private static bool UsesPreparedSource(DownloadJob job, string archive, string? directory = null, string? generation = null) =>
        job.KeepsPreparedGogSources && job.GogPlan!.Components.Any(component =>
            component.Archive is { } source && source.Archive == archive &&
            (directory == null || source.Directory == directory) && (generation == null || source.Generation == generation));
}
