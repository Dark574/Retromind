using System;
using System.Linq;
using Retromind.Helpers;
using Retromind.Services;
using Retromind.Services.LocalArchive;

namespace Retromind.Services.Downloads;

public sealed partial class DownloadManagerService
{
    internal bool IsLocalArchivePackageInUse(LocalArchivePackageKey key)
    {
        lock (_gate)
            return !_loaded || _persistenceFailed || _jobs.Any(job =>
                job.LocalArchive?.Source?.Key == key && !CanRemoveHistory(job));
    }

    internal bool EnqueueLocalArchive(Guid id, string item, string platform, LocalArchiveInstallPlan plan)
    {
        lock (_gate)
        {
            var job = new DownloadJob(id, item, DownloadStore.Local, DownloadKind.Installation, plan.Revision,
                false, true, true, DownloadState.Queued, PayloadReady: true, Platform: platform, LocalArchive: plan);
            if (!_loaded || _stopping || _persistenceFailed || _exclusiveInstallAccess || !DownloadQueueStore.IsValid(job) ||
                plan.Additional && IsPlayingLocked(item) ||
                _jobs.Any(other => !CanRemoveHistory(other) && (other.ItemId == item ||
                    other.LocalArchive is { } local && (FileSystemPathIdentity.Equals(local.Target, plan.Target) ||
                        plan.Additional && local.Additional && plan.PrefixIdentity != null && local.PrefixIdentity == plan.PrefixIdentity) ||
                    other.GogPlan?.Local is { } gog && FileSystemPathIdentity.Equals(gog.Path, plan.Target))))
                return false;
            var next = _jobs.ToList();
            if (next.Count == DownloadQueueStore.Capacity)
            {
                var history = next.FindIndex(CanRemoveHistory);
                if (history < 0)
                    return false;
                next.RemoveAt(history);
            }
            next.Add(job);
            return Save(next);
        }
    }

    internal static bool CanContinueLocalArchive(DownloadJob job) => job is
    {
        State: DownloadState.RepairRequired,
        LocalArchive.Phase: LocalArchiveInstallPhase.Ready or LocalArchiveInstallPhase.ChooseStart or LocalArchiveInstallPhase.SavePending or LocalArchiveInstallPhase.Failed
    };

    internal static bool CanEndLocalArchive(DownloadJob job) =>
        job.State == DownloadState.RepairRequired && job.LocalArchive is { HasResult: false };

    internal bool ContinueLocalArchive(Guid id, bool end)
    {
        lock (_gate)
        {
            if (_stopping || _persistenceFailed || _active?.Id == id ||
                _jobs.Find(job => job.Id == id) is not { LocalArchive: { } plan } job)
                return false;
            if (plan.Additional && LaunchProcessOwnership.HasRunningSession(id))
                return false;
            if (end)
                return CanEndLocalArchive(job) && Update(job with
                {
                    State = DownloadState.Cancelled, Reason = DownloadReason.None, InstallRequested = false, OverrideWindow = false
                });
            if (!CanContinueLocalArchive(job) || GameplayPauseApplies)
                return false;
            if (!Update(job with { State = DownloadState.Queued, Reason = DownloadReason.None, InstallRequested = true, OverrideWindow = true,
                LocalArchive = plan.Phase == LocalArchiveInstallPhase.Failed ? plan with
                { Phase = LocalArchiveInstallPhase.Ready, ExitCode = null } : plan }))
                return false;
            _blockedUntil.Remove(id);
            return true;
        }
    }

