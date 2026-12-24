using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using Retromind.Helpers;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.LocalInstall;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;

namespace Retromind.Services.Downloads;

public sealed partial class DownloadManagerService
{
    private ArchivePackageKey? _removing;

    // Reserve before taking the nonblocking archive lease. No queue lock over archive I/O.
    internal IDisposable? ReserveRemoval(ArchivePackageKey key) => ReserveRemoval(key, [], null);

    internal IDisposable? ReserveRemovalPlan(ArchiveRemovalPlan plan, Guid? itchReplacement = null)
    {
        lock (_gate)
        {
            if (GetRemovalUse(plan, null, itchReplacement) != ArchiveUse.None || TryBeginExclusiveInstallAccess(null) is not { } access)
                return null;
            _removing = ManualUsageKey(plan);
            return access;
        }
    }

    internal ArchiveUse GetRemovalUse(ArchiveRemovalPlan plan) => GetRemovalUse(plan, null);

    internal ArchiveUse GetRemovalUse(ArchiveRemovalPlan plan, GogArchivePackageReceipt? replacement, Guid? itchReplacement = null)
    {
        lock (_gate)
        {
            var use = GetArchiveUse(ManualUsageKey(plan), [], replacement, manual: true, itchReplacement: itchReplacement);
            if (use != ArchiveUse.None) return use;
            return ExternalSourceUse(plan.Files.Select(file => (Path.Combine(plan.Root, plan.Directory, file.Name), file.Current)).ToArray(), plan.Key.Provider == DownloadStore.Itch);
        }
    }

    private ArchiveUse ExternalSourceUse((string Path, LinuxFileSystemHelper.FileStamp? Stamp)[] files, bool includeItch = true)
    {
        foreach (var job in _jobs.Where(job => includeItch && !CanRemoveHistory(job) && job.Itch?.LocalSource != null))
        {
            var source = job.Itch!.LocalSource!;
            if (StoreInstallPathHelper.TryResolveStoredPath(source.Path, out var path, _itchDataRoot ?? AppPaths.DataRoot) &&
                files.Any(file => FileSystemPathIdentity.Equals(path, file.Path) ||
                    file.Stamp is { } stamp && stamp.Identity.Inode == source.Inode && stamp.Size == source.Length &&
                    stamp.ChangeSeconds == source.ChangeSeconds && stamp.ChangeNanoseconds == source.ChangeNanoseconds &&
                    stamp.WriteSeconds == source.WriteSeconds && stamp.WriteNanoseconds == source.WriteNanoseconds))
                return SourceUse(job);
        }
        foreach (var job in _jobs.Where(job => !CanRemoveHistory(job) && job.LocalArchive?.External != null))
        {
            var external = job.LocalArchive!.External!;
            if (external.Identities?.Any(identity => files.Any(file => file.Stamp is { } actual &&
                ArchiveFileEvidence.SameEntry(identity, actual.Identity, ArchiveBinding.Remounted))) == true)
                return SourceUse(job);
            if (!StoreInstallPathHelper.TryResolveStoredPath(external.Entry, out var entry, _itchDataRoot ?? AppPaths.DataRoot))
                continue;
            var directory = Path.GetDirectoryName(entry)!;
            if (files.Any(file => FileSystemPathIdentity.Equals(file.Path, entry)) ||
                job.Platform == "windows" && InstallerPartNames.MatchCompanions(Path.GetFileName(entry), files
                    .Where(file => FileSystemPathIdentity.Equals(directory, Path.GetDirectoryName(file.Path)))
                    .Select(file => Path.GetFileName(file.Path)).ToArray()).Length != 0)
                return SourceUse(job);
        }
        return ArchiveUse.None;
    }

    internal IDisposable? ReserveLocalTransfer(LocalTransferKind kind, string root, string? archive,
        (string Path, LinuxFileSystemHelper.FileStamp Stamp)[] files)
    {
        lock (_gate)
        {
            if (!_loaded || _persistenceFailed || _stopping ||
                ExternalSourceUse(files.Select(file => (Path.Combine(root, file.Path), (LinuxFileSystemHelper.FileStamp?)file.Stamp)).ToArray()) != ArchiveUse.None)
                return null;
            // The provider writer lease serializes publication/cleanup. Only
            // actual source consumers and an executing installation need the
            // queue reservation here. Unresolved legacy GOG jobs still need
            // their confirmed archive until they have an executable plan.
            if (kind == LocalTransferKind.Gog && (archive == null || files.Any(file => IsGogArchiveSourceInUse(archive,
                    Path.GetDirectoryName(file.Path) is { Length: > 0 } dir ? dir : ".")) ||
                _jobs.Any(job => job.Store == DownloadStore.Gog && !CanRemoveHistory(job) &&
                    job.GogPlan == null && (job.ArchiveTarget == null ||
                        job.ArchiveTarget.Identity?.StartsWith("v1:" + archive + ":", StringComparison.Ordinal) == true))))
                return null;
            return TryBeginExclusiveInstallAccess(null);
        }
    }

