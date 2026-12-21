using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class DownloadManagerViewModel
{
    public bool HasGogRecoveryActions => ShowGogContinue || ShowGogLocalRetry || ShowGogRedownload || ShowGogSkip ||
        ShowGogEnd || ShowGogSave || ShowGogReleaseBlocked || ShowGogAcceptUnknown;

    private static string? RecoveryHint(GogPreparedInstallPlan plan) => plan switch
    {
        { IsStandaloneDlc: true, HasPendingSave: true } => T("Downloads.Gog.PendingDlcSaveHint", "Save the add-on installation result. The installer will not run again."),
        { StopAfterCurrent: true } => T("Downloads.Gog.StopAfterCurrent", "The current installer will finish. No further installers will start."),
        { HasPendingSave: true } => T("Downloads.Gog.PendingSaveHint", "Save the installation result before continuing. This does not run an installer."),
        { Local: not null, Next.State: GogInstallComponentState.Uncertain } => T("Downloads.Gog.ArchiveUncertain",
            "The installer started, but its result could not be confirmed. Review the game folder before ending the job or making a new installation."),
        { Next.State: GogInstallComponentState.Uncertain } => T("Downloads.Gog.UncertainHint",
            "The installer started, but its result could not be confirmed. Review the installation. You can end this update and use the game's repair actions if needed."),
        _ => null
    };

    public string GogContinueLabel => Selected?.Job is { GogPlan.IsStandaloneDlc: true }
        ? T("Downloads.Gog.DlcRecheck", "Check local source and install") :
        Selected?.Job is { GogPlan.Local: not null, Reason: DownloadReason.GogPreparedSourceUnavailable or
        DownloadReason.ArchiveVolumeMissing or DownloadReason.ArchiveVolumeDifferent or DownloadReason.ArchiveVolumeUnverified }
        ? T("Downloads.Gog.ArchiveRecheck", "Check local sources again") : T("Downloads.Gog.Continue", "Continue installation");
    public string GogAcceptUnknownLabel => T("Downloads.Gog.AcceptUnknown", "Continue despite unknown dependencies");
    public string GogLocalRetryLabel => T("Downloads.Gog.RetryLocal", "Retry with local installer");
    public string GogRedownloadLabel => T("Downloads.Gog.Redownload", "Download installer again");
    public string GogSkipLabel => T("Downloads.Gog.Skip", "Skip add-on");
    public string GogEndLabel => Selected?.Job.GogPlan?.IsStandaloneDlc == true
        ? T("Downloads.Gog.EndDlc", "End add-on installation") : T("Downloads.Gog.End", "End remaining installation");
    public string GogSaveLabel => T("Downloads.Gog.Save", "Save installation result");
    public string GogReleaseBlockedLabel => T("Downloads.Gog.ReleaseBlocked", "Omit blocked add-ons");

    public IAsyncRelayCommand GogContinue { get; private set; } = null!;
    public IAsyncRelayCommand GogLocalRetry { get; private set; } = null!;
    public IAsyncRelayCommand GogRedownload { get; private set; } = null!;
    public IAsyncRelayCommand GogSkip { get; private set; } = null!;
    public IAsyncRelayCommand GogEnd { get; private set; } = null!;
    public IAsyncRelayCommand GogSave { get; private set; } = null!;
    public IAsyncRelayCommand GogReleaseBlocked { get; private set; } = null!;
    public IAsyncRelayCommand GogAcceptUnknown { get; private set; } = null!;

    public bool ShowGogContinue => CanShow(GogInstallDecision.Continue);
    public bool ShowGogLocalRetry => CanShow(GogInstallDecision.Retry);
    public bool ShowGogRedownload => CanShow(GogInstallDecision.Redownload);
    public bool ShowGogSkip => CanShow(GogInstallDecision.Skip);
    public bool ShowGogEnd => CanShow(GogInstallDecision.Abandon);
    public bool ShowGogSave => CanShow(GogInstallDecision.Save);
    public bool ShowGogReleaseBlocked => CanShow(GogInstallDecision.ReleaseBlocked);
    public bool ShowGogAcceptUnknown => CanShow(GogInstallDecision.AcceptUnknown);

    private bool CanShow(GogInstallDecision decision) => Selected is { } selected &&
        DownloadManagerService.CanDecideGogRecovery(selected.Job, decision);

    private void InitializeGogRecoveryCommands(Func<string, Task<bool>> confirm)
    {
        GogContinue = Create(GogInstallDecision.Continue);
        GogLocalRetry = Create(GogInstallDecision.Retry);
        GogRedownload = Create(GogInstallDecision.Redownload);
        GogSkip = Create(GogInstallDecision.Skip);
        GogEnd = Create(GogInstallDecision.Abandon);
        GogSave = Create(GogInstallDecision.Save);
        GogReleaseBlocked = Create(GogInstallDecision.ReleaseBlocked);
        GogAcceptUnknown = Create(GogInstallDecision.AcceptUnknown);

        IAsyncRelayCommand Create(GogInstallDecision decision) => new AsyncRelayCommand(async () =>
        {
            if (Selected?.Job is not { GogPlan: { } plan } job || !CanShow(decision))
                return;
            var prompt = decision switch
            {
                GogInstallDecision.Skip => string.Format(CultureInfo.CurrentCulture,
                    T("Downloads.Gog.ConfirmSkip", "Skip ‘{0}’? Its files may have been changed by the failed installer. Saves that depend on this add-on may be affected."), ComponentTitle(plan.Next!)),
                GogInstallDecision.Redownload => string.Format(CultureInfo.CurrentCulture,
                    T("Downloads.Gog.ConfirmRedownload", "Download the original installer for ‘{0}’ again from GOG? A different revision needs its own update plan."), ComponentTitle(plan.Next!)),
                GogInstallDecision.Retry => string.Format(CultureInfo.CurrentCulture,
                    T("Downloads.Gog.ConfirmRetry", "Run the local installer for ‘{0}’ again? The previous attempt may have changed files."), ComponentTitle(plan.Next!)),
                GogInstallDecision.Abandon when plan.IsStandaloneDlc => T("Downloads.Gog.ConfirmEndDlc",
                    "End this add-on installation? Changes the installer already made will stay on disk. A successful result can still be saved."),
                GogInstallDecision.Abandon => T("Downloads.Gog.ConfirmEnd",
                    "End the remaining installation? Confirmed installations and any changes the installer already made will stay on disk. A running installer will finish before the update stops."),
                GogInstallDecision.ReleaseBlocked => T("Downloads.Gog.ConfirmReleaseBlocked",
                    "Omit the blocked add-ons listed below? They may be unavailable, and saves that depend on them may be affected."),
                GogInstallDecision.AcceptUnknown => string.Format(CultureInfo.CurrentCulture,
                    T("Downloads.Gog.ConfirmUnknown",
                        "Continue installing add-ons? Retromind could not verify whether the add-ons below require {0}. Installation or gameplay may fail."),
                    string.Join(", ", plan.MissingDependencies.Select(ComponentTitle))) + "\n\n" +
                    string.Join("\n", plan.UnverifiedDependents.Select(ComponentTitle)),
                _ => null
            };
            if (prompt != null)
            {
                if (decision is GogInstallDecision.Abandon or GogInstallDecision.ReleaseBlocked)
                    prompt += "\n\n" + string.Join("\n", plan.Components
                        .Where(part => decision == GogInstallDecision.Abandon || part.State == GogInstallComponentState.Blocked)
                        .Select(part => $"{ComponentTitle(part)} · {ComponentState(part)}"));
                if (!await confirm(prompt))
                    return;
            }
            if (!_disposed && Selected?.Job.Id == job.Id)
                _manager.DecideGogRecovery(job.Id, decision, job);
        }, () => !QueueUnavailable && CanShow(decision) &&
            (decision is GogInstallDecision.Abandon or GogInstallDecision.Save || !IsPausedForGameplay));
    }

    private void RefreshGogRecovery()
    {
        foreach (var name in new[] { nameof(HasGogRecoveryActions),
                     nameof(ShowGogContinue), nameof(ShowGogLocalRetry), nameof(ShowGogRedownload), nameof(ShowGogSkip),
                     nameof(ShowGogEnd), nameof(ShowGogSave), nameof(ShowGogReleaseBlocked), nameof(ShowGogAcceptUnknown), nameof(GogContinueLabel),
                     nameof(GogEndLabel) })
            OnPropertyChanged(name);
        foreach (var command in new[] { GogContinue, GogLocalRetry, GogRedownload, GogSkip, GogEnd, GogSave, GogReleaseBlocked, GogAcceptUnknown })
            command.NotifyCanExecuteChanged();
    }

    private static string ComponentTitle(GogPreparedInstallComponent part) =>
        (part.Title ?? (part.Parent == null ? T("Downloads.Gog.MainGame", "Main game") : part.Product)) +
        (part.ArchiveVersion is { Length: > 0 } version ? " · " + version : "");

    private static IEnumerable<GogPreparedInstallComponent> AffectedComponents(DownloadJob job, GogPreparedInstallPlan plan)
    {
        var started = plan.HasStarted;
        return plan.Components.Where(part => part.State is GogInstallComponentState.Failed or GogInstallComponentState.Uncertain or
            GogInstallComponentState.AppliedPendingSave or GogInstallComponentState.Skipped or GogInstallComponentState.Blocked ||
            started && part.State == GogInstallComponentState.Cancelled ||
            job.State == DownloadState.Completed && !part.IsSatisfied);
    }

    private static string? DescribeComponentIssues(DownloadJob job, GogPreparedInstallPlan plan)
    {
        var notices = AffectedComponents(job, plan)
            .Select(part => string.Join(" · ", new[] { ComponentTitle(part), ComponentState(part), ComponentDetail(part, plan) }
                .Where(text => !string.IsNullOrEmpty(text))))
            .Append(RecoveryHint(plan)).Where(text => !string.IsNullOrEmpty(text)).ToArray();
        return notices.Length == 0 ? null : string.Join(Environment.NewLine, notices);
    }

    private static string ComponentState(GogPreparedInstallComponent part) => part.State switch
    {
        GogInstallComponentState.Ready => T("Downloads.Gog.Status.Ready", "Ready · not started"),
        GogInstallComponentState.Started => T("Downloads.Gog.Status.Started", "Installer running"),
        GogInstallComponentState.Applied => T("Downloads.Gog.Status.Applied", "Installed and saved"),
        GogInstallComponentState.AppliedPendingSave => T("Downloads.Gog.Status.AppliedPendingSave", "Installed · saving pending"),
        GogInstallComponentState.Failed => T("Downloads.Gog.Status.Failed", "Installation failed"),
        GogInstallComponentState.Uncertain => T("Downloads.Gog.Status.Uncertain", "Result uncertain"),
        GogInstallComponentState.Skipped => T("Downloads.Gog.Status.Skipped", "Skipped by user"),
        GogInstallComponentState.Blocked => T("Downloads.Gog.Status.Blocked", "Blocked"),
        GogInstallComponentState.Cancelled => T("Downloads.Gog.Status.Cancelled", "Cancelled"),
        GogInstallComponentState.Retained => T("Downloads.Gog.Status.Retained", "Kept installed"),
        _ => T("Downloads.Gog.Status.Pending", "Not prepared")
    };

    private static string? ComponentDetail(GogPreparedInstallComponent part, GogPreparedInstallPlan plan) => part.Problem switch
    {
        GogInstallProblem.Source when plan.Local != null => T("Downloads.Gog.ArchiveSource", "The selected archive source is missing or has changed."),
        GogInstallProblem.Source => T("Downloads.Reason.GogPreparedSourceUnavailable", "The prepared source is unavailable."),
        GogInstallProblem.Storage => T("Downloads.Reason.InstallationSpace", "Not enough space for installation."),
        GogInstallProblem.Installer => T("Downloads.Gog.ComponentInstallerFailed", "See the installation log for details."),
        GogInstallProblem.Prerequisite => T("Downloads.Gog.ComponentPrerequisite", "A required add-on has not completed.") +
            " " + string.Join(", ", plan.Components.Where(required => part.Requires?.Contains(required.Product) == true &&
                !required.IsSatisfied).Select(ComponentTitle)),
        GogInstallProblem.UnverifiedDependency => T("Downloads.Gog.ComponentUnverifiedDependency", "Retromind could not verify that this add-on works without the skipped add-on."),
        GogInstallProblem.UserSkipped => T("Downloads.Gog.ComponentUserSkipped", "Omitted at your request after an installation error or interruption."),
        GogInstallProblem.NoLongerRequired => T("Downloads.Gog.ComponentReleased", "Omitted at your request because a prerequisite was unavailable."),
        _ => null
    };
}