    internal bool CheckpointLocalArchive(Guid id, LocalArchiveInstallPhase phase, string? directory = null,
        string? start = null, string? startIdentity = null, string? resultPrefix = null)
    {
        lock (_gate)
        {
            if (_active is not { Installing: true } active || active.Id != id || _persistenceFailed ||
                _jobs.Find(job => job.Id == id) is not { State: DownloadState.Installing, LocalArchive: { } plan } job ||
                (plan.Phase, phase) is not (
                    (LocalArchiveInstallPhase.Ready, LocalArchiveInstallPhase.Started) or
                    (LocalArchiveInstallPhase.Started, LocalArchiveInstallPhase.ChooseStart) or
                    (LocalArchiveInstallPhase.ChooseStart, LocalArchiveInstallPhase.SavePending)))
                return false;
            var changed = job with { LocalArchive = plan with
            { Phase = phase, TargetIdentity = directory ?? plan.TargetIdentity, Start = start, StartIdentity = startIdentity,
                PrefixIdentity = resultPrefix ?? plan.PrefixIdentity } };
            return DownloadQueueStore.IsValid(changed) && Update(changed);
        }
    }

    internal bool CompleteLocalAdditional(Guid id, DownloadReason reason, int? exitCode = null)
    {
        lock (_gate)
        {
            if (_active is not { Installing: true } active || active.Id != id || _persistenceFailed ||
                _jobs.Find(job => job.Id == id) is not { State: DownloadState.Installing,
                    LocalArchive: { Additional: true, Phase: LocalArchiveInstallPhase.Started } plan } job)
                return false;
            var phase = reason == DownloadReason.LocalAdditionalFailed ? LocalArchiveInstallPhase.Failed : LocalArchiveInstallPhase.Applied;
            var changed = job with { Reason = reason, LocalArchive = plan with { Phase = phase, ExitCode = exitCode } };
            return DownloadQueueStore.IsValid(changed) && Update(changed);
        }
    }

    internal bool IsLocalAdditionalReserved(string item)
    {
        lock (_gate)
            return _jobs.Exists(job => job.ItemId == item && job.LocalArchive is { Additional: true } &&
                !CanRemoveHistory(job));
    }

    private static DownloadJob RecoverLocalArchive(DownloadJob job)
    {
        var plan = job.LocalArchive!;
        if (plan is { Additional: true, Phase: LocalArchiveInstallPhase.Applied })
            return job with { State = DownloadState.Completed, InstallRequested = false, OverrideWindow = false };
        if (plan is { Additional: true, Phase: LocalArchiveInstallPhase.Failed } && job.State != DownloadState.Cancelled)
            return RestoreRepair(job with { Reason = DownloadReason.LocalAdditionalFailed });
        if (job.State is not (DownloadState.Installing or DownloadState.Downloading) && plan.Phase != LocalArchiveInstallPhase.Started)
            return job;
        return RestoreRepair(job with
        {
            Reason = plan.Phase switch
            {
                LocalArchiveInstallPhase.Started or LocalArchiveInstallPhase.Uncertain => DownloadReason.LocalInstallationUncertain,
                LocalArchiveInstallPhase.ChooseStart => DownloadReason.LocalChooseStartFile,
                LocalArchiveInstallPhase.SavePending => DownloadReason.SavePending,
                _ => DownloadReason.InstallInterrupted
            },
            LocalArchive = plan.Phase == LocalArchiveInstallPhase.Started ? plan with { Phase = LocalArchiveInstallPhase.Uncertain } : plan
        });
    }

    private DownloadJob ConfirmLocalArchive(DownloadJob job)
    {
        if (job is not { State: DownloadState.RepairRequired, LocalArchive: { Phase: LocalArchiveInstallPhase.SavePending } plan } ||
            _publishedLocalArchive?[job.ItemId].Where(item => item.Store == DownloadStore.Local).Take(2).ToArray() is not [var saved] ||
            saved.StoreGameId != plan.Source!.Key.Product.ToString("N") || saved.Platform != job.Platform ||
            saved.ArchiveGeneration != plan.Source!.Key.Package.ToString("N") || saved.Receipt != plan.Receipt(job.Id))
            return job;
        return job with
        {
            State = DownloadState.Completed, Reason = DownloadReason.None, InstallRequested = false, OverrideWindow = false,
            LocalArchive = plan with { Phase = LocalArchiveInstallPhase.Applied }
        };
    }
}
