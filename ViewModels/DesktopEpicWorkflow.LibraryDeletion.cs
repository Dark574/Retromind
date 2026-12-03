using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Epic;

namespace Retromind.ViewModels;

internal sealed partial class DesktopEpicWorkflow
{
    internal async Task<(bool CanDelete, string? PreservedDirectory)> PrepareLibraryItemDeletionAsync(
        MediaItem item, Window owner)
    {
        using var operation = TryBeginStoreOperation();
        if (operation == null)
            return (false, null);

        string? preservedEpicInstallDirectory;
        try
        {
            var target = await CaptureUninstallTargetAsync(item);
            if (await IsInstallDirectoryUsedByAnotherItemAsync(target.Path, item))
            {
                await ShowInfoDialog(owner, string.Format(CultureInfo.CurrentCulture,
                    T("Epic.Uninstall.SharedInstallDirectoryFormat",
                        "The game folder is also used by another library item and will not be deleted:\n{0}"), target.Path));
                return (false, null);
            }

            var message = string.Format(CultureInfo.CurrentCulture, T("Epic.Delete.ManagedPrefixOwnershipFormat",
                "Delete \"{0}\" from the library?\n\nLegendary will remove the managed game files and registration. If the Wine/Proton prefix must be kept, the library entry will remain with its path.\n\nThis action cannot be undone."),
                item.Title);
            if (!await ShowConfirmDialog(owner, message))
                return (false, null);

            EpicUninstallResult uninstallResult;
            bool stateSaved;
            using (BeginBusyCursor(owner))
            {
                await Task.Yield();
                (uninstallResult, stateSaved) = await UninstallEpicAndPersistAsync(
                    _epicInstallService, item,
                    deletePrefix: true, PersistEpicUninstallStateAsync,
                    preserveReferencedPrefix: path => IsPrefixUsedByAnotherItemAsync(path, item),
                    preserveReferencedInstall: path => CheckConfirmedUninstallTargetAsync(target, item, path));
                preservedEpicInstallDirectory = uninstallResult.PreservedInstallDirectory;
            }
            if (!uninstallResult.BackendComplete)
            {
                var details = FormatEpicUninstallAttention(uninstallResult, target.Path);
                if (uninstallResult.PrefixPreserved && item.PrefixPath is { Length: > 0 } keptPrefix)
                    details += Environment.NewLine + PreservedPrefixMessage(keptPrefix);
                await ShowInfoDialog(owner, details);
                return (false, null);
            }

            if (uninstallResult.PrefixPreserved && item.PrefixPath is { Length: > 0 } prefix)
            {
                await ShowInfoDialog(owner, PreservedPrefixMessage(prefix));
                await ShowPreservedInstallDirectoryAsync(owner, preservedEpicInstallDirectory);
                return (false, null);
            }
            // SaveData already owns persistence-error notification and keeps the model dirty.
            if (!stateSaved)
                return (false, null);
            if (uninstallResult.CleanupFailed || uninstallResult.CleanupCancelled)
            {
                await ShowInfoDialog(owner, T("Epic.Delete.CleanupIncomplete",
                    "The game was uninstalled. The library item was kept because follow-up cleanup did not complete. Its remaining game-folder and prefix paths are retained for manual cleanup."));
                return (false, null);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Epic] Delete-time uninstall failed: {ex.Message}");
            await ShowInfoDialog(
                owner,
                string.Format(
                    CultureInfo.CurrentCulture,
                    T(
                        "Epic.Delete.UninstallFailedFormat",
                        "The Epic Games installation could not be removed, so the library item was kept:\n\n{0}"),
                    ex is EpicUninstallBlockedException ? ex.Message : BuildShortErrorDetail(ex)));
            return (false, null);
        }
        return (true, preservedEpicInstallDirectory);
    }

    internal async Task ShowPreservedInstallDirectoryAsync(Window owner, string? preservedEpicInstallDirectory)
    {
        if (!string.IsNullOrWhiteSpace(preservedEpicInstallDirectory))
        {
            await ShowInfoDialog(
                owner,
                string.Format(
                    CultureInfo.CurrentCulture,
                    T(
                        "Epic.Uninstall.RemainingFilesPreservedFormat",
                        "The game folder still contains files or could not be removed safely. It was preserved in:\n{0}"),
                    preservedEpicInstallDirectory));
        }
    }
}
