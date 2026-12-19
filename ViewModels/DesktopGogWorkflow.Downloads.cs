using System.Collections.Generic;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

internal sealed partial class DesktopGogWorkflow
{
    internal async Task RetryCompletedArchiveAsync(Window owner, DownloadManagerService manager, DownloadJob job, MediaItem? item)
    {
        using var operation = TryBeginStoreOperation();
        if (operation == null)
            return;

        try
        {
            var applied = item == null ? null : StoreInstallationReceipt.Read(item);
            StoreDirectoryDeletionHelper.DirectoryIdentity? installation = null;
            if (item != null && applied is { Store: DownloadStore.Gog } &&
                applied.ItemId == job.ItemId && applied.StoreGameId == job.StoreGameId &&
                applied.Revision == job.Revision && applied.Platform == job.Platform &&
                item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreInstallPath, out var saved) &&
                GogInstallPathHelper.TryResolveStoredPath(saved, out var path) &&
                GogInstallDirectorySafety.Assess(path, item, rejectSymbolicLinks: false).Status == GogInstallDirectoryStatus.OwnedDirectory &&
                await FindSharedInstallGamesAsync(path, item) is { Count: 0 })
            {
                installation = StoreDirectoryDeletionHelper.CaptureDirectory(path);
            }

            var libraryVersion = Workspace.GetLibraryVersion?.Invoke();
            await manager.RetryCompletedGogArchiveAsync(job, (settings, current, release) => Task.Run(() =>
                _gogInstallerWorkflowService.RetryCompletedArchiveAsync(job, settings, installation, current, CancellationToken.None,
                    () => UiThreadHelper.InvokeAsync(() => item != null && Workspace.FindParentNode(item) != null &&
                        Workspace.GetLibraryVersion?.Invoke() == libraryVersion && StoreInstallationReceipt.Read(item) == applied), release)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or
            InvalidOperationException or OperationCanceledException)
        {
            var reason = ex switch
            {
                GogArchiveVolumeException volume => volume.Reason,
                GogArchivePublicationDeferred deferred => deferred.Reason,
                GogArchiveOfferChanged => DownloadReason.GogOfferChanged,
                System.Net.Http.HttpRequestException => DownloadReason.NetworkFailure,
                _ => GogArchivePublication.StorageFailure(ex) ?? DownloadReason.ArchiveTransferFailed
            };
            await ShowInfoDialog(owner, T("Downloads.Reason." + reason, GogArchiveVolume.Message(reason)), showCopyButton: false);
        }
    }

    internal event Action<GogArchiveLibraryCompletion>? ArchiveInstallationApplied;
    internal Func<GogQueuedStagingRelease, bool>? StageDirectStaging { get; set; }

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
        if (job.GogPlan is { Version: 2, Decision: not GogInstallDecision.None } recovering)
            return await RunGogRecoveryAsync(service, item, execution, recovering, ct);

        if (job.Kind == DownloadKind.Update || job is
            { Kind: DownloadKind.OfflineInstaller, InstallRequested: true, ArchiveDownload: null } &&
            GogMediaItemStateHelper.HasRetromindManagedInstallMetadata(item))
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
            return await RunQueuedInstallationAsync(item, platform.Value, execution, ct);

        if (installPath != null && CaptureGogInstallScope(item) is { Dlcs.Count: > 0 } scope)
            return await service.PrepareFamilyAsync(execution, gameId, platform.Value, installPath, item.Title, scope, ct)
                .ConfigureAwait(false);

        // Work on the provider's download service, with only a snapshot of the UI metadata.
        return await service.DownloadAsync(execution, gameId, platform.Value, installPath, revision, ct, item.Title,
                hasInstalledDlcs: ReadInstalledDlcs(item).Length != 0)
            .ConfigureAwait(false);
    }

