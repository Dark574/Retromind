using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Epic;
using Retromind.Services.Stores.Epic.Legendary;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopEpicWorkflow
{
    internal bool CanUninstallEpicMedia(MediaItem? item) =>
        !IsLaunchInProgress && !IsAdditionalInstallerReserved(item) && EpicMediaItemStateHelper.CanUninstall(item);

    internal async Task UninstallEpicMediaAsync(MediaItem? item)
    {
        if (item == null || CurrentWindow is not { } owner)
            return;

        _ = await RunEpicUninstallAsync(item, owner);
    }

    internal async Task<bool> RunEpicUninstallAsync(MediaItem item, Window owner)
    {
        if (!CanUninstallEpicMedia(item))
            return false;

        using var operation = TryBeginStoreOperation();
        if (operation == null)
            return false;

        StoreDirectoryDeletionHelper.DirectoryIdentity target;
        try
        {
            target = await CaptureUninstallTargetAsync(item);
            if (await IsInstallDirectoryUsedByAnotherItemAsync(target.Path, item))
            {
                await ShowInfoDialog(owner, string.Format(T("Epic.Uninstall.SharedInstallDirectoryFormat",
                    "The game folder is also used by another library item and will not be deleted:\n{0}"), target.Path));
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await ShowInfoDialog(owner, BuildShortErrorDetail(ex));
            return false;
        }

        var confirmMessage = string.Format(CultureInfo.CurrentCulture, T("Epic.Uninstall.ConfirmManagedPrefixFormat",
            "Uninstall \"{0}\"?\n\nLegendary will remove the managed game files and registration. The Wine/Proton prefix will only be deleted if Retromind owns it and it is not shared.\n\nThis action cannot be undone."),
            item.Title);
        if (!await ShowConfirmDialog(owner, confirmMessage))
            return false;

        var progressTitle = string.Format(
            CultureInfo.CurrentCulture,
            T("Epic.Uninstall.ProgressTitleFormat", "Uninstall Epic game - {0}"),
            string.IsNullOrWhiteSpace(item.Title) ? "Epic Games" : item.Title);
        var progressVm = new ProcessLogViewModel(progressTitle, newestFirst: true);
        var progressView = new ProcessLogView { DataContext = progressVm };
        await UiThreadHelper.InvokeAsync(() => progressView.Show(owner));
        progressVm.EnableCancel();

        var nonemptyDirectoryReported = 0;
        try
        {
            AppendProcessLog(
                progressVm,
                T(
                    "Epic.Uninstall.Starting",
                    "Uninstalling the Epic Games title and removing its Legendary registration..."));
            var (result, stateSaved) = await UninstallEpicAndPersistAsync(
                _epicInstallService, item, deletePrefix: true,
                PersistEpicUninstallStateAsync,
                line =>
                {
                    if (IsLegendaryNonemptyDirectoryMessage(line))
                        Interlocked.Exchange(ref nonemptyDirectoryReported, 1);
                    AppendProcessLog(progressVm, line);
                },
                progressVm.Token,
                path => IsPrefixUsedByAnotherItemAsync(path, item),
                path => CheckConfirmedUninstallTargetAsync(target, item, path));

            if (result.PrefixPreserved && !string.IsNullOrWhiteSpace(item.PrefixPath))
                AppendProcessLog(progressVm, PreservedPrefixMessage(item.PrefixPath));

            if (!stateSaved)
            {
                AppendProcessLog(progressVm, T("Epic.Uninstall.StateSaveFailed",
                    "The game was uninstalled, but its updated library state could not be saved. The changes remain pending."));
                return false;
            }

            if (!result.BackendComplete)
            {
                AppendProcessLog(progressVm, FormatEpicUninstallAttention(result, target.Path));
                return false;
            }

            var directoryNotice = GetEpicUninstallDirectoryCleanupNotice(
                result, Volatile.Read(ref nonemptyDirectoryReported) != 0);
            if (directoryNotice != null)
                AppendProcessLog(progressVm, directoryNotice);

            AppendProcessLog(
                progressVm,
                result.CleanupCancelled
                    ? T("Epic.Uninstall.CleanupCancelled", "The game was uninstalled. Follow-up cleanup was cancelled; remaining paths were preserved.")
                    : result.CleanupFailed
                    ? T("Epic.Uninstall.CleanupFailed", "The game was uninstalled, but follow-up cleanup did not complete. Remaining paths were preserved.")
                    : result.PrefixPreserved
                    ? T(
                        "Epic.Uninstall.SuccessPrefixPreserved",
                        "Game uninstalled successfully. The Wine/Proton prefix was preserved.")
                    : T("Epic.Uninstall.Success", "Game uninstalled successfully."));
            if (!string.IsNullOrWhiteSpace(result.PreservedInstallDirectory))
            {
                AppendProcessLog(
                    progressVm,
                    string.Format(
                        CultureInfo.CurrentCulture,
                        result.CleanupCancelled || result.CleanupFailed
                            ? T("Epic.Uninstall.RemainingFilesPreservedFormat",
                                "The game folder still contains files or could not be removed safely. It was preserved in:\n{0}")
                            : T("Epic.Uninstall.VerifiedUserFilesPreservedFormat",
                                "The managed game files are absent. Other files in the folder were kept:\n{0}"),
                        result.PreservedInstallDirectory));
            }
            return !result.CleanupFailed && !result.CleanupCancelled;
        }
        catch (OperationCanceledException)
        {
            progressVm.MarkCancelled(
                T("Epic.Uninstall.Cancelled", "Uninstallation cancelled."));
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Epic] Uninstall failed: {ex.Message}");
            AppendProcessLog(
                progressVm,
                string.Format(
                    CultureInfo.CurrentCulture,
                    T("Epic.Uninstall.FailedFormat", "Uninstallation failed: {0}"),
                    ex is EpicUninstallBlockedException ? ex.Message : BuildShortErrorDetail(ex)));
            return false;
        }
        finally
        {
            progressVm.MarkFinished();
            UiThreadHelper.Post(() => progressVm.IsRunning = false);
        }
    }

    internal static bool IsLegendaryNonemptyDirectoryMessage(string line) =>
        line.Contains("[LFS Utils] ERROR: Removing game directory failed", StringComparison.OrdinalIgnoreCase) &&
        line.Contains("Directory not empty", StringComparison.OrdinalIgnoreCase);

    internal static string? GetEpicUninstallDirectoryCleanupNotice(
        EpicUninstallResult result, bool nonemptyDirectoryReported)
    {
        // Explain this backend message only after the actual final outcome is known. Keep raw CLI output
        // and the existing warnings for retained files, failed cleanup, cancellation and failed persistence.
        if (!nonemptyDirectoryReported || !result.BackendComplete || result.CleanupFailed || result.CleanupCancelled ||
            result.PreservedInstallDirectory != null)
            return null;

        return T("Epic.Uninstall.DirectoryCleanupCompleted",
            "Legendary initially could not remove the nonempty game folder. After follow-up cleanup, Retromind has confirmed that the folder is now completely removed.");
    }

    // Persist a confirmed deregistration independently of the file outcome and the cleanup token.
    internal static async Task<(EpicUninstallResult Result, bool StateSaved)> UninstallEpicAndPersistAsync(
        EpicInstallService service, MediaItem item, bool deletePrefix, Func<Task<bool>> persistState,
        Action<string>? outputReceived = null, CancellationToken ct = default,
        Func<string, Task<bool>>? preserveReferencedPrefix = null,
        Func<string, Task<bool>>? preserveReferencedInstall = null)
    {
        var result = await service.UninstallAsync(item, deletePrefix, outputReceived, ct,
            preserveReferencedPrefix, preserveReferencedInstall);
        var saved = result.Registration != LegendaryRegistrationState.Removed || await persistState();
        return (result, saved);
    }

    internal static string FormatEpicUninstallAttention(EpicUninstallResult result, string path)
    {
        var lines = new List<string>
        {
            result.Registration switch
            {
                LegendaryRegistrationState.Removed => T("Epic.Uninstall.RegistrationRemoved",
                    "Legendary removed the installation registration."),
                LegendaryRegistrationState.StillRegistered => T("Epic.Uninstall.RegistrationRetained",
                    "The installation is still registered in Legendary."),
                _ => T("Epic.Uninstall.RegistrationUnknown",
                    "Retromind could not verify the current Legendary registration.")
            }
        };
        if (result.RemovedDlcCount > 0)
            lines.Add(string.Format(CultureInfo.CurrentCulture, T("Epic.Uninstall.DlcRegistrationsRemovedFormat",
                "Confirmed DLC registrations removed: {0}."), result.RemovedDlcCount));
        if (result.BackendCancelled)
            lines.Add(result.InterruptedDuringCommand
                ? T("Epic.Uninstall.CancelledDuringCommand", "Removal was interrupted during a Legendary command.")
                : T("Epic.Uninstall.CancelledAfterCommand", "Removal was interrupted after a Legendary command returned."));
        if (result.BackendFailed)
            lines.Add(T("Epic.Uninstall.BackendReportedFailure", "Legendary reported a file removal or process error."));
        if (result.BlockReason != null)
            lines.Add(result.BlockReason);
        lines.Add(result.Files switch
        {
            EpicUninstallFiles.Remaining => T("Epic.Uninstall.ManagedFilesRemain",
                "Some managed files remain. Review the game folder manually."),
            EpicUninstallFiles.Removed => T("Epic.Uninstall.AttemptedFilesAbsent",
                "The managed files checked so far are absent. Review the game folder before further cleanup."),
            _ => T("Epic.Uninstall.FilesUnknown",
                "Retromind could not confirm complete file removal. Review the game folder manually.")
        });
        lines.Add(string.Format(CultureInfo.CurrentCulture, T("Epic.Uninstall.FolderFormat",
            "Game folder: {0}"), path));
        return string.Join(Environment.NewLine, lines);
    }

    private async Task<bool> PersistEpicUninstallStateAsync()
    {
        Workspace.MarkLibraryDirty();
        var saved = await SaveData();
        NotifyPlayAvailabilityChanged();
        return saved;
    }
}
