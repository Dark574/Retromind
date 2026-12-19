using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopGogWorkflow
{
    internal enum GogInstallOperation
    {
        Install,
        Reinstall,
        Update
    }

    internal sealed record QueuedGogPayload(GogInstallPlatform Platform, string Revision, string PayloadRevision,
        GogPreparedOriginalInstall? Originals = null, GogPreparedDlcApprovals? Dlcs = null,
        Guid? Job = null, int RecoveryAttempt = 0);

    internal enum GogInstallationPhase
    {
        StoppedBeforeExecution,
        PayloadRequiresDownload,
        PreparedSourceUnavailable,
        PreparedScopeChanged,
        PartiallyApplied,
        MayBeIncomplete,
        SavePending,
        Confirmed
    }

    internal readonly record struct GogInstallationResult(
        GogInstallationPhase Phase, InstalledGameVersion? Installation = null, bool ArchivePending = false,
        GogQueuedStagingRelease? QueuedStagingRelease = null)
    {
        internal bool IsPhysicallyApplied => Phase is GogInstallationPhase.SavePending or GogInstallationPhase.Confirmed;
    }

    private sealed record GogInstallDestination(StoreDirectoryDeletionHelper.DirectoryIdentity Directory,
        Func<string, Task<bool>> IsReferenced);

    private async Task<string?> OfferGogArchiveRetryAsync(Window owner, GogInstallerPackage package,
        string staging, string installPath, string baseGameId, string gameTitle, DownloadSettings settings, CancellationToken ct)
    {
        if (!settings.KeepGogInstallers)
            return null;

        bool hasPending;
        try { hasPending = GogInstallerWorkflowService.HasPendingArchives(staging); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        if (!hasPending || !await ShowConfirmDialog(owner,
                T("Gog.Archive.RetryOnlyConfirmation",
                    "Retry only the outstanding offline installer archive? Choose No to continue with the new installation.")))
            return null;

        string message;
        try
        {
            var retained = new List<GogStagingCleanup>();
            var count = await Task.Run(() => _gogInstallerWorkflowService.RetryPendingArchivesAsync(
                package, staging, installPath, baseGameId, gameTitle, settings, ct, retained.Add), ct);
            message = count == 0
                ? T("Gog.Archive.RetryUnavailable", "The retained installer files could not be verified for archiving.")
                : T("Gog.Archive.RetrySucceeded", "The retained installer was archived.");
            foreach (var cleanup in retained.Where(result => result.Status is GogStagingCleanupStatus.Protected or GogStagingCleanupStatus.Incomplete))
                message += Environment.NewLine + FormatStagingCleanup(cleanup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            message = string.Format(T("Gog.Archive.RetryFailedFormat", "The retained installer could not be archived. {0}"),
                BuildShortErrorDetail(ex));
        }

        await ShowInfoDialog(owner, message, showCopyButton: false);
        return message;
    }

    internal async Task<GogInstallationResult> InstallGogItemAsync(
        MediaItem item,
        Window? ownerOverride = null,
        GogInstallOperation operation = GogInstallOperation.Install,
        bool fromQueue = false,
        QueuedGogPayload? queuedPayload = null,
        DownloadSettings? queuedSettings = null,
        GogArchiveInstallAuthorization? queuedArchiveAuthorization = null,
        GogPreparedInstallPlan? installPlan = null, Func<bool>? markPreparedStarted = null,
        GogComponentCheckpoint? checkpointComponent = null,
        Func<bool, bool, bool>? confirmInstallMode = null, Func<GogQueuedStagingRelease, bool>? checkpointStaging = null)
    {
        var stopped = new GogInstallationResult(GogInstallationPhase.StoppedBeforeExecution);
        var owner = ownerOverride ?? CurrentWindow;
        if (owner == null || IsAdditionalInstallerReserved(item))
            return stopped;

        using var foregroundOperation = TrackForegroundOperation();
        var installedDlcsToReapply = operation != GogInstallOperation.Install ? ReadInstalledDlcs(item) : [];

        var storeGameId = GogMediaItemStateHelper.TryGetGameId(item);
        if (string.IsNullOrWhiteSpace(storeGameId))
            return stopped;

        IReadOnlyList<GogInstallPlatform>? availablePlatforms = installPlan != null
            ? [installPlan.Base.Platform == "linux" ? GogInstallPlatform.Linux : GogInstallPlatform.Windows]
            : await LoadOnlineGogPlatformsAsync(owner, storeGameId);
        if (availablePlatforms == null)
            return stopped;

        if (queuedPayload != null)
            availablePlatforms = availablePlatforms.Where(platform => platform == queuedPayload.Platform).ToArray();

        if (availablePlatforms.Count == 0)
        {
            await ShowInfoDialog(
                owner,
                T("Gog.Install.NoInstallerAvailable", "No installable package is available for this GOG title."));
            return stopped;
        }

        var defaultInstallPath = ResolveDefaultGogInstallPath(item, storeGameId);
        var preferredPlatform = GetPreferredInstalledGogPlatform(item);
        var inheritedEmulator = Workspace.FindInheritedEmulator(item);
        var preferredRunnerId = GogLaunchConfigurationHelper.ResolvePreferredRunnerVersionId(
            item,
            inheritedEmulator);
        var preferredWindowsInstallerPreference = GetPreferredInstalledWindowsInstallerPreference(item);
        var downloadSettings = queuedSettings ?? Workspace.Settings.Downloads;
        var hasArchivedInstaller = installPlan?.Base.Archive != null || installPlan == null && queuedPayload is { } prepared &&
            await new GogArchiveManifestStore().HasQueuedInstallerAsync(downloadSettings,
                storeGameId, item.Title, prepared.Platform, prepared.Revision, prepared.PayloadRevision);
        var dialogVm = new GogInstallDialogViewModel(
            item.Title,
            defaultInstallPath,
            Workspace.Settings.RunnerVersions,
            availablePlatforms,
            preferredPlatform,
            preferredRunnerId,
            preferredWindowsInstallerPreference,
            isUpdate: operation == GogInstallOperation.Update,
            installedDlcsToReinstall: installedDlcsToReapply,
            keepOfflineInstallers: installPlan?.KeepArchive ?? downloadSettings.KeepGogInstallers,
            hasArchivedInstaller: hasArchivedInstaller,
            allowCleanUpdate: installPlan is { Version: 2 },
            canArchiveInstallers: installPlan?.KeepArchive == true || downloadSettings.GameArchiveRoot != null || downloadSettings.KeepGogInstallers ||
                await Task.Run(() => GameArchiveConfiguration.HasLegacyArchive(downloadSettings, AppPaths.DataRoot)));
        if (queuedPayload != null || installPlan != null)
            dialogVm.CleanInstall = installPlan?.Clean ?? false;
        dialogVm.RequestBrowseInstallPath += async () => await BrowseFolderForGogInstallAsync(owner);

        var dialog = new GogInstallDialogView { DataContext = dialogVm };
        var accepted = await dialog.ShowDialog<bool>(owner);
        if (!accepted || dialogVm.Result == null)
            return stopped;

        var installRequest = dialogVm.Result;
        var family = installPlan is { Version: 2 } ? installPlan : null;
        if (family != null &&
            (CaptureGogInstallScope(item) is var currentScope &&
             (family.Scope != currentScope.Identity || family.Target != currentScope.Target) ||
             !TryResolveInstalledGogPath(item, out var savedTarget) ||
             !FileSystemPathIdentity.Equals(savedTarget, installRequest.InstallPath) ||
             installRequest.CleanInstall && family.Dlcs!.Any(part => part.State == GogInstallComponentState.Retained)))
            return new(GogInstallationPhase.PreparedScopeChanged);
        downloadSettings = downloadSettings with
        {
            KeepGogInstallers = installRequest.KeepOfflineInstallers
        };
        await using var directPlan = fromQueue ? null :
            GogArchiveInstallAuthorization.Capture(downloadSettings, Guid.NewGuid(), publicationBased: true);
        var archiveAuthorization = fromQueue ? queuedArchiveAuthorization : directPlan;
        var previousArchiveRevision = GogMediaItemStateHelper.HasRetromindManagedInstallMetadata(item)
            ? InstalledGogArchiveRevision(item) : null;
        if (operation == GogInstallOperation.Reinstall &&
            installRequest.CleanInstall &&
            installRequest.DlcProductIdsToReinstall != null)
        {
            var selectedDlcProductIds = installRequest.DlcProductIdsToReinstall
                .ToHashSet(StringComparer.Ordinal);
            installedDlcsToReapply = installedDlcsToReapply
                .Where(state => selectedDlcProductIds.Contains(state.ProductId.Trim()))
                .ToArray();
        }

        if (!await ValidateGogInstallRuntimeRequirementsAsync(owner, installRequest))
            return stopped;

        PrefixResolution? windowsPrefix = null;
        if (installRequest.Platform == GogInstallPlatform.Windows)
        {
            var (confirmed, prefix) = await ConfirmGogPrefixOverrideAsync(owner, item,
                installRequest.Runner?.Kind == RunnerVersionKind.Proton ? WinePrefixRuntime.Umu : WinePrefixRuntime.Wine);
            if (!confirmed)
                return stopped;
            windowsPrefix = prefix;
        }

        using var preparedSource = installPlan == null ? null :
            await OpenPreparedGogSourceAsync(owner, downloadSettings, installPlan.Base);
        if (installPlan != null && preparedSource == null)
            return new(GogInstallationPhase.PreparedSourceUnavailable);
        if (family != null && !await PreflightPreparedGogDlcsAsync(owner, family, preparedSource!.Package,
                installRequest.InstallPath, downloadSettings))
            return new(GogInstallationPhase.PreparedSourceUnavailable);
        var installerPackage = preparedSource?.Package;
        if (preparedSource == null)
        {
            var resolved = await LoadOnlineGogInstallerAsync(owner, storeGameId, installRequest.Platform);
            if (!resolved.Success)
                return stopped;
            installerPackage = resolved.Package;
        }

        if (installerPackage == null)
        {
            var platformName = installRequest.Platform == GogInstallPlatform.Windows
                ? T("Gog.Install.PlatformWindows", "Windows")
                : T("Gog.Install.PlatformLinux", "Linux");
            await ShowInfoDialog(
                owner,
                string.Format(
                    T("Gog.Install.NoInstallerForPlatformFormat", "No installer found for platform: {0}."),
                    platformName));
            return stopped;
        }

        var revision = GogInstallerArchive.GetRevision(installerPackage);
        if (queuedPayload != null && revision != queuedPayload.Revision)
            return new(GogInstallationPhase.PayloadRequiresDownload);

        var selectedInstallerPackage = installerPackage;
        var preparedOperation = queuedPayload?.Originals?.Match(selectedInstallerPackage);
        var platformFolder = installRequest.Platform == GogInstallPlatform.Windows ? "windows" : "linux";
        var stagingRoot = Path.Combine(
            installRequest.InstallPath,
            ".retromind-gog-installers",
            storeGameId,
            platformFolder,
            revision);

        if (!fromQueue &&
            await OfferGogArchiveRetryAsync(owner, selectedInstallerPackage, stagingRoot, installRequest.InstallPath,
                storeGameId, item.Title, downloadSettings, CancellationToken.None) != null)
            return stopped;

        if (!await ConfirmGogInstallSpaceAsync(
                owner,
                selectedInstallerPackage,
                preparedSource?.Files.StagingDirectory ?? stagingRoot,
                installRequest.InstallPath,
                useTemporaryLinuxDestination: installRequest.Platform == GogInstallPlatform.Linux))
        {
            return stopped;
        }

        if (family != null && confirmInstallMode?.Invoke(installRequest.CleanInstall, installRequest.KeepOfflineInstallers) != true)
            return stopped;

        var destination = await PrepareGogInstallDirectoryAsync(owner, item, installRequest, operation);
        if (destination == null)
            return stopped;

        var progressTitle = string.Format(
            T("Gog.Install.ProgressLogTitleFormat", "GOG install - {0}"),
            string.IsNullOrWhiteSpace(item.Title) ? "GOG" : item.Title);
        var progressLogVm = new ProcessLogViewModel(progressTitle, newestFirst: true);
        var progressLogView = new ProcessLogView { DataContext = progressLogVm };
        await UiThreadHelper.InvokeAsync(() => progressLogView.Show(owner));

        // Enable cancel button for the download and install phases
        if (!fromQueue)
            progressLogVm.EnableCancel();

        var failurePhase = GogInstallationPhase.StoppedBeforeExecution;
        var confirmedResult = stopped;
        var operationToken = Guid.NewGuid();
        try
        {
            try
            {
                var workflowResult = await _gogInstallerWorkflowService.RunAsync(
                    new GogInstallerWorkflowRequest(
                        item,
                        storeGameId,
                        installRequest.InstallPath,
                        installRequest.Platform,
                        selectedInstallerPackage,
                        stagingRoot,
                        installRequest.WindowsInstallerPreference,
                        installRequest.CreateDesktopShortcut,
                        installRequest.CreateStartMenuShortcuts,
                        installRequest.CleanInstall,
                        UseTemporaryLinuxDestination: true,
                        RequireLinuxPayloadChange: false,
                        DownloadSettings: downloadSettings,
                        RequireCachedPayload: queuedPayload != null,
                        ResolvedPrefix: windowsPrefix,
                        TrackBaseGameInstallation: true,
                        ValidatePackageFiles: operation != GogInstallOperation.Update || installRequest.CleanInstall,
                        IsInstallDirectoryReferenced: destination.IsReferenced,
                        ConfirmedDirectory: destination.Directory,
                        PreparedPayloadRevision: queuedPayload?.PayloadRevision,
                        InstalledArchiveRevision: previousArchiveRevision,
                        ArchiveInstallAuthorization: archiveAuthorization,
                        PreparedOriginalOperation: queuedPayload?.Originals?.Generation == null ? preparedOperation : null,
                        QueuedJob: queuedPayload?.Job, QueuedRecoveryAttempt: queuedPayload?.RecoveryAttempt ?? 0),
                    line => AppendProcessLog(progressLogVm, line),
                    progressLogVm.Token,
                    () =>
                    {
                        var recorded = family == null ? markPreparedStarted?.Invoke() ?? true :
                            checkpointComponent?.Invoke(storeGameId, GogInstallComponentState.Started,
                                attempt: new(operationToken.ToString("N"))) == true;
                        if (!recorded)
                            throw new IOException(OperationSavePendingMessage());
                        failurePhase = GogInstallationPhase.MayBeIncomplete;
                    }, preparedSource, checkpointStaging: (use, pending) => ReserveDirectStaging(use, item, storeGameId,
                        installRequest.InstallPath, revision, operationToken.ToString("N"), downloadSettings, false, pending));
                if (family != null)
                    preparedSource!.Dispose();
                if (!workflowResult.Success)
                {
                    if (family != null && workflowResult.FailureStage != GogInstallerWorkflowFailureStage.Cancelled &&
                        failurePhase == GogInstallationPhase.MayBeIncomplete)
                        checkpointComponent?.Invoke(storeGameId, GogInstallComponentState.Failed, problem:
                            workflowResult.FailureStage == GogInstallerWorkflowFailureStage.Storage
                                ? GogInstallProblem.Storage : GogInstallProblem.Installer);
                    NotifyPlayAvailabilityChanged();
                    if (workflowResult.FailureStage == GogInstallerWorkflowFailureStage.PayloadUnavailable && preparedSource != null)
                    {
                        AppendProcessLog(progressLogVm, PreparedGogSourceUnavailableMessage);
                        return new(GogInstallationPhase.PreparedSourceUnavailable);
                    }
                    if (workflowResult.FailureStage == GogInstallerWorkflowFailureStage.PayloadUnavailable && queuedPayload != null)
                    {
                        AppendProcessLog(progressLogVm,
                            T("Downloads.Reason.GogPayloadChanged", "The prepared installer changed or is unavailable. It will be downloaded again."));
                        return new(GogInstallationPhase.PayloadRequiresDownload);
                    }

                    if (workflowResult.FailureStage == GogInstallerWorkflowFailureStage.Cancelled)
                    {
                        progressLogVm.MarkCancelled(T("Gog.Install.Cancelled", "Installation cancelled by user."));
                        AppendProcessLog(
                            progressLogVm,
                            T(
                                "Gog.Install.StagingPreserved",
                                "Staging files preserved for resume on next attempt."));
                    }
                    else if (workflowResult.FailureStage == GogInstallerWorkflowFailureStage.Storage)
                    {
                        AppendProcessLog(
                            progressLogVm,
                            string.Format(
                                T("Gog.Install.SpaceCheckStoppedFormat", "Installation stopped because there is not enough free space: {0}"),
                                BuildShortErrorDetail(workflowResult.ErrorMessage)));
                    }
                    else if (workflowResult.FailureStage == GogInstallerWorkflowFailureStage.Download)
                    {
                        AppendProcessLog(
                            progressLogVm,
                            string.Format(
                                T("Gog.Install.DownloadFailedFormat", "GOG installer download failed: {0}"),
                                BuildShortErrorDetail(workflowResult.ErrorMessage)));
                    }
                    else
                    {
                        var message = string.IsNullOrWhiteSpace(workflowResult.ErrorMessage)
                            ? T("Gog.Install.RunFailed", "Installer execution failed.")
                            : string.Format(
                                T("Gog.Install.RunFailedFormat", "Installer execution failed: {0}"),
                                workflowResult.ErrorMessage);
                        AppendProcessLog(progressLogVm, message);
                    }

                    return new(failurePhase);
                }

                var downloadedPackage = workflowResult.DownloadedPackage!;

                AppendProcessLog(progressLogVm, "[Detect] Resolving launch executable...");
                var launchInfo = await DetectGogLaunchInfoAsync(
                    item,
                    installRequest.InstallPath,
                    storeGameId,
                    installRequest.Platform, allowProviderLookup: preparedSource == null);

                if (launchInfo == null)
                {
                    AppendProcessLog(progressLogVm, "[Detect] Automatic detection failed, waiting for manual executable selection...");
                    launchInfo = await PromptForManualExecutableFallbackAsync(owner, installRequest);
                    if (launchInfo == null)
                    {
                        AppendProcessLog(
                            progressLogVm,
                            T(
                                "Gog.Install.DetectExecutableFailed",
                                "Installation finished, but Retromind could not detect a launch executable automatically. Configure launch settings manually."));
                        return new(GogInstallationPhase.MayBeIncomplete);
                    }
                }

                var preserveRunnerInheritance = GogLaunchConfigurationHelper.ShouldPreserveRunnerInheritance(
                    item,
                    inheritedEmulator,
                    installRequest.Runner?.Id);
                StoreDirectoryDeletionHelper.DirectoryIdentity installedDirectory;
                StoreDirectoryDeletionHelper.DirectoryIdentity launchDirectory;
                try
                {
                    installedDirectory = workflowResult.InstallDirectory!.Value;
                    if (!StoreMutationSafety.Contains(installedDirectory.Path, launchInfo.InstallRoot) ||
                        await destination.IsReferenced(installedDirectory.Path))
                        throw new IOException($"The GOG installation folder is outside the confirmed directory or is shared: '{launchInfo.InstallRoot}'.");
                    installedDirectory.Verify();
                    StoreDirectoryDeletionHelper.RequireNoMountedEntries(installedDirectory.Path, includeRoot: false);
                    launchDirectory = StoreDirectoryDeletionHelper.CaptureDirectory(launchInfo.InstallRoot);
                    if (launchDirectory.Entry.MountId != installedDirectory.Entry.MountId ||
                        !GogInstallDirectorySafety.HasOwnershipMarker(installedDirectory.Path, item))
                        throw new IOException($"The GOG installation or its ownership marker changed: '{installedDirectory.Path}'.");
                    if (installRequest.Platform == GogInstallPlatform.Linux)
                        GogInstallerExecutionService.EnsureSelectedExecutableBestEffort(launchDirectory, launchInfo.ExecutablePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    AppendProcessLog(progressLogVm, ex.Message);
                    return new(GogInstallationPhase.MayBeIncomplete);
                }
                var applied = ApplyDetectedGogLaunchConfiguration(
                    item,
                    storeGameId,
                    installRequest,
                    launchInfo,
                    preserveRunnerInheritance);
                if (!applied)
                {
                    AppendProcessLog(
                        progressLogVm,
                        T(
                            "Gog.Install.ApplyLaunchFailed",
                            "Installation finished, but launch configuration could not be applied."));
                    return new(GogInstallationPhase.MayBeIncomplete);
                }

                item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = GogInstallPathHelper.ToStoredPath(
                    launchInfo.InstallRoot,
                    Workspace.Settings.PreferPortableLaunchPaths);
                item.CustomFields[CustomFieldKeyHelper.StoreInstallPlatform] = installRequest.Platform == GogInstallPlatform.Windows ? "windows" : "linux";
                if (installRequest.Platform == GogInstallPlatform.Windows && installRequest.Runner != null)
                {
                    item.CustomFields[CustomFieldKeyHelper.StoreInstallRunnerVersionId] = installRequest.Runner.Id;
                    item.CustomFields[CustomFieldKeyHelper.StoreInstallWindowsInstallerPreference] = ToInstallerPreferenceStorageValue(installRequest.WindowsInstallerPreference);
                }
                else
                {
                    item.CustomFields.Remove(CustomFieldKeyHelper.StoreInstallRunnerVersionId);
                    item.CustomFields.Remove(CustomFieldKeyHelper.StoreInstallWindowsInstallerPreference);
                }

                try
                {
                    installedDirectory.Verify();
                    GogInstallDirectorySafety.WriteMarker(launchDirectory.Path, item, expected: launchDirectory);
                    if (launchDirectory != installedDirectory)
                        GogInstallDirectorySafety.WriteMarker(installedDirectory.Path, item, expected: installedDirectory);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Warning] Failed to write final install marker to '{launchInfo.InstallRoot}': {ex.Message}");
                    AppendProcessLog(
                        progressLogVm,
                        string.Format(
                            T(
                                "Gog.Install.MarkerWriteWarningFormat",
                                "Installation succeeded, but Retromind could not mark the install directory as managed: {0}"),
                            BuildShortErrorDetail(ex)));
                }

                UpdateInstalledGogFingerprint(item, selectedInstallerPackage, checkedCurrentOffer: installPlan == null);
                if (installRequest.CleanInstall)
                {
                    item.GogDlcInstallations = installedDlcsToReapply.Length == 0 ? null : installedDlcsToReapply
                        .Select(state => new GogDlcInstallationState
                        {
                            ProductId = state.ProductId, Title = state.Title,
                            Platform = installRequest.Platform == GogInstallPlatform.Linux ? "linux" : "windows",
                            Incomplete = true
                        }).ToList();
                    item.CustomFields = item.CustomFields
                        .Where(static field => field.Key != CustomFieldKeyHelper.StoreDlcUpdateAvailable)
                        .ToDictionary(static field => field.Key, static field => field.Value, StringComparer.Ordinal);
                    if (item.GogDlcInstallations != null)
                        SetGogDlcUpdateAvailability(item, true);
                }

                NotifyPlayAvailabilityChanged();
                var directTransferred = false;
                Action? release = workflowResult is { ArchivePending: false, StagingUse: { } staged }
                    ? () =>
                    {
                        if (directTransferred)
                            return;
                        try { launchDirectory.Verify(); }
                        catch (IOException) { return; }
                        catch (UnauthorizedAccessException) { return; }
                        if (GogInstallDirectorySafety.HasOwnershipMarker(launchDirectory.Path, item))
                            AppendProcessLog(progressLogVm, FormatStagingCleanup(staged.Release()));
                    }
                    : null;
                if (workflowResult.ArchivePending)
                    preparedOperation = null;
                var saved = await SaveGogInstallationAsync(item, selectedInstallerPackage, preferredPlatform,
                    confirmsRepair: operation == GogInstallOperation.Reinstall, release: release, preparedOperation: preparedOperation,
                    archiveCompletion: workflowResult.ArchiveCompletion, fromQueue: fromQueue, preparedInstall: installPlan != null,
                    installationToken: operationToken, beforeSave: applied =>
                    {
                        if (family != null && (applied.Receipt == null || checkpointComponent?.Invoke(storeGameId,
                            GogInstallComponentState.AppliedPendingSave, applied.Receipt, workflowResult.QueuedStagingRelease) != true))
                            return false;
                        if (family == null && workflowResult.QueuedStagingRelease != null &&
                            checkpointStaging?.Invoke(workflowResult.QueuedStagingRelease) == false)
                            return false;
                        return TransferDirectStaging(workflowResult.StagingUse, item,
                            storeGameId, installedDirectory.Path, applied.Receipt, downloadSettings, false, workflowResult.ArchivePending,
                            out directTransferred);
                    });
                var installation = StoreInstallationReceipt.Read(item);
                if (installation != null) installation = installation with { PreparedOriginalOperation = preparedOperation,
                    ArchiveGeneration = fromQueue ? workflowResult.ArchiveCompletion?.Generation : null,
                    CanMatchUpdateRevision = GogInstallerFingerprint.HasProviderIdentity(selectedInstallerPackage) };
                if (!saved)
                {
                    AppendProcessLog(progressLogVm, OperationSavePendingMessage());
                    if (family != null)
                    {
                        return new(GogInstallationPhase.PartiallyApplied, installation, workflowResult.ArchivePending);
                    }
                    return new(GogInstallationPhase.SavePending, installation, workflowResult.ArchivePending,
                        installPlan == null ? null : workflowResult.QueuedStagingRelease);
                }

                confirmedResult = new(GogInstallationPhase.Confirmed, installation, workflowResult.ArchivePending,
                    workflowResult.QueuedStagingRelease);
                if (!workflowResult.ArchivePending)
                {
                    if (installation == null)
                        release?.Invoke();
                    if (workflowResult.QueuedStagingRelease is { } queuedRelease)
                        AppendProcessLog(progressLogVm, FormatStagingCleanup(
                            new(queuedRelease.Path, GogStagingCleanupStatus.Deferred)));
                    if (directTransferred)
                        AppendProcessLog(progressLogVm, FormatStagingCleanup(
                            new(downloadedPackage.StagingDirectory, GogStagingCleanupStatus.Deferred)));
                }
                else
                    AppendProcessLog(progressLogVm, FormatStagingCleanup(new(downloadedPackage.StagingDirectory, GogStagingCleanupStatus.Retained)));

                AppendProcessLog(progressLogVm, family != null
                    ? T("Gog.Install.BaseCompleted", "Main game installed. Applying prepared add-ons…")
                    : workflowResult.PackageFilesVerified == false
                    ? T("Gog.Install.SuccessUnverified", "Installation completed. File integrity was not verified.")
                    : T("Gog.Install.Success", "Installation completed."));
                if (workflowResult.ArchivePending)
                    AppendProcessLog(progressLogVm, GogArchiveStrings.Get("Publication.InstallationArchivePending",
                        "The archive is still pending. The installer files were kept for retry."));

                if (family != null)
                {
                    confirmedResult = new(GogInstallationPhase.PartiallyApplied, installation, workflowResult.ArchivePending);
                    if (installation?.Receipt == null ||
                        checkpointComponent?.Invoke(storeGameId, GogInstallComponentState.Applied, installation.Receipt,
                            workflowResult.QueuedStagingRelease) != true)
                        return confirmedResult;

                    if (!await ApplyPreparedGogDlcsAsync(item, family, installedDlcsToReapply, owner,
                            progressLogVm, downloadSettings, windowsPrefix, destination.IsReferenced,
                            archiveAuthorization, queuedPayload, checkpointComponent))
                        return confirmedResult;
                    AppendProcessLog(progressLogVm, T("Gog.Install.Success", "Installation completed."));
                    confirmedResult = new(GogInstallationPhase.Confirmed, installation, workflowResult.ArchivePending);
                }
                else if (installedDlcsToReapply.Length > 0)
                {
                    await ReapplyInstalledGogDlcsAsync(
                        item,
                        installedDlcsToReapply,
                        owner,
                        progressLogVm,
                        downloadSettings,
                        windowsPrefix,
                        destination.IsReferenced,
                        archiveAuthorization,
                        queuedPayload?.Dlcs);
                }
            }
            finally
            {
                progressLogVm.MarkFinished();
                UiThreadHelper.Post(() =>
                {
                    progressLogVm.IsRunning = false;
                    // A cancelled clean install may have removed the executable while leaving
                    // the stored paths intact. Refresh file-dependent actions in either case.
                    item.NotifyStorePresentationChanged();
                    NotifyPlayAvailabilityChanged();
                });
            }
        }
        catch (Exception) when (fromQueue && confirmedResult.Phase is GogInstallationPhase.Confirmed or GogInstallationPhase.PartiallyApplied)
        {
            // Follow-up work can fail after the queue's base installation has been confirmed.
            return confirmedResult;
        }

        return confirmedResult;
    }

    internal static string FormatStagingCleanup(GogStagingCleanup cleanup) => cleanup.Status == GogStagingCleanupStatus.Protected
        ? FormatProtectedStaging(cleanup.Path, cleanup.Protection) : string.Format(CultureInfo.CurrentCulture,
        cleanup.Status switch
        {
            GogStagingCleanupStatus.Removed => T("Gog.Staging.Removed", "Removed installer staging at {0}."),
            GogStagingCleanupStatus.Missing => T("Gog.Staging.Missing", "Installer staging was already absent at {0}."),
            GogStagingCleanupStatus.Retained => T("Gog.Staging.Retained", "Installer files were kept in this directory.\n{0}"),
            GogStagingCleanupStatus.Deferred => T("Gog.Staging.Deferred", "Installer staging at {0} is in use by the download queue. Cleanup was deferred."),
            _ => T("Gog.Staging.Incomplete", "Installer staging cleanup did not finish at {0}. {1}")
        }, cleanup.Path, cleanup.Error);

    internal static string FormatProtectedStaging(string path, GogStagingProtection protection) =>
        string.Format(CultureInfo.CurrentCulture, T("Gog.Staging.Protected", "Temporary download files were kept. {0}\n{1}"),
            protection switch
            {
                GogStagingProtection.ArchiveReceiptChanged => T("Gog.Staging.ArchiveReceiptChanged",
                    "The archive package receipt changed after confirmation."),
                GogStagingProtection.ArchiveFilesUnconfirmed => T("Gog.Staging.ArchiveFilesUnconfirmed",
                    "The installer files in the archive could not be confirmed."),
                GogStagingProtection.ArchiveUnavailable => T("Gog.Staging.ArchiveUnavailable",
                    "The archive medium could not be confirmed."),
                GogStagingProtection.ArchiveUnconfirmed => T("Gog.Staging.ArchiveUnconfirmed",
                    "The archived copy could not be confirmed."),
                GogStagingProtection.Io => T("Gog.Staging.CleanupIo", "A storage error interrupted staging cleanup."),
                _ => T("Gog.Staging.FilesUnconfirmed", "The files in staging could not be verified for removal.")
            }, path);

    private async Task<(bool Confirmed, PrefixResolution? Prefix)> ConfirmGogPrefixOverrideAsync(
        Window owner, MediaItem item, WinePrefixRuntime? selectedRuntime = null)
    {
        var emulator = string.IsNullOrWhiteSpace(item.EmulatorId)
            ? string.IsNullOrWhiteSpace(item.LauncherPath) && !selectedRuntime.HasValue
                ? Workspace.FindInheritedEmulator(item) : null
            : Workspace.Settings.Emulators.FirstOrDefault(candidate => candidate.Id == item.EmulatorId);
        var overrides = LaunchInheritanceResolver.ResolveEnvironmentOverrides(Workspace.Settings, emulator,
            Workspace.FindParentNode(item), Workspace.GetRootItems(), item.EnvironmentOverrides, item.RunnerVersionId,
            matchNodesById: true);
        var runtime = selectedRuntime ?? WinePrefixService.RuntimeForExecutable(item.LauncherPath ?? emulator?.Path) ??
            (LaunchRuntimeHelper.ContainsUmuHints(overrides) ? WinePrefixRuntime.Umu :
                LaunchRuntimeHelper.ContainsProtonHints(overrides) ? WinePrefixRuntime.Proton : WinePrefixRuntime.Wine);
        var prefix = WinePrefixService.ResolveExplicitOverride(runtime, overrides, out var specified);
        if (!specified)
            return (true, null);
        if (prefix is not { CanPrepare: true, ResolvedWindowsPrefix: { } target } ||
            StoreInstallPathSafety.IsDangerousInstallPath(prefix.CompatRoot) ||
            StoreInstallPathSafety.IsDangerousInstallPath(target))
        {
            await ShowInfoDialog(owner, T("Gog.Install.PrefixOverrideInvalid",
                "The environment override does not select a usable Windows prefix. Check the paths in the media editor."));
            return (false, null);
        }

        var confirmed = await ShowConfirmDialog(owner, string.Format(
            T("Gog.Install.PrefixOverrideConfirm", "The launch environment selects this Windows prefix:\n\n{0}\n\nUse it for this GOG installation?"),
            target));
        return (confirmed, confirmed ? prefix : null);
    }

    private async Task<GogInstallDestination?> PrepareGogInstallDirectoryAsync(
        Window owner,
        MediaItem item,
        GogInstallDialogViewModel.GogInstallDialogResult request,
        GogInstallOperation operation)
    {
        var assessment = await Task.Run(() => GogInstallDirectorySafety.Assess(
            request.InstallPath,
            item,
            rejectSymbolicLinks: false));

        if (!assessment.IsAllowed)
        {
            var message = assessment.Status switch
            {
                GogInstallDirectoryStatus.DangerousPath => string.Format(
                    T(
                        "Gog.Install.DirectoryUnsafeFormat",
                        "The selected install directory is unsafe and cannot be used:\n{0}"),
                    assessment.FullPath),
                GogInstallDirectoryStatus.SymbolicLink => string.Format(
                    T(
                        "Gog.Install.DirectorySymbolicLinkFormat",
                        "The selected install directory or one of its parent folders is a symbolic link:\n{0}"),
                    assessment.FullPath),
                GogInstallDirectoryStatus.UnreadableDirectory => string.Format(
                    T(
                        "Gog.Install.DirectoryUnreadableFormat",
                        "Retromind could not inspect the selected install directory:\n{0}"),
                    assessment.FullPath),
                GogInstallDirectoryStatus.UnownedDirectory => string.Format(
                    T(
                        "Gog.Install.DirectoryUnownedFormat",
                        "The selected directory contains files but is not recognized as this game's Retromind installation. Choose another directory or empty it manually:\n{0}"),
                    assessment.FullPath),
                _ => string.Format(
                    T(
                        "Gog.Install.DirectoryInvalidFormat",
                        "The selected install directory is invalid:\n{0}"),
                    assessment.FullPath)
            };

            await ShowInfoDialog(owner, message);
            return null;
        }

        Task ShowSharedDirectoryBlockedAsync() => ShowInfoDialog(
                owner,
                string.Format(
                    T(
                        "Gog.Install.DirectorySharedFormat",
                        "The selected install directory is also used by another library item and cannot be managed safely:\n{0}"),
                    assessment.FullPath));

        try
        {
            var existing = await Task.Run(() =>
                assessment.Status == GogInstallDirectoryStatus.NewDirectory
                    ? (StoreDirectoryDeletionHelper.DirectoryIdentity?)null
                    : StoreMutationSafety.CaptureInstallDirectory(assessment.FullPath, removeRoot: false));
            Func<string, Task<bool>> isReferenced = path => IsInstallDirectoryUsedByAnotherItemAsync(path, item);
            if (await isReferenced(assessment.FullPath))
            {
                if (assessment.Status != GogInstallDirectoryStatus.OwnedDirectory || existing is not { } owned)
                {
                    await ShowSharedDirectoryBlockedAsync();
                    return null;
                }

                var confirmedUse = await ConfirmSharedGogInstallAsync(item, owned, operation, request,
                    message => ShowConfirmDialog(owner, message), ShowSharedDirectoryBlockedAsync);
                if (confirmedUse == null)
                    return null;
                isReferenced = confirmedUse;
            }

            if (request.CleanInstall && assessment.Status == GogInstallDirectoryStatus.OwnedDirectory)
            {
                var confirmed = await ShowConfirmDialog(
                    owner,
                    string.Format(
                        T(
                            "Gog.Install.CleanInstallConfirmFormat",
                            "Clean install will permanently delete the contents of this Retromind-managed game directory, including mods and other files stored there. The separate Wine/Proton prefix is preserved:\n{0}\n\nContinue?"),
                        assessment.FullPath));
                if (!confirmed)
                    return null;
            }

            if (await isReferenced(assessment.FullPath))
                throw new IOException($"The game folder is also used by another library item: '{assessment.FullPath}'.");

            return await Task.Run(() =>
            {
                existing?.Verify();
                var current = GogInstallDirectorySafety.Assess(assessment.FullPath, item, rejectSymbolicLinks: false);
                if (!current.IsAllowed || current.Status != assessment.Status)
                    throw new IOException($"The game folder changed before installation: '{assessment.FullPath}'.");

                if (current.Status != GogInstallDirectoryStatus.OwnedDirectory)
                    GogInstallDirectorySafety.WriteMarker(assessment.FullPath, item, incomplete: true, expected: existing);
                return new GogInstallDestination(existing ?? StoreMutationSafety.CaptureInstallDirectory(
                    assessment.FullPath, removeRoot: false), isReferenced);
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] Failed to write install marker to '{assessment.FullPath}': {ex.Message}");
            await ShowInfoDialog(
                owner,
                string.Format(
                    T(
                        "Gog.Install.MarkerWriteFailedFormat",
                        "Retromind could not safely claim the install directory: {0}"),
                    BuildShortErrorDetail(ex)));
            return null;
        }
    }

    internal async Task<Func<string, Task<bool>>?> ConfirmSharedGogInstallAsync(MediaItem item,
        StoreDirectoryDeletionHelper.DirectoryIdentity directory, GogInstallOperation operation,
        GogInstallDialogViewModel.GogInstallDialogResult request,
        Func<string, Task<bool>> confirm, Func<Task> showBlocked)
    {
        if (operation is not (GogInstallOperation.Update or GogInstallOperation.Reinstall) || request.CleanInstall ||
            !await UiThreadHelper.InvokeAsync(IsRegisteredInstallation) ||
            await FindSharedInstallGamesAsync(directory.Path, item) is not { Count: > 0 } games)
        {
            await showBlocked();
            return null;
        }

        var titles = string.Join("\n", games.Select(game => "• " + BuildShortErrorDetail(game.Title)));
        var prompt = operation == GogInstallOperation.Update
            ? T("Gog.Update.SharedDirectoryConfirm",
                "Other library items use the install folder for {0}:\n{1}\n\n{2}\n\nUpdating can change shared files and affect the other games. Install the update?")
            : T("Gog.Install.SharedDirectoryReinstallConfirm",
                "Other library items use the install folder for {0}:\n{1}\n\n{2}\n\nReinstalling can change shared files and affect the other games. Reinstall in this folder?");
        if (!await confirm(string.Format(CultureInfo.CurrentCulture, prompt, item.Title, titles, directory.Path)))
            return null;

        var approvedGames = games.ToHashSet();
        return async path =>
        {
            if (!FileSystemPathIdentity.Equals(Path.TrimEndingDirectorySeparator(path), directory.Path) ||
                !await UiThreadHelper.InvokeAsync(IsRegisteredInstallation))
                return true;

            await Task.Run(directory.Verify);
            var current = await FindSharedInstallGamesAsync(directory.Path, item);
            return current == null || current.Any(game => !approvedGames.Contains(game));
        };

        bool IsRegisteredInstallation() => Workspace.FindParentNode(item) != null &&
            GetPreferredInstalledGogPlatform(item) == request.Platform &&
            StoreInstallPathHelper.TryResolveStoredPath(item.CustomFields.GetValueOrDefault(
                CustomFieldKeyHelper.StoreInstallPath), out var registered) &&
            FileSystemPathIdentity.Equals(Path.TrimEndingDirectorySeparator(registered), directory.Path);
    }

    private async Task<bool> EnsureGogSignInForInstallAsync(Window owner, bool forceInteractiveSignIn = false)
    {
        if (!forceInteractiveSignIn)
        {
            StoreAuthState authState;
            try
            {
                authState = await _gogStoreAuthProvider.GetAuthStateAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GOG] Failed to query auth state for install: {ex.Message}");
                await ShowInfoDialog(owner, T("Gog.AuthCheckFailed", "GOG sign-in state could not be verified."));
                return false;
            }

            if (authState.IsAuthenticated)
                return true;

            try
            {
                var refreshed = await _gogStoreAuthProvider.TryRefreshSessionAsync();
                if (refreshed)
                    return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GOG] Silent session refresh failed (install): {ex.Message}");
            }
        }

        var promptMessage = forceInteractiveSignIn
            ? T("Gog.SignInRetryPrompt", "GOG session appears to be invalid or expired. Sign in again now?")
            : T("Gog.SignInRequiredPrompt", "GOG sign-in is required. Open secure sign-in now?");

        var signIn = await ShowConfirmDialog(owner, promptMessage);
        if (!signIn)
            return false;

        try
        {
            await _gogStoreAuthProvider.SignInInteractiveAsync(
                (challenge, signInCt) => ResolveGogSignInChallengeAsync(owner, challenge, signInCt));
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (TimeoutException ex)
        {
            Debug.WriteLine($"[GOG] Interactive sign-in timed out (install): {ex.Message}");
            await ShowInfoDialog(owner, T("Gog.SignInTimeout", "GOG sign-in timed out. Please retry."));
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] Interactive sign-in failed (install, {ex.GetType().Name}).");
            await ShowInfoDialog(owner, GetGogSignInErrorMessage(ex));
            return false;
        }
    }

    internal static string ResolveDefaultGogInstallPath(MediaItem item, string storeGameId)
    {
        if (item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreInstallPath, out var savedPath) &&
            GogInstallPathHelper.TryResolveStoredPath(savedPath, out var resolvedSavedPath))
        {
            return resolvedSavedPath;
        }

        // If a legacy native Linux installation could not be adopted and its
        // directory was removed later, retain the former location as the next
        // installation suggestion. This is only a dialog default and does not
        // claim ownership of the directory.
        var previousLaunchPath = item.GetPrimaryLaunchPath();
        if (!string.IsNullOrWhiteSpace(previousLaunchPath) &&
            string.Equals(Path.GetFileName(previousLaunchPath), "start.sh", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var previousInstallPath = Path.GetDirectoryName(Path.GetFullPath(previousLaunchPath));
                if (!string.IsNullOrWhiteSpace(previousInstallPath))
                    return previousInstallPath;
            }
            catch
            {
                // Invalid legacy paths fall through to the normal GOG default.
            }
        }

        var safeTitle = PathHelper.SanitizePathSegment(item.Title);
        if (string.IsNullOrWhiteSpace(safeTitle))
            safeTitle = $"gog_{storeGameId}";

        return Path.Combine(AppPaths.LibraryRoot, "Games", "GOG", safeTitle);
    }

    internal static GogInstallPlatform? GetPreferredInstalledGogPlatform(MediaItem item)
    {
        if (!item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreInstallPlatform, out var raw) ||
            string.IsNullOrWhiteSpace(raw))
        {
            return GogLaunchConfigurationHelper.InferLegacyInstallPlatform(item);
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "linux" => GogInstallPlatform.Linux,
            "windows" => GogInstallPlatform.Windows,
            _ => null
        };
    }

    private static GogWindowsInstallerPreference? GetPreferredInstalledWindowsInstallerPreference(MediaItem item)
    {
        if (!item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreInstallWindowsInstallerPreference, out var raw) ||
            string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "prefer64" or "64" => GogWindowsInstallerPreference.Prefer64,
            "prefer32" or "32" => GogWindowsInstallerPreference.Prefer32,
            "auto" or "autoprefer64" => GogWindowsInstallerPreference.AutoPrefer64,
            _ => null
        };
    }

    private static string ToInstallerPreferenceStorageValue(GogWindowsInstallerPreference value)
    {
        return value switch
        {
            GogWindowsInstallerPreference.Prefer64 => "prefer64",
            GogWindowsInstallerPreference.Prefer32 => "prefer32",
            _ => "auto"
        };
    }

    private async Task<string?> BrowseFolderForGogInstallAsync(Window owner)
    {
        var storageProvider = StorageProvider ?? owner.StorageProvider;
        var result = await storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = T("Gog.Install.PickInstallPathTitle", "Select install folder"),
            AllowMultiple = false
        });

        if (result == null || result.Count == 0)
            return null;

        return result[0].Path.LocalPath;
    }

    private async Task<bool> ValidateGogInstallRuntimeRequirementsAsync(
        Window owner,
        GogInstallDialogViewModel.GogInstallDialogResult request)
    {
        if (request.Platform != GogInstallPlatform.Windows)
            return true;

        if (request.Runner == null)
        {
            await ShowInfoDialog(
                owner,
                T(
                    "Gog.Install.ValidationRunnerRequired",
                    "Select a Wine/Proton runner for Windows installation."));
            return false;
        }

        if (string.IsNullOrWhiteSpace(GogLaunchConfigurationHelper.ResolveRunnerExecutablePath(
                request.Runner.Kind,
                request.Runner.Path)))
        {
            await ShowInfoDialog(
                owner,
                string.Format(
                    T(
                        "Gog.Install.RunnerInvalidFormat",
                        "The selected runner '{0}' is unavailable or incomplete. Check its path in Settings -> Runner."),
                    request.Runner.Name));
            return false;
        }

        if (string.IsNullOrWhiteSpace(EmulatorResolverHelper.ResolveSystemWine()))
        {
            await ShowInfoDialog(
                owner,
                T(
                    "Gog.Install.SystemWineRequired",
                    "Installing GOG Windows games requires system Wine. Install Wine and try again."));
            return false;
        }

        if (request.Runner.Kind != RunnerVersionKind.Proton || IsUmuRunAvailable())
            return true;

        await ShowInfoDialog(
            owner,
            T(
                "Gog.Install.UmuRequired",
                "Proton runner requires umu-run in PATH. Install umu or choose a Wine runner."));
        return false;
    }

    private static bool IsUmuRunAvailable()
        => !string.IsNullOrWhiteSpace(EnvironmentPathHelper.TryFindExecutableInCurrentPath("umu-run"));

    internal bool ApplyDetectedGogLaunchConfiguration(
        MediaItem item,
        string storeGameId,
        GogInstallDialogViewModel.GogInstallDialogResult request,
        GogDetectedLaunchInfo launchInfo,
        bool preserveRunnerInheritance)
    {
        if (string.IsNullOrWhiteSpace(launchInfo.ExecutablePath))
            return false;

        string? launcherPath;
        string? launcherArgs;
        string? runnerVersionId;
        string? prefixPath;
        if (request.Platform == GogInstallPlatform.Windows)
        {
            var runner = request.Runner;
            if (runner == null)
                return false;

            var runnerExecutable = GogLaunchConfigurationHelper.ResolveRunnerExecutablePath(
                runner.Kind,
                runner.Path);
            if (string.IsNullOrWhiteSpace(runnerExecutable))
                return false;

            if (runner.Kind == RunnerVersionKind.Proton && !IsUmuRunAvailable())
                return false;

            launcherPath = runner.Kind == RunnerVersionKind.Proton
                ? "umu-run"
                : PortablePathHelper.ConvertPathToPortableIfInsideDataRootPreserveEmpty(runnerExecutable)
                  ?? runnerExecutable;
            launcherArgs = string.IsNullOrWhiteSpace(launchInfo.LaunchArguments)
                ? "{file}"
                : LaunchArgumentHelper.NormalizeWhitespace($"{{file}} {launchInfo.LaunchArguments}");
            runnerVersionId = preserveRunnerInheritance ? null : runner.Id;

            prefixPath = item.PrefixPath;
            if (string.IsNullOrWhiteSpace(prefixPath))
            {
                var safeTitle = PrefixPathHelper.SanitizePrefixFolderName(item.Title);
                var folderName = string.IsNullOrWhiteSpace(safeTitle)
                    ? $"gog_{storeGameId}"
                    : $"gog_{storeGameId}_{safeTitle}";
                prefixPath = Path.Combine("Prefixes", folderName);
            }
        }
        else
        {
            launcherPath = null;
            launcherArgs = launchInfo.LaunchArguments?.Replace("{file}", "{{file}}", StringComparison.Ordinal);
            runnerVersionId = null;
            prefixPath = null;
        }

        var storedFilePath = launchInfo.ExecutablePath;
        var storedFileKind = MediaFileKind.Absolute;
        if (Workspace.Settings.PreferPortableLaunchPaths &&
            PortablePathHelper.TryMakeDataRelativeIfInsideDataRoot(launchInfo.ExecutablePath, out var relativeExecutable))
        {
            storedFilePath = relativeExecutable;
            storedFileKind = MediaFileKind.LibraryRelative;
        }

        var files = new List<MediaFileRef>
        {
            new()
            {
                Kind = storedFileKind,
                Path = storedFilePath,
                Index = 1
            }
        };
        var workingDirectory = PortablePathHelper.ConvertPathToPortableIfInsideDataRootPreserveEmpty(
            launchInfo.WorkingDirectory);

        item.Files = files;
        item.WorkingDirectory = workingDirectory;
        item.LauncherPath = launcherPath;
        item.LauncherArgs = launcherArgs;
        item.RunnerVersionId = runnerVersionId;
        item.PrefixPath = prefixPath;
        GogLaunchConfigurationHelper.SetInstalledMediaType(item, request.Platform);

        return true;
    }

    internal async Task<GogDetectedLaunchInfo?> DetectGogLaunchInfoAsync(
        MediaItem item,
        string selectedInstallPath,
        string storeGameId,
        GogInstallPlatform platform, bool allowProviderLookup = true)
    {
        var local = _gogLaunchDetectionService.DetectFromLocalMetadata(
            selectedInstallPath,
            storeGameId,
            platform);
        if (local.Product is { } product)
            return PreferInstallerScript(product);

        if (allowProviderLookup)
        {
            try
            {
                var playTasks = await _gogInstallService.GetGameDetailsPlayTasksAsync(storeGameId).ConfigureAwait(false);
                var fromPlayTasks = GogLaunchDetectionService.DetectFromPlayTasks(
                    selectedInstallPath,
                    platform,
                    playTasks,
                    allowPathFallback: !local.HasConflictingMetadata,
                    out var ambiguous);
                if (fromPlayTasks != null)
                    return PreferInstallerScript(fromPlayTasks);
                if (ambiguous)
                    return null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[GOG] playTasks fallback detection failed: {ex.Message}");
            }
        }

        if (local.HasConflictingMetadata)
            return null;
        if (local.Legacy is { } legacy)
            return PreferInstallerScript(legacy);
        var fromFilesystemFallback = _gogLaunchDetectionService.DetectFromFilesystem(
            item.Title,
            selectedInstallPath,
            platform);
        return fromFilesystemFallback == null ? null : PreferInstallerScript(fromFilesystemFallback);

        GogDetectedLaunchInfo PreferInstallerScript(GogDetectedLaunchInfo info) =>
            platform == GogInstallPlatform.Linux && !local.HasConflictingMetadata
                ? _gogLaunchDetectionService.PreferLinuxStartScript(info, selectedInstallPath) : info;
    }

    private async Task<GogDetectedLaunchInfo?> PromptForManualExecutableFallbackAsync(
        Window owner,
        GogInstallDialogViewModel.GogInstallDialogResult request)
    {
        var storageProvider = StorageProvider ?? owner.StorageProvider;
        if (storageProvider == null)
            return null;

        var options = new FilePickerOpenOptions
        {
            Title = T("Gog.Install.PickExecutableTitle", "Select launch executable"),
            AllowMultiple = false
        };

        if (request.Platform == GogInstallPlatform.Windows)
        {
            options.FileTypeFilter = new[]
            {
                new FilePickerFileType("Windows executables")
                {
                    Patterns = new[] { "*.exe" }
                }
            };
        }

        var result = await storageProvider.OpenFilePickerAsync(options);
        var selectedFile = result?.FirstOrDefault();
        if (selectedFile == null)
            return null;

        var executablePath = selectedFile.Path.LocalPath;
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            return null;

        var workingDirectory = Path.GetDirectoryName(executablePath);
        var installRoot = request.InstallPath;
        if (string.IsNullOrWhiteSpace(installRoot) || !Directory.Exists(installRoot))
            installRoot = workingDirectory ?? request.InstallPath;

        return new GogDetectedLaunchInfo(
            executablePath,
            null,
            workingDirectory,
            installRoot);
    }

}
