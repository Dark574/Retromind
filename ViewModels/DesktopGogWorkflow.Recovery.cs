using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopGogWorkflow
{
    private async Task<DownloadOutcome> RunGogRecoveryAsync(GogQueuedDownloadService service, MediaItem item,
        DownloadExecution execution, GogPreparedInstallPlan plan, CancellationToken ct)
    {
        var job = execution.Job;
        if (IsLaunchInProgress)
            return Open(DownloadReason.GameActive);
        if (CurrentWindow is not { } owner || !TryResolveInstalledGogPath(item, out var path) ||
            GogInstallDirectorySafety.Assess(path, item, rejectSymbolicLinks: false).Status != GogInstallDirectoryStatus.OwnedDirectory ||
            await IsInstallDirectoryUsedByAnotherItemAsync(path, item))
            return Open(DownloadReason.UnsafeDirectory);

        var liveBase = StoreInstallationReceipt.Read(item);
        var states = ReadInstalledDlcs(item);
        var validBase = plan.Base.State is GogInstallComponentState.Applied or GogInstallComponentState.AppliedPendingSave
            ? liveBase?.Receipt != null && liveBase.Receipt == plan.Base.Completion &&
              liveBase.StoreGameId == plan.Base.Product && liveBase.Platform == plan.Base.Platform
            : CaptureGogInstallScope(item) is var scope && plan.Target == scope.Target && plan.Scope == scope.Identity;
        if (!validBase ||
            states.GroupBy(state => state.ProductId, StringComparer.Ordinal).Any(group => group.Count() > 1) ||
            states.Any(state => plan.Dlcs!.All(part => part.Product != state.ProductId)) ||
            plan.Dlcs!.Any(part => !MatchesDlc(part, states.SingleOrDefault(state => state.ProductId == part.Product))))
            return Open(DownloadReason.GogRecoveryConflict);

        if (plan.Decision == GogInstallDecision.Save)
        {
            foreach (var part in plan.Dlcs!.Where(component => component.State == GogInstallComponentState.AppliedPendingSave))
            {
                var previous = states.Single(state => state.ProductId == part.Product);
                if (StoreInstallationReceipt.ReadDlc(item, previous)?.Receipt == part.Completion)
                    continue;
                if (!await RestorePendingGogDlcAsync(item, owner, path, plan, part, execution.Settings, ct))
                    return Open(DownloadReason.GogRecoveryConflict);
            }
            if (!await Workspace.SaveStoreMetadata())
                return Open(DownloadReason.SavePending);
            return Open(DownloadReason.None);
        }

        if (plan.Decision == GogInstallDecision.Redownload)
        {
            if (plan.Next is not { State: GogInstallComponentState.Failed } failed)
                return Open(DownloadReason.GogRecoveryConflict);
            return await service.RedownloadComponentAsync(execution, plan, failed, ct);
        }

        if (plan.Base.State != GogInstallComponentState.Applied)
        {
            var platform = plan.Base.Platform == "linux" ? GogInstallPlatform.Linux : GogInstallPlatform.Windows;
            return await RunQueuedInstallationAsync(item, platform, execution, ct);
        }

        if (execution.BeginPreparedGogInstallation?.Invoke(plan) != true || execution.CheckpointGogComponent is not { } checkpoint)
            return Open(DownloadReason.InstallInterrupted);
        IsLaunchInProgress = true;
        try
        {
            StoreDirectoryDeletionHelper.DirectoryIdentity? skipTarget = null;
            foreach (var component in plan.Dlcs!.Where(part => part.State == GogInstallComponentState.Skipped &&
                         part.Problem == GogInstallProblem.UserSkipped && part.Operation != null))
            {
                var previous = states.SingleOrDefault(state => state.ProductId == component.Product);
                if (previous is not { Incomplete: false })
                    continue;
                var directory = skipTarget ??= GogInstallDirectorySafety.CaptureDlcInstallDirectory(item, plan.Base.Product, path, ct);
                directory.Verify();
                previous.Incomplete = true;
                previous.InstalledVersion = null;
                previous.InstalledInstallerSignature = null;
                previous.InstalledProviderSignature = null;
                previous.InstalledLocalRevision = null;
                previous.LocalInstallPathHash = null;
                previous.InstallationReceipt = null;
                if (!await SaveDlcStateAsync(item, previous, directory, null))
                    return Open(DownloadReason.SavePending);
            }

            if (plan.Decision == GogInstallDecision.Retry && plan.Next is { State: GogInstallComponentState.Failed } retry)
            {
                if (!checkpoint(retry.Product, GogInstallComponentState.Ready))
                    return Open(DownloadReason.SavePending);
                plan = plan.WithComponent(retry with { State = GogInstallComponentState.Ready, Problem = GogInstallProblem.None });
            }

            plan = plan.SettleBlocked();
            if (plan.ExecutionOrder().Count == 0)
                return plan.IsSettled ? new(DownloadState.Completed, PayloadReady: true) : Open(DownloadReason.GogDependencyBlocked);

            var title = string.Format(T("Gog.Dlc.ProgressTitleFormat", "GOG DLC installation - {0}"), item.Title);
            var log = new ProcessLogViewModel(title, newestFirst: true);
            var view = new ProcessLogView { DataContext = log };
            view.Show(owner);
            try
            {
                var settings = execution.Settings with { KeepGogInstallers = plan.KeepArchive ?? execution.Settings.KeepGogInstallers };
                var payload = new QueuedGogPayload(plan.Base.Platform == "linux" ? GogInstallPlatform.Linux : GogInstallPlatform.Windows,
                    job.Revision, plan.Base.Payload, job.PreparedOriginals, job.PreparedDlcs, job.Id, job.GogRecoveryAttempt);
                var completed = await ApplyPreparedGogDlcsAsync(item, plan, states, owner, log, settings, null,
                    target => IsInstallDirectoryUsedByAnotherItemAsync(target, item), job.ArchiveInstallAuthorization,
                    payload, checkpoint);
                return completed ? new(DownloadState.Completed, PayloadReady: true) : Open(DownloadReason.GogInstallationPartial);
            }
            finally
            {
                log.MarkFinished();
                log.IsRunning = false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return Open(DownloadReason.UnsafeDirectory);
        }
        finally
        {
            IsLaunchInProgress = false;
        }

        bool MatchesDlc(GogPreparedInstallComponent part, GogDlcInstallationState? previous)
        {
            if (part.State is GogInstallComponentState.Applied or GogInstallComponentState.AppliedPendingSave)
                return previous != null && part.Completion != null && (StoreInstallationReceipt.ReadDlc(item, previous)?.Receipt == part.Completion ||
                    plan.Decision == GogInstallDecision.Save && part.State == GogInstallComponentState.AppliedPendingSave &&
                    part.Destination != null && part.Previous == CaptureDlcBinding(previous));
            if (previous == null || previous.Platform != part.Platform)
                return false;
            return previous.Incomplete || (part.Previous == null ? previous.InstallationReceipt == null :
                part.Previous == CaptureDlcBinding(previous));
        }

        static DownloadOutcome Open(DownloadReason reason) => new(DownloadState.RepairRequired, reason, PayloadReady: true);
    }

    private static string CaptureGogTarget(StoreDirectoryDeletionHelper.DirectoryIdentity directory) =>
        GogArchiveManifestStore.CheckKey(new { directory.Entry.DeviceMajor, directory.Entry.DeviceMinor, directory.Entry.Inode });

    private async Task<bool> RestorePendingGogDlcAsync(MediaItem item, Avalonia.Controls.Window owner, string path,
        GogPreparedInstallPlan plan, GogPreparedInstallComponent part, DownloadSettings settings, CancellationToken ct)
    {
        try
        {
            var target = GogInstallDirectorySafety.CaptureDlcInstallDirectory(item, plan.Base.Product, path, ct);
            if (part.Destination != CaptureGogTarget(target) || part.Completion == null)
                return false;
            using var source = part.Installer == null ? await OpenPreparedGogSourceAsync(owner, settings, part) : null;
            var package = part.Installer is { } descriptor ? part.CreatePackage(descriptor) : source?.Package;
            if (package == null)
                return false;
            var applied = new GogDlcInstallationState
            {
                ProductId = part.Product, Title = part.Title ?? part.Product, Platform = part.Platform,
                InstalledVersion = GogInstallerFingerprint.NormalizeVersion(package.Version),
                InstalledProviderSignature = GogInstallerFingerprint.HasProviderIdentity(package)
                    ? GogInstallerFingerprint.BuildSignature(package) : null,
                InstallationReceipt = part.Completion.Token
            };
            if (applied.InstalledProviderSignature == null)
                applied.InstalledLocalRevision = part.Revision;
            if (StoreInstallationReceipt.ReadDlc(item, applied)?.Receipt != part.Completion ||
                ReadInstalledDlcs(item).SingleOrDefault(state => state.ProductId == part.Product) is not { } latest ||
                CaptureDlcBinding(latest) != part.Previous || await IsInstallDirectoryUsedByAnotherItemAsync(path, item))
                return false;
            target.Verify();
            item.GogDlcInstallations = ReadInstalledDlcs(item).Select(state => state == latest ? applied : state).ToList();
            return await SaveDlcStateAsync(item, applied, target, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return false;
        }
    }
}