    private static string? InstalledGogArchiveRevision(MediaItem item) =>
        InstalledGogArchiveRevision(item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledVersion),
            item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledInstallerSignature));

    private static string? InstalledGogArchiveRevision(string? version, string? signature) =>
        GogInstallerFingerprint.IsProviderSignature(signature) ? GogInstallerArchive.GetRevision(version, signature) : null;

    private async Task<DownloadOutcome> RunQueuedInstallationAsync(MediaItem item, GogInstallPlatform platform,
        DownloadExecution execution, CancellationToken ct)
    {
        var job = execution.Job;
        if (job.GogPlan == null && job.ArchiveTarget is { } target && target != GogArchiveTarget.Capture(execution.Settings))
            return new(DownloadState.Failed, DownloadReason.ArchiveTargetChanged);
        if (!job.RepairRequested && !DownloadManagerService.HasPreparedGogInstaller(job))
            return RequireFreshPayload();
        if (IsLaunchInProgress)
            return new(DownloadState.WaitingForGame, DownloadReason.GameActive, true);
        if (CurrentWindow == null)
            return new(DownloadState.InstallationPending, DownloadReason.ManualGogInstallation, true);
        var plan = job.GogPlan;
        var scope = CaptureGogInstallScope(item);
        var hasInstalledDlcs = scope.Dlcs.Count != 0;
        if (plan != null && (plan.AppliesToBaseOnly ? hasInstalledDlcs : plan.Scope != scope.Identity || plan.Target != scope.Target))
            return new(DownloadState.InstallationPending, DownloadReason.GogPreparedScopeChanged, PayloadReady: true);
        if (plan == null && hasInstalledDlcs && !job.RepairRequested)
            return new(DownloadState.Failed, DownloadReason.GogPreparationRequired, PayloadReady: true);
        if (plan == null && !hasInstalledDlcs && job.PayloadReady && job.PayloadRevision != null &&
            GogMediaItemStateHelper.TryGetGameId(item) is { } product)
        {
            plan = await Task.Run(() => new GogArchiveManifestStore().ReconstructPreparedInstall(execution.Settings,
                job with { StoreGameId = product }, platform, ct), ct);
            if (plan == null)
                return new(DownloadState.Failed, DownloadReason.GogPreparationRequired, PayloadReady: true);
        }

        if (!(plan != null && execution.BeginPreparedGogInstallation != null
                ? execution.BeginPreparedGogInstallation(plan) : execution.BeginInstallation()))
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
            var queuedPayload = job.RepairRequested && plan == null
                ? null
                : new QueuedGogPayload(platform, job.Revision, job.PayloadRevision!, job.PreparedOriginals, job.PreparedDlcs,
                    job.Id, job.GogRecoveryAttempt);
            var result = await InstallGogItemAsync(item, operation: operation, fromQueue: true,
                queuedPayload: queuedPayload, queuedSettings: execution.Settings,
                queuedArchiveAuthorization: job.ArchiveInstallAuthorization, installPlan: plan,
                markPreparedStarted: plan == null ? null : execution.MarkPreparedGogStarted,
                checkpointComponent: execution.CheckpointGogComponent, confirmInstallMode: execution.ConfirmGogInstallMode,
                checkpointStaging: execution.CheckpointGogStaging);
            return result.Phase switch
            {
                GogInstallationPhase.StoppedBeforeExecution when !job.RepairRequested =>
                    new(DownloadState.InstallationPending, DownloadReason.ManualGogInstallation, PayloadReady: true),
                GogInstallationPhase.StoppedBeforeExecution or GogInstallationPhase.MayBeIncomplete =>
                    new(DownloadState.RepairRequired, DownloadReason.InstallInterrupted, PayloadReady: true),
                GogInstallationPhase.PayloadRequiresDownload => RequireFreshPayload(),
                GogInstallationPhase.PreparedSourceUnavailable =>
                    new(DownloadState.Failed, DownloadReason.GogPreparedSourceUnavailable, PayloadReady: true),
                GogInstallationPhase.PreparedScopeChanged =>
                    new(DownloadState.InstallationPending, DownloadReason.GogPreparedScopeChanged, PayloadReady: true),
                GogInstallationPhase.PartiallyApplied =>
                    new(DownloadState.RepairRequired, DownloadReason.GogInstallationPartial, PayloadReady: true,
                        GogArchivePendingAfterInstall: result.ArchivePending),
                GogInstallationPhase.SavePending =>
                    new(DownloadState.Completed, DownloadReason.SavePending, PayloadReady: true, Installation: result.Installation,
                        GogArchivePendingAfterInstall: result.ArchivePending, GogStagingRelease: result.QueuedStagingRelease),
                GogInstallationPhase.Confirmed =>
                    new(DownloadState.Completed, PayloadReady: true, Installation: result.Installation,
                        GogArchivePendingAfterInstall: result.ArchivePending, GogStagingRelease: result.QueuedStagingRelease),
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

    private static GogQueuedInstallScope CaptureGogInstallScope(MediaItem item)
    {
        var states = ReadInstalledDlcs(item).OrderBy(state => state.ProductId, StringComparer.Ordinal).ToArray();
        var identity = GogArchiveManifestStore.CheckKey(new
        {
            Base = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallationReceipt),
            Platform = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPlatform),
            Revision = InstalledGogArchiveRevision(item),
            Dlcs = states.Select(state => new
            {
                state.ProductId, state.Platform, state.Incomplete, state.InstalledVersion,
                state.InstalledInstallerSignature, state.InstalledProviderSignature, state.InstalledLocalRevision, state.InstallationReceipt
            }).ToArray()
        });
        var target = StoreInstallationReceipt.Hash(item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath) ?? "");
        var dlcs = states.DistinctBy(state => state.ProductId, StringComparer.Ordinal).Select(state =>
        {
            var title = new string(state.Title.Where(ch => !char.IsControl(ch)).Take(160).ToArray());
            return new GogQueuedDlc(state.ProductId, string.IsNullOrWhiteSpace(title) ? state.ProductId : title,
                CaptureDlcBinding(state));
        }).ToArray();
        return new(identity, target, dlcs);
    }

    internal static string CaptureDlcBinding(GogDlcInstallationState state) => GogArchiveManifestStore.CheckKey(new
    {
        state.ProductId, state.Platform, state.Incomplete, state.InstalledVersion,
        state.InstalledInstallerSignature, state.InstalledProviderSignature, state.InstalledLocalRevision, state.InstallationReceipt
    });

    internal async Task<bool> SaveGogInstallationAsync(MediaItem item, GogInstallerPackage package,
        GogInstallPlatform? previousPlatform, bool confirmsRepair = false, Action? release = null, Guid? preparedOperation = null,
        GogArchiveInstallCompletion? archiveCompletion = null, bool fromQueue = false, bool preparedInstall = false,
        Guid? installationToken = null, Func<InstalledGameVersion, bool>? beforeSave = null)
    {
        var providerVerified = GogInstallerFingerprint.HasProviderIdentity(package);
        if (providerVerified || confirmsRepair || preparedInstall)
            return await SaveInstalledGameAsync(item, new InstalledGameVersion(item.Id, DownloadStore.Gog,
                package.GameId, GogInstallerArchive.GetRevision(package), GogInstallerArchive.GetPlatformName(package.Platform),
                previousPlatform.HasValue ? GogInstallerArchive.GetPlatformName(previousPlatform.Value) : null,
                ConfirmsRepair: confirmsRepair, CanMatchUpdateRevision: providerVerified, PreparedOriginalOperation: preparedOperation,
                ArchiveGeneration: fromQueue ? archiveCompletion?.Generation : null), release,
                onApplied: !fromQueue && archiveCompletion != null ? installed => StageArchiveInstallation(archiveCompletion, installed, isDlc: false) : null,
                installationToken: installationToken, beforeSave: beforeSave);

        StampInstallation(item);
        var proof = StoreInstallationReceipt.Read(item);
        if (proof != null && release != null)
            Workspace.StorePersistence.TrackBase(item, proof, Workspace.GetLibraryVersion?.Invoke() ?? 0, release);
        if (proof != null && beforeSave?.Invoke(proof) == false)
            return false;
        return await Workspace.SaveStoreMetadata();
    }

    private bool TransferDirectStaging(GogInstallerStagingUse? use, MediaItem item, string baseProduct, string installRoot,
        StoreInstallationReceipt? installation, DownloadSettings settings, bool isDlc, bool awaitingArchive, out bool transferred)
    {
        transferred = false;
        if (StageDirectStaging == null || use == null || installation == null ||
            use.CaptureRelease(item, baseProduct, installRoot, installation, settings, isDlc, awaitingArchive) is not { } release)
            return true;
        if (!StageDirectStaging(release))
            return false;
        use.TransferToQueue();
        transferred = true;
        return true;
    }

    private bool ReserveDirectStaging(GogInstallerStagingUse use, MediaItem item, string baseProduct, string installRoot,
        string revision, string token, DownloadSettings settings, bool isDlc, bool awaitingArchive)
    {
        if (StageDirectStaging == null)
            return true;
        var storedPath = GogInstallPathHelper.ToStoredPath(installRoot, Workspace.Settings.PreferPortableLaunchPaths);
        var receipt = new StoreInstallationReceipt(token, revision, StoreInstallationReceipt.Hash(storedPath));
        var pending = use.CaptureRelease(item, baseProduct, installRoot, receipt, settings, isDlc, awaitingArchive);
        return pending == null || StageDirectStaging(pending);
    }

    private void StageArchiveInstallation(GogArchiveInstallCompletion archive, InstalledGameVersion? installed, bool isDlc)
    {
        if (installed?.Receipt is { } receipt)
        {
            var proof = new GogArchiveLibraryCompletion(archive, installed.ItemId, receipt, isDlc);
            if (proof.IsValid && proof.Matches(installed))
                ArchiveInstallationApplied?.Invoke(proof);
        }
    }
}
