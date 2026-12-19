using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopGogWorkflow
{
    internal static GogDlcInstallationState[] ReadInstalledDlcs(MediaItem item) =>
        item.GogDlcInstallations?.Where(state => !string.IsNullOrWhiteSpace(state.ProductId)).ToArray() ?? [];

    internal bool CanManageGogDlcs(MediaItem? item) =>
        !IsLaunchInProgress && !IsAdditionalInstallerReserved(item) && GogMediaItemStateHelper.IsInstalled(item);

    internal async Task ShowGogDlcManagerAsync(MediaItem? item)
    {
        if (!CanManageGogDlcs(item) || item == null || CurrentWindow is not { } owner)
            return;

        await ShowGogDlcManagerAsync(item, owner);
    }

    internal async Task ShowGogDlcManagerAsync(MediaItem item, Window owner)
    {
        var gameId = GogMediaItemStateHelper.TryGetGameId(item);
        if (string.IsNullOrWhiteSpace(gameId))
            return;

        if (!CanManageGogDlcs(item))
            return;

        IsLaunchInProgress = true;
        try
        {
            var installedPlatform = TryResolveInstalledGogPath(item, out _)
                ? GetPreferredInstalledGogPlatform(item)
                : null;
            var downloadSettings = Workspace.Settings.Downloads;
            var dialog = new GogDlcDialogView();
            var viewModel = new GogDlcDialogViewModel(
                _gogInstallService,
                gameId,
                installedPlatform,
                item.GogDlcInstallations,
                (entries, keepOfflineInstallers, ct) => InstallGogDlcsAsync(
                    item,
                    entries,
                    dialog,
                    ct,
                    downloadSettings with { KeepGogInstallers = keepOfflineInstallers }),
                hasUpdate => SetGogDlcUpdateAvailability(item, hasUpdate),
                keepOfflineInstallers: downloadSettings.KeepGogInstallers,
                canArchiveInstallers: downloadSettings.GameArchiveRoot != null || downloadSettings.KeepGogInstallers ||
                    await Task.Run(() => GameArchiveConfiguration.HasLegacyArchive(downloadSettings, AppPaths.DataRoot)));
            ConnectDlcSaveStatus(viewModel, item);
            dialog.DataContext = viewModel;
            await dialog.ShowDialog(owner);
        }
        finally
        {
            IsLaunchInProgress = false;
        }
    }

    internal async Task<GogDlcInstallBatchResult> InstallGogDlcsAsync(
        MediaItem item,
        IReadOnlyList<GogDlcCatalogEntry> entries,
        Window owner,
        CancellationToken dialogCancellationToken,
        DownloadSettings downloadSettings,
        ProcessLogViewModel? existingProgressLog = null,
        PrefixResolution? windowsPrefix = null,
        bool reapplyInstalled = false,
        Func<string, Task<bool>>? isInstallDirectoryReferenced = null,
        IReadOnlyList<GogDlcInstallationState>? previousInstallations = null,
        GogArchiveInstallAuthorization? reapplyAuthorization = null, GogPreparedDlcApprovals? preparedDlcs = null,
        GogPreparedInstallPlan? localPlan = null, Guid? queueJob = null,
        GogComponentCheckpoint? checkpointComponent = null)
    {
        if (entries.Count == 0)
            return new GogDlcInstallBatchResult(new HashSet<string>(), string.Empty);

        await using var directPlan = reapplyInstalled ? null :
            await GogArchiveInstallAuthorization.CaptureAsync(downloadSettings, entries.Select(e => e.ProductId).ToArray());
        var archiveAuthorization = reapplyInstalled ? reapplyAuthorization : directPlan;
        isInstallDirectoryReferenced ??= path => IsInstallDirectoryUsedByAnotherItemAsync(path, item);
        var baseGameId = GogMediaItemStateHelper.TryGetGameId(item);
        var platform = GetPreferredInstalledGogPlatform(item);
        if (string.IsNullOrWhiteSpace(baseGameId) ||
            !platform.HasValue ||
            !TryResolveInstalledGogPath(item, out var installPath))
        {
            return CreateGogDlcInstallError(
                T("Gog.Dlc.MainGameRequired", "Install the main game before installing DLCs."));
        }

        if (platform == GogInstallPlatform.Windows &&
            string.IsNullOrWhiteSpace(EmulatorResolverHelper.ResolveSystemWine()))
        {
            return CreateGogDlcInstallError(
                T("Gog.Dlc.SystemWineRequired", "Installing or updating Windows DLCs requires system Wine."));
        }

        if (platform == GogInstallPlatform.Windows && windowsPrefix == null)
        {
            var (confirmed, prefix) = await ConfirmGogPrefixOverrideAsync(owner, item);
            if (!confirmed)
                return CreateGogDlcInstallError(T("Gog.Install.Cancelled", "Installation cancelled by user."));
            windowsPrefix = prefix;
        }

        if (localPlan == null && !await EnsureGogSignInForInstallAsync(owner))
        {
            return CreateGogDlcInstallError(
                T("Gog.Dlc.SignInRequired", "DLC installation or update requires a GOG sign-in."));
        }

        var windowsInstallerPreference = GetPreferredInstalledWindowsInstallerPreference(item) ??
            GogWindowsInstallerPreference.AutoPrefer64;

        var ownsProgressLog = existingProgressLog == null;
        var progressLogVm = existingProgressLog;
        if (progressLogVm == null)
        {
            var progressTitle = string.Format(
                CultureInfo.CurrentCulture,
                T("Gog.Dlc.ProgressTitleFormat", "GOG DLC installation - {0}"),
                string.IsNullOrWhiteSpace(item.Title) ? "GOG" : item.Title);
            progressLogVm = new ProcessLogViewModel(progressTitle, newestFirst: true);
            var progressLogView = new ProcessLogView { DataContext = progressLogVm };
            await UiThreadHelper.InvokeAsync(() => progressLogView.Show(owner));
            progressLogVm.EnableCancel();
        }

        var installedProductIds = new HashSet<string>(StringComparer.Ordinal);
        var incompleteProductIds = new HashSet<string>(StringComparer.Ordinal);
        var installedCount = 0;
        var updatedCount = 0;
        var failureMessages = new List<string>();
        var wasCancelled = false;

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            dialogCancellationToken,
            progressLogVm.Token);
        var ct = linkedCancellation.Token;

        try
        {
            StoreDirectoryDeletionHelper.DirectoryIdentity target;
            try
            {
                target = await Task.Run(() => GogInstallDirectorySafety.CaptureDlcInstallDirectory(item,
                    baseGameId, installPath, ct), ct);
                if (await isInstallDirectoryReferenced(target.Path))
                    throw new IOException($"The game folder is also used by another library item: '{target.Path}'.");
                target.Verify();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                AppendProcessLog(progressLogVm, ex.Message);
                return BuildResult(ex.Message);
            }

            for (var index = 0; index < entries.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var entry = entries[index];
                if (entry.ProductId.Length == 0 || !entry.ProductId.All(char.IsAsciiDigit) || entry.ProductId == baseGameId)
                {
                    var message = T("Gog.Dlc.InvalidIdentity", "GOG did not provide a valid DLC identity.");
                    failureMessages.Add(message);
                    AppendProcessLog(progressLogVm, message);
                    continue;
                }
                var component = localPlan?.Dlcs?.Single(part => part.Product == entry.ProductId);
                using var preparedSource = component == null ? null : await OpenPreparedGogSourceAsync(owner, downloadSettings, component);
                if (component != null && preparedSource == null)
                {
                    checkpointComponent?.Invoke(entry.ProductId, GogInstallComponentState.Failed, problem: GogInstallProblem.Source);
                    return BuildResult(PreparedGogSourceUnavailableMessage, incompleteProductIds);
                }
                GogInstallerPackage? installerPackage;
                try
                {
                    installerPackage = preparedSource?.Package ?? await _gogInstallService.ResolveInstallerPackageAsync(
                        entry.ProductId,
                        platform.Value,
                        ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Debug.WriteLine($"[GOG] Failed to resolve DLC installer '{entry.ProductId}': {ex.Message}");
                    var failureMessage = string.Format(
                        CultureInfo.CurrentCulture,
                        T("Gog.Dlc.ResolveFailedFormat", "The installer for '{0}' could not be loaded: {1}"),
                        entry.Title,
                        BuildShortErrorDetail(ex));
                    failureMessages.Add(failureMessage);
                    AppendProcessLog(progressLogVm, failureMessage);
                    continue;
                }

                if (installerPackage == null)
                {
                    var failureMessage = string.Format(
                        CultureInfo.CurrentCulture,
                        T("Gog.Dlc.NoInstallerForPlatformFormat", "No installer for the installed platform is currently available for '{0}'."),
                        entry.Title);
                    failureMessages.Add(failureMessage);
                    AppendProcessLog(progressLogVm, failureMessage);
                    continue;
                }

                var installed = item.GogDlcInstallations?.LastOrDefault(state =>
                    state.ProductId == entry.ProductId && state.Platform == GogInstallerArchive.GetPlatformName(platform.Value));
                var isUpdate = installed is { Incomplete: false };
                // A clean base-game install resets live DLC states before reapplying them.
                var previous = isUpdate ? installed : previousInstallations?.LastOrDefault(state =>
                    state is { Incomplete: false } && state.ProductId == entry.ProductId &&
                    state.Platform == GogInstallerArchive.GetPlatformName(platform.Value));
                var previousArchiveRevision = InstalledGogArchiveRevision(previous?.InstalledVersion,
                    previous?.InstalledProviderSignature);
                var currentInstaller = new GogDlcInstallerMetadata(platform.Value, installerPackage.Version,
                    entry.CurrentInstallerMetadata?.Signature ?? string.Empty)
                {
                    ProviderSignature = GogInstallerFingerprint.HasProviderIdentity(installerPackage)
                        ? GogInstallerFingerprint.BuildSignature(installerPackage) : null
                };
                if (!reapplyInstalled && isUpdate &&
                    GogDlcUpdateComparer.Evaluate(installed!, currentInstaller) != GogDlcUpdateState.UpdateAvailable)
                {
                    installedProductIds.Add(entry.ProductId);
                    continue;
                }

                AppendProcessLog(progressLogVm,
                    $"[DLC {index + 1}/{entries.Count}] {(isUpdate ? "Update" : "Install")} {entry.Title} ({entry.ProductId})");
                var platformFolder = platform == GogInstallPlatform.Windows ? "windows" : "linux";
                var stagingRoot = Path.Combine(
                    installPath,
                    ".retromind-gog-installers",
                    "dlc",
                    entry.ProductId,
                    platformFolder,
                    GogInstallerArchive.GetRevision(installerPackage));

                if (ownsProgressLog && await OfferGogArchiveRetryAsync(owner, installerPackage, stagingRoot,
                        installPath, baseGameId, item.Title, downloadSettings, ct) is { } archiveMessage)
                {
                    AppendProcessLog(progressLogVm, archiveMessage);
                    return BuildResult(archiveMessage, incompleteProductIds);
                }

                if ((preparedSource == null || localPlan?.Base.State == GogInstallComponentState.Applied) &&
                    !await ConfirmGogInstallSpaceAsync(
                        owner,
                        installerPackage,
                        preparedSource?.Files.StagingDirectory ?? stagingRoot,
                        installPath,
                        useTemporaryLinuxDestination: false))
                {
                    var failureMessage = string.Format(
                        CultureInfo.CurrentCulture,
                        T("Gog.Dlc.SpaceCheckDeclinedFormat", "Installation of '{0}' was skipped because the storage check was declined."),
                        entry.Title);
                    failureMessages.Add(failureMessage);
                    AppendProcessLog(progressLogVm, failureMessage);
                    if (component != null)
                    {
                        checkpointComponent?.Invoke(entry.ProductId, GogInstallComponentState.Failed, problem: GogInstallProblem.Storage);
                        return BuildResult(failureMessage, incompleteProductIds);
                    }
                    continue;
                }

                var dlcAuthorization = preparedDlcs?.Authorize(installerPackage, baseGameId, downloadSettings, archiveAuthorization)
                    ?? archiveAuthorization;
                var operationToken = Guid.NewGuid().ToString("N");
                var previousBinding = installed == null ? null : CaptureDlcBinding(installed);
                var workflowResult = await _gogInstallerWorkflowService.RunAsync(
                    new GogInstallerWorkflowRequest(
                        item,
                        baseGameId,
                        installPath,
                        platform.Value,
                        installerPackage,
                        stagingRoot,
                        windowsInstallerPreference,
                        CreateDesktopShortcut: false,
                        CreateStartMenuShortcuts: false,
                        CleanInstall: false,
                        UseTemporaryLinuxDestination: false,
                        RequireLinuxPayloadChange: platform == GogInstallPlatform.Linux,
                        DownloadSettings: downloadSettings,
                        ResolvedPrefix: windowsPrefix,
                        IsInstallDirectoryReferenced: isInstallDirectoryReferenced,
                        ConfirmedDirectory: target,
                        InstalledArchiveRevision: previousArchiveRevision,
                        ArchiveInstallAuthorization: dlcAuthorization, QueuedJob: queueJob,
                        PreparedPayloadRevision: component?.Payload, QueuedRecoveryAttempt: component?.Staging?.Attempt ?? 0),
                    line => AppendProcessLog(progressLogVm, line),
                    ct, component == null ? null : () =>
                    {
                        if (checkpointComponent?.Invoke(entry.ProductId, GogInstallComponentState.Started,
                                attempt: new(operationToken!, CaptureGogTarget(target), previousBinding)) != true)
                            throw new IOException(OperationSavePendingMessage());
                    }, preparedSource, checkpointStaging: (use, pending) => ReserveDirectStaging(use, item, baseGameId,
                        installPath, GogInstallerArchive.GetRevision(installerPackage), operationToken, downloadSettings, true, pending));
                if (!workflowResult.Success && workflowResult.FailureStage != GogInstallerWorkflowFailureStage.Cancelled && component != null)
                    checkpointComponent?.Invoke(entry.ProductId, GogInstallComponentState.Failed, problem:
                        workflowResult.FailureStage == GogInstallerWorkflowFailureStage.Storage ? GogInstallProblem.Storage :
                        workflowResult.FailureStage == GogInstallerWorkflowFailureStage.PayloadUnavailable ? GogInstallProblem.Source :
                        GogInstallProblem.Installer);
                if (!workflowResult.Success && workflowResult.PayloadMayBeIncomplete)
                {
                    incompleteProductIds.Add(entry.ProductId);
                    var incomplete = UpdateInstalledGogDlcState(item, entry, platform.Value, installerPackage, incomplete: true);
                    if (!await SaveDlcStateAsync(item, incomplete, target, null))
                        return BuildSavePendingResult();
                }
                if (workflowResult.FailureStage == GogInstallerWorkflowFailureStage.Cancelled)
                    throw new OperationCanceledException(ct);

                if (!workflowResult.Success)
                {
                    var failureMessage = workflowResult.FailureStage switch
                    {
                        GogInstallerWorkflowFailureStage.Storage => string.Format(
                            CultureInfo.CurrentCulture,
                            T("Gog.Dlc.SpaceCheckStoppedFormat", "Installation of '{0}' stopped because there is not enough free space: {1}"),
                            entry.Title,
                            BuildShortErrorDetail(workflowResult.ErrorMessage)),
                        GogInstallerWorkflowFailureStage.Download => string.Format(
                            CultureInfo.CurrentCulture,
                            T("Gog.Dlc.DownloadFailedFormat", "The installer for '{0}' could not be downloaded: {1}"),
                            entry.Title,
                            BuildShortErrorDetail(workflowResult.ErrorMessage)),
                        _ => string.Format(
                            CultureInfo.CurrentCulture,
                            T("Gog.Dlc.RunFailedFormat", "The installer for '{0}' failed: {1}"),
                            entry.Title,
                            workflowResult.ErrorMessage ?? T("Gog.Install.RunFailed", "Installer execution failed."))
                    };
                    failureMessages.Add(failureMessage);
                    AppendProcessLog(progressLogVm, failureMessage);
                    if (component != null)
                    {
                        return BuildResult(failureMessage, incompleteProductIds);
                    }
                    continue;
                }

                var downloadedPackage = workflowResult.DownloadedPackage!;

                var applied = UpdateInstalledGogDlcState(item, entry, platform.Value, installerPackage);
                installedProductIds.Add(entry.ProductId);
                if (isUpdate)
                    updatedCount++;
                else
                    installedCount++;
                var directTransferred = false;
                Action? release = workflowResult is { ArchivePending: false, StagingUse: { } staged }
                    ? () => { if (!directTransferred) AppendProcessLog(progressLogVm, FormatStagingCleanup(staged.Release())); }
                    : null;
                if (component != null || workflowResult.ArchiveCompletion != null || workflowResult.StagingUse != null)
                    applied.InstallationReceipt = operationToken;
                if ((component != null || workflowResult.StagingUse != null) && applied.InstalledProviderSignature == null)
                    applied.InstalledLocalRevision = component?.Revision ?? GogInstallerArchive.GetRevision(installerPackage);
                var completion = StoreInstallationReceipt.ReadDlc(item, applied);
                if (component != null && (completion?.Receipt == null ||
                    checkpointComponent?.Invoke(entry.ProductId, GogInstallComponentState.AppliedPendingSave, completion.Receipt,
                        workflowResult.QueuedStagingRelease) != true))
                    return BuildSavePendingResult();
                if (!TransferDirectStaging(workflowResult.StagingUse, item, baseGameId,
                    target.Path, completion?.Receipt, downloadSettings, true, workflowResult.ArchivePending, out directTransferred))
                    return BuildSavePendingResult();
                if (workflowResult.ArchiveCompletion is { } archiveCompletion && completion?.CanMatchUpdateRevision == true)
                {
                    StageArchiveInstallation(archiveCompletion, completion, isDlc: true);
                }
                if (!await SaveDlcStateAsync(item, applied, target, release))
                {
                    if (component != null)
                        return BuildResult(OperationSavePendingMessage(), incompleteProductIds);
                    return BuildSavePendingResult();
                }
                if (component != null && checkpointComponent?.Invoke(entry.ProductId, GogInstallComponentState.Applied,
                        completion!.Receipt, workflowResult.QueuedStagingRelease) != true)
                    return BuildSavePendingResult();

                if (workflowResult.ArchivePending)
                    AppendProcessLog(progressLogVm, FormatStagingCleanup(
                        new(downloadedPackage.StagingDirectory, GogStagingCleanupStatus.Retained)));
                else if (directTransferred)
                    AppendProcessLog(progressLogVm, FormatStagingCleanup(
                        new(downloadedPackage.StagingDirectory, GogStagingCleanupStatus.Deferred)));

                AppendProcessLog(
                    progressLogVm,
                    string.Format(
                        CultureInfo.CurrentCulture,
                        isUpdate
                            ? T("Gog.Dlc.UpdatedFormat", "Updated: {0}")
                            : T("Gog.Dlc.InstalledFormat", "Installed: {0}"),
                        entry.Title));
            }
        }
        catch (OperationCanceledException)
        {
            progressLogVm.MarkCancelled(T("Gog.Install.Cancelled", "Installation cancelled by user."));
            wasCancelled = true;
        }
        finally
        {
            if (ownsProgressLog)
            {
                progressLogVm.MarkFinished();
                UiThreadHelper.Post(() => progressLogVm.IsRunning = false);
            }
        }

        if (wasCancelled)
            return BuildResult(T("Gog.Install.Cancelled", "Installation cancelled by user."), incompleteProductIds);

        if (failureMessages.Count > 0)
        {
            var partialMessage = string.Format(
                CultureInfo.CurrentCulture,
                T(
                    "Gog.Dlc.PartialSuccessFormat",
                    "{0:N0} DLC(s) completed; {1:N0} failed. See the installation log for details."),
                installedCount + updatedCount,
                failureMessages.Count);
            AppendProcessLog(progressLogVm, partialMessage);
            return BuildResult(partialMessage, incompleteProductIds);
        }

        var successMessage = installedCount > 0 && updatedCount > 0
            ? string.Format(
                CultureInfo.CurrentCulture,
                T("Gog.Dlc.MixedSuccessFormat", "Successfully installed {0:N0} and updated {1:N0} DLC(s)."),
                installedCount,
                updatedCount)
            : updatedCount > 0
                ? string.Format(
                    CultureInfo.CurrentCulture,
                    T("Gog.Dlc.UpdateSuccessFormat", "Successfully updated {0:N0} DLC(s)."),
                    updatedCount)
                : string.Format(
                    CultureInfo.CurrentCulture,
                    T("Gog.Dlc.InstallSuccessFormat", "Successfully installed {0:N0} DLC(s)."),
                    installedCount);
        AppendProcessLog(progressLogVm, successMessage);
        return BuildResult(successMessage, incompleteProductIds);

        GogDlcInstallBatchResult BuildResult(string message, IReadOnlySet<string>? incomplete = null) =>
            new(installedProductIds, message, incomplete)
            {
                InstalledStates = item.GogDlcInstallations?.Where(state => installedProductIds.Contains(state.ProductId) ||
                                                                         incomplete?.Contains(state.ProductId) == true)
                    .GroupBy(state => state.ProductId, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal)
            };

        GogDlcInstallBatchResult BuildSavePendingResult()
        {
            var message = OperationSavePendingMessage();
            AppendProcessLog(progressLogVm, message);
            return BuildResult(message, incompleteProductIds);
        }
    }

    internal void ConnectDlcSaveStatus(GogDlcDialogViewModel dialog, MediaItem item) =>
        dialog.ConnectSaveStatus(Workspace.StorePersistence, item, Workspace.SaveStoreMetadata);

    private async Task<bool> SaveDlcStateAsync(MediaItem item, GogDlcInstallationState dlc,
        StoreDirectoryDeletionHelper.DirectoryIdentity target, Action? release)
    {
        Workspace.MarkLibraryDirty();
        Workspace.StorePersistence.TrackDlc(item, dlc, Workspace.GetLibraryVersion?.Invoke() ?? 0, target, release);
        await Workspace.SaveStoreMetadata();
        return !Workspace.StorePersistence.IsDlcSavePending(item);
    }

    private async Task ReapplyInstalledGogDlcsAsync(
        MediaItem item,
        IReadOnlyList<GogDlcInstallationState> previouslyInstalledDlcs,
        Window owner,
        ProcessLogViewModel progressLogVm,
        DownloadSettings downloadSettings,
        PrefixResolution? windowsPrefix,
        Func<string, Task<bool>> isInstallDirectoryReferenced,
        GogArchiveInstallAuthorization? archiveAuthorization,
        GogPreparedDlcApprovals? preparedDlcs)
    {
        var gameId = GogMediaItemStateHelper.TryGetGameId(item);
        var platform = GetPreferredInstalledGogPlatform(item);
        if (string.IsNullOrWhiteSpace(gameId) || !platform.HasValue)
        {
            SetGogDlcUpdateAvailability(item, true);
            AppendProcessLog(
                progressLogVm,
                T(
                    "Gog.Dlc.ReapplyMissingInstallState",
                    "[DLC] The main game installation completed, but its installed DLCs could not be reapplied because the installation state is incomplete."));
            return;
        }

        AppendProcessLog(
            progressLogVm,
            string.Format(
                CultureInfo.CurrentCulture,
                T(
                    "Gog.Dlc.ReapplyPreparingFormat",
                    "[DLC] Preparing to reapply {0:N0} installed DLC(s)..."),
                previouslyInstalledDlcs.Count));

        IReadOnlyList<GogDlcCatalogItem> catalog;
        try
        {
            catalog = await _gogInstallService.GetOwnedDlcCatalogAsync(gameId, progressLogVm.Token);
        }
        catch (OperationCanceledException)
        {
            SetGogDlcUpdateAvailability(item, true);
            AppendProcessLog(
                progressLogVm,
                T("Gog.Dlc.ReapplyCancelled", "[DLC] Automatic DLC reinstallation was cancelled."));
            return;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] Failed to prepare automatic DLC updates for '{item.Title}': {ex.Message}");
            SetGogDlcUpdateAvailability(item, true);
            AppendProcessLog(
                progressLogVm,
                string.Format(
                    CultureInfo.CurrentCulture,
                    T(
                        "Gog.Dlc.ReapplyCatalogFailedFormat",
                        "[DLC] The main game installation completed, but the installed DLCs could not be prepared for reinstallation: {0}"),
                    BuildShortErrorDetail(ex)));
            return;
        }

        var plan = GogDlcUpdateComparer.CreateReapplyPlan(
            previouslyInstalledDlcs,
            catalog,
            platform.Value);
        foreach (var unavailable in plan.Unavailable)
        {
            AppendProcessLog(
                progressLogVm,
                string.Format(
                    CultureInfo.CurrentCulture,
                    T(
                        "Gog.Dlc.ReapplyUnavailableFormat",
                        "[DLC] No current installer is available for installed DLC '{0}'."),
                    string.IsNullOrWhiteSpace(unavailable.Title) ? unavailable.ProductId : unavailable.Title));
        }

        var linuxText = T("Gog.Install.PlatformLinux", "Linux");
        var windowsText = T("Gog.Install.PlatformWindows", "Windows");
        var noInstallerText = T("Gog.Dlc.NoSeparateInstaller", "Currently no Linux/Windows offline installer");
        var upToDateText = T("Gog.Dlc.UpToDate", "Up to date");
        var updateAvailableText = T("Gog.Dlc.UpdateAvailable", "Update available");
        var updateUnknownText = T("Gog.Dlc.UpdateUnknown", "Installed · update status unknown");
        var entries = plan.Targets
            .Select(target => new GogDlcCatalogEntry(
                target.CatalogItem,
                linuxText,
                windowsText,
                noInstallerText,
                upToDateText,
                updateAvailableText,
                updateUnknownText,
                platform.Value,
                isInstalled: true,
                installedState: target.Installed))
            .ToArray();

        var result = entries.Length > 0
            ? await InstallGogDlcsAsync(
                item,
                entries,
                owner,
                progressLogVm.Token,
                downloadSettings,
                existingProgressLog: progressLogVm,
                windowsPrefix: windowsPrefix,
                reapplyInstalled: true,
                isInstallDirectoryReferenced: isInstallDirectoryReferenced,
                previousInstallations: previouslyInstalledDlcs,
                reapplyAuthorization: archiveAuthorization,
                preparedDlcs: preparedDlcs)
            : new GogDlcInstallBatchResult(new HashSet<string>(), string.Empty);

        var updatedCount = plan.Targets.Count(target =>
            result.InstalledProductIds.Contains(target.CatalogItem.ProductId));
        var allDlcsUpdated = updatedCount == plan.Targets.Count && plan.Unavailable.Count == 0;
        SetGogDlcUpdateAvailability(item, !allDlcsUpdated);
        if (!await Workspace.SaveStoreMetadata() || Workspace.StorePersistence.IsDlcSavePending(item))
        {
            AppendProcessLog(progressLogVm, OperationSavePendingMessage());
            return;
        }

        AppendProcessLog(
            progressLogVm,
            allDlcsUpdated
                ? string.Format(
                    CultureInfo.CurrentCulture,
                    T(
                        "Gog.Dlc.ReapplySuccessFormat",
                        "[DLC] All {0:N0} installed DLC(s) were updated successfully."),
                    updatedCount)
                : string.Format(
                    CultureInfo.CurrentCulture,
                    T(
                        "Gog.Dlc.ReapplyPartialFormat",
                        "[DLC] {0:N0} of {1:N0} installed DLC(s) were updated. The GOG update indicator remains active."),
                    updatedCount,
                    plan.Targets.Count + plan.Unavailable.Count));
    }

    private static bool TryResolveInstalledGogPath(MediaItem item, out string installPath)
    {
        installPath = string.Empty;
        return item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreInstallPath, out var storedPath) &&
               GogInstallPathHelper.TryResolveStoredPath(storedPath, out installPath) &&
               Directory.Exists(installPath);
    }

    private static GogDlcInstallationState UpdateInstalledGogDlcState(
        MediaItem item,
        GogDlcCatalogEntry entry,
        GogInstallPlatform platform,
        GogInstallerPackage package,
        bool incomplete = false)
    {
        var states = item.GogDlcInstallations?
            .Where(state => !string.Equals(state.ProductId, entry.ProductId, StringComparison.Ordinal))
            .ToList() ?? new List<GogDlcInstallationState>();

        var installed = new GogDlcInstallationState
        {
            ProductId = entry.ProductId,
            Title = entry.Title,
            Platform = platform == GogInstallPlatform.Windows ? "windows" : "linux",
            Incomplete = incomplete,
            InstalledVersion = incomplete ? null : GogInstallerFingerprint.NormalizeVersion(package.Version),
            InstalledInstallerSignature = incomplete ? null :
                !string.IsNullOrWhiteSpace(entry.CurrentInstallerMetadata?.Signature)
                    ? entry.CurrentInstallerMetadata.Signature : null,
            InstalledProviderSignature = !incomplete && GogInstallerFingerprint.HasProviderIdentity(package)
                ? GogInstallerFingerprint.BuildSignature(package) : null
        };
        states.Add(installed);
        item.GogDlcInstallations = states;
        return installed;
    }

    private static GogDlcInstallBatchResult CreateGogDlcInstallError(string message) =>
        new(new HashSet<string>(), message);
}
