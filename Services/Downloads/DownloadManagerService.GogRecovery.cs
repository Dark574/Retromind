using System;
using System.Linq;
using Retromind.Services.Stores.Gog;

namespace Retromind.Services.Downloads;

public sealed partial class DownloadManagerService
{
    private ILookup<string, InstalledGameVersion>? _publishedLocalArchive;
    private ILookup<string, InstalledGameVersion>? _publishedLocalArchiveDlcs;
    internal static bool CanDecideGogRecovery(DownloadJob job, GogInstallDecision decision)
    {
        if (job.GogPlan is not { IsCheckpointed: true } plan)
            return false;
        if (plan.StopAfterCurrent)
            return decision == GogInstallDecision.Save && job.State == DownloadState.RepairRequired && plan.HasPendingSave;
        if (decision == GogInstallDecision.Abandon)
            return job.State is DownloadState.RepairRequired or DownloadState.Installing ||
                plan.HasStarted && plan.Decision != GogInstallDecision.None &&
                job.State is DownloadState.Downloading or DownloadState.Queued or DownloadState.Paused or DownloadState.WaitingForWindow;
        if (job.State != DownloadState.RepairRequired || plan.Decision != GogInstallDecision.None)
            return false;
        if (decision == GogInstallDecision.Save)
            return plan.HasPendingSave || job.Reason == DownloadReason.SavePending;
        if (plan.HasPendingSave)
            return false;

        var next = plan.Next;
        if (plan.IsStandaloneDlc)
            return (decision, next?.State) is (GogInstallDecision.Continue, GogInstallComponentState.Ready) or
                (GogInstallDecision.Retry, GogInstallComponentState.Failed);
        return decision switch
        {
            GogInstallDecision.Continue => job.Reason == DownloadReason.GogRecoveredSourceReady && plan.Base.State == GogInstallComponentState.Ready ||
                plan.Local != null && !plan.HasStarted && plan.Base.State == GogInstallComponentState.Ready ||
                plan.Base.State == GogInstallComponentState.Applied && plan.ExecutionOrder().Count > 0 &&
                next?.State is not (GogInstallComponentState.Failed or GogInstallComponentState.Uncertain),
            GogInstallDecision.Retry => next is { State: GogInstallComponentState.Failed },
            GogInstallDecision.Redownload => next is { State: GogInstallComponentState.Failed } && job.ArchiveDownload == null && plan.Local == null,
            GogInstallDecision.Skip => next != null && next != plan.Base &&
                next.State is GogInstallComponentState.Failed or GogInstallComponentState.Uncertain,
            GogInstallDecision.ReleaseBlocked => plan.Dlcs!.Any(part => part.State == GogInstallComponentState.Blocked),
            GogInstallDecision.AcceptUnknown => plan.Base.IsSatisfied && plan.UnverifiedDependents.Any() &&
                next?.State is not (GogInstallComponentState.Failed or GogInstallComponentState.Uncertain),
            _ => false
        };
    }

    internal bool DecideGogRecovery(Guid id, GogInstallDecision decision, DownloadJob? expected = null)
    {
        lock (_gate)
        {
            if (_stopping || _persistenceFailed || _jobs.Find(job => job.Id == id) is not { } job ||
                expected != null && expected != job && decision != GogInstallDecision.Abandon || !CanDecideGogRecovery(job, decision))
                return false;
            var plan = job.GogPlan!;
            if (decision == GogInstallDecision.Abandon)
                return Update(_active?.Id == id
                    ? job with { GogPlan = plan with { StopAfterCurrent = true } }
                    : AbortGogFamily(job, plan));
            if (_active?.Id == id || GameplayPauseApplies && decision != GogInstallDecision.Save)
                return false;

            if (decision == GogInstallDecision.Skip)
            {
                var part = plan.Next!;
                // A failed attempt can have changed files even when its old library metadata is still present.
                plan = plan.WithComponent(part with { State = GogInstallComponentState.Skipped,
                    Completion = null, Problem = GogInstallProblem.UserSkipped }).SettleBlocked();
            }
            if (decision == GogInstallDecision.ReleaseBlocked)
                plan = plan with { Dlcs = plan.Dlcs!.Select(part => part.State == GogInstallComponentState.Blocked
                    ? part with { State = GogInstallComponentState.Skipped, Problem = GogInstallProblem.NoLongerRequired }
                    : part).ToArray() };
            if (decision == GogInstallDecision.AcceptUnknown)
                plan = (plan with { DependencyApproval = plan.DependencyBinding() }).SettleBlocked();
            if (decision is GogInstallDecision.Skip or GogInstallDecision.ReleaseBlocked or GogInstallDecision.AcceptUnknown)
                decision = GogInstallDecision.Continue;

            if (!Update(job with { GogPlan = plan with { Decision = decision }, State = DownloadState.Queued,
                    Reason = DownloadReason.None, InstallRequested = decision != GogInstallDecision.Redownload,
                    Automatic = false, OverrideWindow = decision != GogInstallDecision.Redownload, RetryAt = null }))
                return false;
            _blockedUntil.Remove(id);
            return true;
        }
    }

