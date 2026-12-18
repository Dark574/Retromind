using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

internal sealed partial class DesktopGogWorkflow
{
    internal Task<bool> IsArchiveInstallTargetSharedAsync(string path, MediaItem item) =>
        IsInstallDirectoryUsedByAnotherItemAsync(path, item);

    internal bool CanReinstallGogMedia(MediaItem? item)
    {
        if (IsLaunchInProgress || item == null || IsAdditionalInstallerReserved(item))
            return false;

        return GogMediaItemStateHelper.IsInstalled(item) &&
               GogMediaItemStateHelper.IsRetromindManagedInstallation(item);
    }

    internal bool CanUpdateGogMedia(MediaItem? item)
    {
        if (IsLaunchInProgress || item == null || IsAdditionalInstallerReserved(item))
            return false;

        return ShouldOfferGogUpdateForItem(item);
    }

    internal bool CanUninstallGogMedia(MediaItem? item)
    {
        if (IsLaunchInProgress || item == null || IsAdditionalInstallerReserved(item))
            return false;

        return GogMediaItemStateHelper.CanUninstall(item);
    }

    internal async Task ReinstallGogMediaAsync(MediaItem? item)
    {
        if (!CanReinstallGogMedia(item) || item == null)
            return;

        if (IsLaunchInProgress)
            return;

        IsLaunchInProgress = true;
        try
        {
            await InstallGogItemAsync(item, operation: GogInstallOperation.Reinstall);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Error] ReinstallGogMedia failed: {ex.Message}");
        }
        finally
        {
            IsLaunchInProgress = false;
        }
    }

    internal async Task UpdateGogMediaAsync(MediaItem? item)
    {
        if (!CanUpdateGogMedia(item) || item == null)
            return;

        if (IsLaunchInProgress)
            return;

        IsLaunchInProgress = true;
        try
        {
            await InstallGogItemAsync(item, operation: GogInstallOperation.Update);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Error] UpdateGogMedia failed: {ex.Message}");
        }
        finally
        {
            IsLaunchInProgress = false;
        }
    }

    internal async Task<bool> RunGogInstallFromEditorAsync(
        MediaItem item,
        Window owner,
        bool requireAvailableUpdate)
    {
        if (IsLaunchInProgress || IsAdditionalInstallerReserved(item) ||
            GogMediaItemStateHelper.TryGetGameId(item) == null ||
            (requireAvailableUpdate && !GogMediaItemStateHelper.HasUpdateAvailable(item)))
        {
            return false;
        }

        IsLaunchInProgress = true;
        try
        {
            var operation = requireAvailableUpdate
                ? GogInstallOperation.Update
                : GogMediaItemStateHelper.IsInstalled(item)
                    ? GogInstallOperation.Reinstall
                    : GogInstallOperation.Install;
            var result = await InstallGogItemAsync(item, owner, operation);
            return result.IsPhysicallyApplied;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Error] GOG install from media editor failed: {ex.Message}");
            return false;
        }
        finally
        {
            IsLaunchInProgress = false;
        }
    }

    internal async Task UninstallGogMediaAsync(MediaItem? item)
    {
        if (item == null || CurrentWindow is not { } owner)
            return;

        _ = await RunGogUninstallAsync(item, owner);
    }

    internal async Task<bool> RunGogUninstallAsync(MediaItem item, Window owner)
    {
        if (!CanUninstallGogMedia(item))
            return false;

        using var operation = TryBeginStoreOperation();
        if (operation == null)
            return false;

        try
        {
            var target = await CaptureUninstallTargetAsync(item);
            if (await IsInstallDirectoryUsedByAnotherItemAsync(target.Path, item))
            {
                await ShowInfoDialog(owner, string.Format(T("Gog.Uninstall.SharedInstallDirectoryFormat",
                    "The game folder is also used by another library item and will not be deleted:\n{0}"), target.Path));
                return false;
            }

            var message = string.Format(T("Gog.Uninstall.ConfirmManagedPrefixFormat",
                "Uninstall \"{0}\"?\n\nThe game folder and its contents will be deleted. A Wine/Proton prefix will only be deleted if Retromind owns it and it is not shared.\n\nThis action cannot be undone."),
                item.Title);
            if (!await ShowConfirmDialog(owner, message))
                return false;

            var result = await _gogInstallService.UninstallGogGameAsync(item,
                preserveReferencedPath: (path, separatePrefix) => separatePrefix
                    ? IsPrefixUsedByAnotherItemAsync(path, item)
                    : CheckConfirmedUninstallTargetAsync(target, item, path));

            var saved = true;
            if (result.GameRemoved)
            {
                Workspace.MarkLibraryDirty();
                saved = await SaveData();
            }
            NotifyPlayAvailabilityChanged();

            if (!result.GameRemoved)
            {
                await ShowInfoDialog(owner, string.Format(T("Gog.Uninstall.IncompleteFormat",
                    "Game removal is incomplete. You can retry removal of {0}.\n\n{1}"), target.Path, result.ErrorMessage));
                return false;
            }

            var details = Strings.Gog_Uninstall_Success;
            if (result.PrefixPreserved && item.PrefixPath is { Length: > 0 } prefix)
                details += "\n\n" + (result.ErrorMessage == null ? PreservedPrefixMessage(prefix) :
                    string.Format(T("Gog.Uninstall.PrefixCleanupIncompleteFormat",
                        "Wine/Proton prefix cleanup did not finish. Retained path: {0}\n{1}"), prefix, result.ErrorMessage));
            if (!saved)
                details += "\n\n" + OperationSavePendingMessage();
            await ShowInfoDialog(owner, details);
            return saved;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Error] UninstallGogMedia failed: {ex.Message}");
            await ShowInfoDialog(owner,
                string.Format(Strings.Gog_Uninstall_FailedWithMessage, ex.Message));
            return false;
        }
    }
}