    // A transfer acknowledged under the archive lease no longer needs the source.
    // The durable receipt already carries its completion, even before the queue is saved.
    internal IDisposable? ReserveRemoval(ArchivePackageKey key, IReadOnlyCollection<DownloadJob> acknowledged,
        GogArchivePackageReceipt? replacement, ArchiveRemovalPlan? plan = null)
    {
        lock (_gate)
        {
            if ((plan != null ? GetRemovalUse(plan, replacement) : GetArchiveUse(key, acknowledged, replacement)) != ArchiveUse.None ||
                TryBeginExclusiveInstallAccess(null) is not { } access)
                return null;
            _removing = key;
            return access;
        }
    }

    private bool RemovalConflict(DownloadJob job) => _removing is { } key && job.Store == key.Provider &&
        (job.StoreGameId == key.Product || UsesPreparedSource(job, key.Archive, generation: key.Package) ||
         job.ArchiveDownload?.Generations.Contains(key.Package) == true);

    // Also called under the lease. Callers holding _gate must never wait for an archive lock.
    internal ArchiveUse GetArchiveUse(ArchivePackageKey key) => GetArchiveUse(key, [], null);

    internal ArchiveUse GetArchiveUse(ArchivePackageKey key, Guid? itchReplacement) => GetArchiveUse(key, [], null, itchReplacement: itchReplacement);

    internal ArchiveUse GetManualArchiveUse(ArchivePackageKey key) => GetArchiveUse(key, [], null, manual: true);