    private static DownloadJob RecoverGogFamily(DownloadJob job, GogPreparedInstallPlan plan)
    {
        var recovered = MarkUnknownGogComponents(plan) with { Decision = GogInstallDecision.None };
        if (recovered.StopAfterCurrent)
            return AbortGogFamily(job, recovered);
        if (plan.Local == null && !recovered.HasStarted && plan.Decision == GogInstallDecision.None)
            return RestorePendingInstallation(job with { GogPlan = recovered });
        return RestoreRepair(job with { GogPlan = recovered, Reason = FamilyReason(recovered) });
    }

    private static DownloadJob SettleGogFamilyExecution(DownloadJob job, GogPreparedInstallPlan current,
        DownloadOutcome outcome, bool deferred, bool interrupted)
    {
        if (deferred)
            return job;
        if (current.Local != null && !current.HasStarted && interrupted)
            return job.State == DownloadState.Cancelled ? AbortGogFamily(job, current) : job;
        if (current.Local != null && outcome.State == DownloadState.WaitingForGame && !interrupted)
            return job;
        var plan = MarkUnknownGogComponents(current) with { Decision = GogInstallDecision.None };
        if (plan.Base.IsSatisfied)
            plan = plan.SettleBlocked();
        if (plan.IsStandaloneDlc && plan.IsSettled && outcome.State == DownloadState.Completed && !interrupted)
            return FinishGogFamily(job with { GogPlan = plan with { StopAfterCurrent = false } });
        if (plan.StopAfterCurrent)
            return AbortGogFamily(job, plan);
        if (plan.IsSettled && outcome.State == DownloadState.Completed && !interrupted)
            return FinishGogFamily(job with { GogPlan = plan });
        if (current.Decision == GogInstallDecision.Redownload && interrupted)
            return job;
        return RestoreRepair(job with
        {
            GogPlan = plan,
            Reason = outcome.Reason is DownloadReason.None or DownloadReason.InstallInterrupted or DownloadReason.GogInstallationPartial
                ? FamilyReason(plan) : outcome.Reason
        });
    }

    private static GogPreparedInstallPlan MarkUnknownGogComponents(GogPreparedInstallPlan plan)
    {
        foreach (var part in plan.Components.Where(part => part.State == GogInstallComponentState.Started))
            plan = plan.WithComponent(part with { State = GogInstallComponentState.Uncertain });
        return plan;
    }

    private static DownloadReason FamilyReason(GogPreparedInstallPlan plan) => plan.HasPendingSave ? DownloadReason.SavePending :
        plan.Components.Any(part => part.State == GogInstallComponentState.Uncertain) ? DownloadReason.GogInstallationUncertain :
        plan.Components.Any(part => part.State == GogInstallComponentState.Blocked) ? DownloadReason.GogDependencyBlocked :
        plan.HasSavedWork ? DownloadReason.GogInstallationPartial : DownloadReason.InstallInterrupted;

    private static DownloadJob AbortGogFamily(DownloadJob job, GogPreparedInstallPlan plan)
    {
        if (plan.HasPendingSave)
            return RestoreRepair(job with
            {
                GogPlan = plan with { Decision = GogInstallDecision.None, StopAfterCurrent = true },
                Reason = DownloadReason.SavePending
            });
        foreach (var part in plan.Components.Where(part => part.State is GogInstallComponentState.Ready or
                     GogInstallComponentState.Pending or GogInstallComponentState.Blocked))
            plan = plan.WithComponent(part with { State = GogInstallComponentState.Cancelled });
        return job with { GogPlan = plan with { Decision = GogInstallDecision.None, StopAfterCurrent = false },
            State = DownloadState.Cancelled, Reason = DownloadReason.None, InstallRequested = false, RepairRequested = false,
            OverrideWindow = false, PreparedDlcs = null };
    }

    private static DownloadJob FinishGogFamily(DownloadJob job) => job with
    {
        State = DownloadState.Completed,
        Reason = job.GogPlan!.IsApplied ? DownloadReason.None : DownloadReason.GogInstallationLimited,
        InstallRequested = false, RepairRequested = false, OverrideWindow = false, PreparedDlcs = null, PendingInstallation = null
    };
}
