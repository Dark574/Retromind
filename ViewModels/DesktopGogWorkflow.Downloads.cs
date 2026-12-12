using System.Collections.Generic;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

internal sealed partial class DesktopGogWorkflow
{
    internal event Action? ArchiveInstallationCompleted;

    internal async Task<DownloadOutcome> RunQueuedDownloadAsync(GogQueuedDownloadService service, MediaItem item,
        DownloadExecution execution, CancellationToken ct)
    {
        var job = execution.Job;
        var gameId = GogMediaItemStateHelper.TryGetGameId(item);
        var platform = job.Platform switch
        {
            "windows" => GogInstallPlatform.Windows,
            "linux" => GogInstallPlatform.Linux,
            _ => GetPreferredInstalledGogPlatform(item)
        };
        if (gameId == null || !platform.HasValue)
            return new(DownloadState.Failed, DownloadReason.InstallerUnavailable);

        string? installPath = null;
        var revision = GogMediaItemStateHelper.HasRetromindManagedInstallMetadata(item)
            ? InstalledGogArchiveRevision(item) : null;
        if (job.Kind == DownloadKind.Update)
        {
            if (!item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreInstallPath, out var stored) ||
                !StoreInstallPathHelper.TryResolveStoredPath(stored, out installPath) ||
                GogInstallDirectorySafety.Assess(installPath, item, rejectSymbolicLinks: false).Status !=
                    GogInstallDirectoryStatus.OwnedDirectory)
                return new(DownloadState.Failed, DownloadReason.UnsafeDirectory);
            var sharedGames = await FindSharedInstallGamesAsync(installPath, item);
            if (sharedGames == null)
                return new(DownloadState.Failed, DownloadReason.UnsafeDirectory);
            if (job.Automatic && sharedGames.Count > 0)
                return new(DownloadState.Failed, DownloadReason.SharedInstallDirectory);

        }

        if (!job.Automatic && job.InstallRequested && (job.PayloadReady || job.RepairRequested))
            return await RunQueuedInstallationAsync(item, platform.Value, execution);

        // Work on the provider's download service, with only a snapshot of the UI metadata.
        return await service.DownloadAsync(execution, gameId, platform.Value, installPath, revision, ct, item.Title)
            .ConfigureAwait(false);
    }

    private static string? InstalledGogArchiveRevision(MediaItem item) =>
        InstalledGogArchiveRevision(item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledVersion),
            item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledInstallerSignature));

    private static string? InstalledGogArchiveRevision(string? version, string? signature) =>
        GogInstallerFingerprint.IsProviderSignature(signature) ? GogInstallerArchive.GetRevision(version, signature) : null;

    private async Task<DownloadOutcome> RunQueuedInstallationAsync(MediaItem item, GogInstallPlatform platform,
        DownloadExecution execution)
    {
        var job = execution.Job;
        if (job.ArchiveTarget is { } target && target != GogArchiveTarget.Capture(execution.Settings))
            return new(DownloadState.Failed, DownloadReason.ArchiveTargetChanged);
        if (!job.RepairRequested && !DownloadManagerService.HasPreparedGogInstaller(job))
            return RequireFreshPayload();
        if (IsLaunchInProgress)
            return new(DownloadState.WaitingForGame, DownloadReason.GameActive, true);
        if (CurrentWindow == null || !execution.BeginInstallation())
            return new(DownloadState.InstallationPending, DownloadReason.ManualGogInstallation, true);

        IsLaunchInProgress = true;
        try
        {
            var operation = job switch
            {
                { RepairRequested: true } => GogInstallOperation.Reinstall,
                { Kind: DownloadKind.Update } => GogInstallOperation.Update,
                _ when GogMediaItemStateHelper.HasRetromindManagedInstallMetadata(item) => GogInstallOperation.Reinstall,
                _ => GogInstallOperation.Install
            };
            var queuedPayload = job.RepairRequested
                ? null
                : new QueuedGogPayload(platform, job.Revision, job.PayloadRevision!, job.PreparedOriginals, job.PreparedDlcs);
            var result = await InstallGogItemAsync(item, operation: operation, fromQueue: true,
                queuedPayload: queuedPayload, queuedSettings: execution.Settings,
                queuedArchiveAuthorization: job.ArchiveInstallAuthorization);
            return result.Phase switch
            {
                GogInstallationPhase.StoppedBeforeExecution when !job.RepairRequested =>
                    new(DownloadState.InstallationPending, DownloadReason.ManualGogInstallation, PayloadReady: true),
                GogInstallationPhase.StoppedBeforeExecution or GogInstallationPhase.MayBeIncomplete =>
                    new(DownloadState.RepairRequired, DownloadReason.InstallInterrupted, PayloadReady: true),
                GogInstallationPhase.PayloadRequiresDownload => RequireFreshPayload(),
                GogInstallationPhase.SavePending =>
                    new(DownloadState.Completed, DownloadReason.SavePending, PayloadReady: true, Installation: result.Installation),
                GogInstallationPhase.Confirmed =>
                    new(DownloadState.Completed, PayloadReady: true, Installation: result.Installation),
                _ => throw new ArgumentOutOfRangeException(nameof(result))
            };
        }
        finally
        {
            IsLaunchInProgress = false;
        }
    }

    private static DownloadOutcome RequireFreshPayload() =>
        new(DownloadState.Queued, DownloadReason.GogPayloadChanged, RedownloadRequired: true);

    private Action? ReleaseAfterGogInstallation(Action? release, GogArchiveInstallAuthorization? authorization,
        DownloadSettings settings, GogInstallerPackage package, string? predecessor, ProcessLogViewModel log,
        Action<Task> completionStarted)
    {
        if (authorization == null || !settings.KeepGogInstallers ||
            !GogInstallerFingerprint.HasProviderIdentity(package))
            return release;
        var revision = GogInstallerArchive.GetRevision(package);
        if (revision == predecessor && authorization.OriginalScope == null)
            return release;
        return () =>
        {
            completionStarted(RecordCompletionAsync());
            release?.Invoke();
        };

        async Task RecordCompletionAsync()
        {
            try
            {
                if (await new GogArchiveManifestStore().CompleteInstallCleanupAsync(settings, authorization, package.GameId, revision))
                    ArchiveInstallationCompleted?.Invoke();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppendProcessLog(log, T("GogArchive.Cleanup.InstallCompletionFailed",
                    "Archive cleanup could not record the successful installation. The previous installer was kept."));
            }
        }
    }

    internal async Task<bool> SaveGogInstallationAsync(MediaItem item, GogInstallerPackage package,
        GogInstallPlatform? previousPlatform, bool confirmsRepair = false, Action? release = null, Guid? preparedOperation = null)
    {
        var providerVerified = GogInstallerFingerprint.HasProviderIdentity(package);
        if (providerVerified || confirmsRepair)
            return await SaveInstalledGameAsync(item, new InstalledGameVersion(item.Id, DownloadStore.Gog,
                package.GameId, GogInstallerArchive.GetRevision(package), GogInstallerArchive.GetPlatformName(package.Platform),
                previousPlatform.HasValue ? GogInstallerArchive.GetPlatformName(previousPlatform.Value) : null,
                ConfirmsRepair: confirmsRepair, CanMatchUpdateRevision: providerVerified, PreparedOriginalOperation: preparedOperation), release);

        StampInstallation(item);
        var proof = StoreInstallationReceipt.Read(item);
        if (proof != null && release != null)
            Workspace.StorePersistence.TrackBase(item, proof, Workspace.GetLibraryVersion?.Invoke() ?? 0, release);
        return await Workspace.SaveStoreMetadata();
    }
}