    // Even when a damaged receipt cannot supply the visible package key, its
    // exact metadata filename identifies existing queue references to that generation.
    private static ArchivePackageKey ManualUsageKey(ArchiveRemovalPlan plan)
    {
        var name = Path.GetFileName(plan.Registration);
        var prefix = GogArchivePackageReceipt.Prefix;
        if (plan.Key.Provider == DownloadStore.Gog && name != null &&
            name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal) &&
            name.Length == prefix.Length + 64 + 5)
        {
            var generation = name.Substring(prefix.Length, 64);
            if (generation.All(Uri.IsHexDigit)) return plan.Key with { Package = generation };
        }
        return plan.Key;
    }

    private ArchiveUse GetArchiveUse(ArchivePackageKey key, IReadOnlyCollection<DownloadJob> acknowledged,
        GogArchivePackageReceipt? replacement, bool manual = false, Guid? itchReplacement = null)
    {
        var publication = replacement != null;
        lock (_gate)
        {
            if (!_loaded || _persistenceFailed || _stopping) return ArchiveUse.QueueUnavailable;
            if (key.Provider == DownloadStore.Gog)
            {
                // Administrative claims no longer reserve a file. An actual
                // unfinished archive/staging handoff still protects its source.
                if (_pendingArchiveJobs.Any(job => job.CanRetryGogArchive && !acknowledged.Contains(job) &&
                    (ExactReference(job) || job.InstalledArchiveGeneration == null &&
                        Matches(job.ArchiveTarget) && SameRevision(job.StoreGameId, job.Revision))))
                    return ArchiveUse.ArchiveRetry;
                if (_pendingGogStaging.Any(r => r.Archive is { } a && Matches(a.Target) &&
                    (a.RelativeReceipt == null ? SameRevision(r.GameId, r.Revision) :
                        a.RelativeReceipt.EndsWith(GogArchivePackageReceipt.Prefix + key.Package + ".json", StringComparison.Ordinal)) ||
                    r.AwaitingArchive is { } target && Matches(target) && SameRevision(r.GameId, r.Revision)))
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
                    return SourceUse(job);
                if (job.LocalArchive?.Family?.Any(step => step.Phase != LocalArchiveInstallPhase.Applied &&
                    step.Source.Key.Archive.ToString("N") == key.Archive && step.Source.Key.Product.ToString("N") == key.Product &&
                    step.Source.Key.Package.ToString("N") == key.Package) == true) return SourceUse(job);
                if (job.Itch?.ArchivedSource is { } source && source.Target.Id.ToString("N") == key.Archive &&
                    source.Generation.ToString("N") == key.Package) return SourceUse(job);
                if (job.Itch?.Archive is { } order && order.Target.Id.ToString("N") == key.Archive &&
                    job.Id.ToString("N") == key.Package) return ArchiveUse.Download;
                // A combined job whose own verified generation is already
                // registered recovers that exact source by job ID. It cannot
                // still need the predecessor to finish its installation.
                if (job.Itch?.Archive is { Only: false } combined && job.Id != itchReplacement && combined.Target.Id.ToString("N") == key.Archive &&
                    job.StoreGameId == key.Product) return SourceUse(job);
            }
            // A transfer can still publish new sources before its final job is known.
            if (key.Provider == DownloadStore.Gog && _active is { Job.Store: DownloadStore.Gog, Installing: false } transfer &&
                (!manual || transfer.Job.StoreGameId == null || ExactReference(transfer.Job) ||
                    transfer.Job.StoreGameId == key.Product &&
                    (NeedsUnboundSource(transfer.Job) || SameRevision(transfer.Job.StoreGameId, transfer.Job.Revision))))
                return ArchiveUse.ActiveTransfer;
            if (_active?.Installing == true || _exclusiveInstallAccess && _removing == null)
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
                job.PublishedArchiveGeneration != null || job.InstalledArchiveGeneration != null) return false;
            if (job.GogArchivePendingAfterInstall) return SameRevision(job.StoreGameId, job.Revision);
            if (job.ArchiveDownload is { } download)
                return download.Generations.IsEmpty && SameRevision(download.Product.Id, download.ProviderRevision);
            if (publication && !job.PayloadReady) return false;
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
            UsesPreparedSource(job, key.Archive, generation: key.Package, actualOnly: true) ||
            (job.GogPlan == null || job.GogArchivePendingAfterInstall || job.HasUnconfirmedGogInstallation) &&
            Matches(job.ArchiveTarget ?? job.ArchiveDownload?.Target) &&
            (job.PublishedArchiveGeneration == key.Package || job.InstalledArchiveGeneration == key.Package);
    }

    // A completed, authorized retirement supersedes only administrative acknowledgements
    // for the exact generation. Published library results remain in the library,
    // and pending staging / actual source users are excluded by the reservation.
    internal bool FinishArchiveRemoval(ArchiveRemovalPlan plan)
    {
        lock (_gate)
        {
            var key = ManualUsageKey(plan);
            if (_removing != key || GetManualArchiveUse(key) != ArchiveUse.None) return false;
            bool Matches(GogArchiveTarget? target) =>
                target?.Identity?.StartsWith("v1:" + key.Archive + ":", StringComparison.Ordinal) == true;
            var jobs = _pendingArchiveJobs.Where(job => !Matches(job.ArchiveTarget ?? job.ArchiveDownload?.Target) ||
                job.StoreGameId != key.Product ||
                job.PublishedArchiveGeneration != key.Package && job.InstalledArchiveGeneration != key.Package).ToArray();
            if (jobs.Length == _pendingArchiveJobs.Count) return true;
            if (!Persist(_jobs.ToList(), _queuePaused, jobs)) return false;
            _pendingArchiveJobs = jobs;
            PublishChanged();
            return true;
        }
    }

    private static ArchiveUse SourceUse(DownloadJob job) => job.State switch
    {
        DownloadState.Paused => ArchiveUse.Paused,
        DownloadState.RepairRequired when job.Reason == DownloadReason.SavePending => ArchiveUse.SavePending,
        DownloadState.RepairRequired or DownloadState.Failed => ArchiveUse.Recovery,
        DownloadState.InstallationPending => ArchiveUse.PendingInstallation,
        _ => ArchiveUse.Installation
    };

    private static bool NeedsComponentSource(GogPreparedInstallComponent component) =>
        !component.IsSatisfied && component.State is not (GogInstallComponentState.Skipped or GogInstallComponentState.Cancelled);

    private static bool UsesPreparedSource(DownloadJob job, string archive, string? directory = null, string? generation = null, bool actualOnly = false) =>
        job.KeepsPreparedGogSources && job.GogPlan!.Components.Any(component =>
            (!actualOnly || NeedsComponentSource(component)) && component.Archive is { } source && source.Archive == archive &&
            (directory == null || source.Directory == directory) && (generation == null || source.Generation == generation));
}
