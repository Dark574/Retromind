using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopItchWorkflow
{
    internal static bool HasUninstallAction(MediaItem? item) =>
        ProductKey(item) != null && item!.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreInstallationReceipt);

    internal static bool IsUninstallPending(MediaItem? item)
    {
        if (item == null || ItchUpdateTarget.Capture(item) is not { } target)
            return false;
        try { return ItchUninstall.IsPending(AppPaths.DataRoot, target); }
        catch (Exception ex) when (IsRemovalError(ex)) { return true; }
    }

    internal bool CanUninstall(MediaItem? item) =>
        HasUninstallAction(item) && !IsLaunchInProgress && !IsMultiSelectModeActive;

    internal async Task UninstallAsync(MediaItem? item)
    {
        if (item != null && CurrentWindow is { } owner)
            await RunUninstallAsync(item, owner);
    }

    internal async Task<bool> RunUninstallAsync(MediaItem item, Window owner)
    {
        if (!CanUninstall(item))
            return false;
        using var operation = TryBeginStoreOperation();
        if (operation == null)
            return false;
        using var queueGuard = downloads.TryBeginItchRemoval(item.Id);
        if (queueGuard == null)
        {
            await ShowInfoDialog(owner, T("Itch.Uninstall.Busy", "Close the game and finish or cancel its installation before uninstalling."));
            return false;
        }
        var originalFields = item.CustomFields;
        var target = ItchUpdateTarget.Capture(item);
        var storedPath = originalFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath);
        var dataRoot = AppPaths.DataRoot;
        var hasPath = StoreInstallPathHelper.TryResolveStoredPath(storedPath, out var path, dataRoot);
        try
        {
            if (hasPath && await Task.Run(() => ItchInstallation.IsInUse(path)))
            {
                await ShowInfoDialog(owner, T("Itch.Uninstall.Busy", "Close the game and finish or cancel its installation before uninstalling."));
                return false;
            }

            var plan = target == null || !hasPath ? null : await Task.Run(() => ItchUninstall.ReadPlan(dataRoot, target));
            var resuming = plan != null;
            var sharedDirectory = hasPath && (TouchesInstallerArchive(path) ||
                await FindSharedInstallGamesAsync(path, item) is not { Count: 0 });
            if (!resuming && target != null && hasPath)
            {
                try
                {
                    var choice = await ChooseRemovalAsync(owner, item, target, dataRoot, path, sharedDirectory);
                    if (choice == null)
                        return false;
                    plan = choice.Plan;
                }
                catch (Exception ex) when (IsRemovalError(ex))
                {
                    await ShowInfoDialog(owner, T("Itch.Uninstall.PreviewFailed",
                        "Retromind could not verify the selected game folder or prefix for removal. No files were removed."));
                    return false;
                }
            }

            var wholeGame = plan?.WholeGame != null;
            var prefixPath = plan?.Prefix is { } prefix &&
                StoreInstallPathHelper.TryResolveStoredPath(prefix.StoredPath, out var resolvedPrefix, dataRoot)
                ? resolvedPrefix : null;
            var text = wholeGame
                ? T("Itch.Uninstall.FullWarning", "Permanently delete the entire game folder, including saves, mods and configuration? This data loss cannot be undone. Original archives that Retromind can identify are kept.")
                : plan?.FilesHash != null
                    ? FormatRemovalPreview(plan)
                    : sharedDirectory
                        ? T("Itch.Uninstall.SharedStatusOnly", "Another library entry, asset or prefix uses this folder. Mark the game as not installed and keep all files?")
                        : T("Itch.Uninstall.StatusOnly", "Retromind could not verify which files can be removed safely. Mark the game as not installed and keep all files?");
            if (resuming)
                text = T("Itch.Uninstall.Resume", "Continue the interrupted uninstallation? Files changed since confirmation will be kept.") + "\n\n" + text;
            if (prefixPath != null)
                text += "\n\n" + string.Format(T("Itch.Uninstall.PrefixWarning",
                    "Permanently delete this Wine or Proton prefix and all its data? This data loss cannot be undone.\n{0}"), prefixPath);
            else
                text += "\n\n" + T("Itch.Uninstall.PrefixKept", "Wine and Proton prefixes and manually supplied archives are kept.");
            var prompt = string.Format(T("Itch.Uninstall.ConfirmFormat", "Uninstall {0}?\n{1}\n\n{2}"), item.Title,
                hasPath ? path : storedPath ?? "", text);
            if (!await DesktopDialogs.ShowConfirmAsync(owner, prompt,
                    details: plan?.FilesHash == null ? null : RemovalDetails(plan),
                    preferCancel: wholeGame || prefixPath != null))
                return false;
            if (Workspace.FindParentNode(item) == null || !ReferenceEquals(originalFields, item.CustomFields) ||
                ItchUpdateTarget.Capture(item) != target || downloads.IsPlaying(item.Id))
                return false;

            var remains = hasPath || !string.IsNullOrWhiteSpace(storedPath);
            var prefixLeftovers = false;
            if (plan != null)
            {
                var libraryVersion = Workspace.GetLibraryVersion?.Invoke();
                var settingsVersion = Workspace.GetSettingsVersion?.Invoke();
                if ((plan.WholeGame != null || plan.FilesHash != null) &&
                    (TouchesInstallerArchive(path) || await FindSharedInstallGamesAsync(path, item) is not { Count: 0 } ||
                     await Task.Run(() => ItchInstallation.IsInUse(path))))
                {
                    await ShowInfoDialog(owner, T("Itch.Uninstall.FolderBusy", "The installation folder is in use, or a game, asset or prefix shares it. Files were kept."));
                    return false;
                }
                if (plan.Prefix != null && (prefixPath == null ||
                    !FileSystemPathIdentity.Equals(StoreMutationSafety.ResolveManagedPrefix(item, path) ?? "", prefixPath) ||
                    TouchesInstallerArchive(prefixPath) || await IsPrefixUsedByAnotherItemAsync(prefixPath, item) ||
                    await Task.Run(() => ItchInstallation.IsInUse(prefixPath))))
                {
                    await ShowInfoDialog(owner, T("Itch.Uninstall.PrefixBusy", "The selected prefix is in use, shared or no longer belongs to this game. Files were kept."));
                    return false;
                }

                using var cursor = BeginBusyCursor(owner);
                var result = await Task.Run(() =>
                {
                    CheckGuard();
                    if (!resuming)
                        ItchUninstall.Confirm(dataRoot, plan);
                    return ItchUninstall.Execute(dataRoot, path, plan, checkGuard: CheckGuard);

                    void CheckGuard()
                    {
                        if (Workspace.GetLibraryVersion?.Invoke() != libraryVersion ||
                            Workspace.GetSettingsVersion?.Invoke() != settingsVersion || downloads.IsPlaying(item.Id))
                            throw new ItchException(ItchFailure.ItchTreeChanged);
                    }
                });
                remains = result.Leftovers;
                prefixLeftovers = result.PrefixLeftovers;
            }

            ApplyUninstalledState(item, target?.Installation.Receipt?.Token ?? "-", target?.Installation.Revision);
            Workspace.MarkLibraryDirty();
            var saved = false;
            try { saved = await Workspace.SaveStoreMetadata(); }
            finally
            {
                if (!saved)
                {
                    item.CustomFields = originalFields;
                    Workspace.MarkLibraryDirty();
                }
            }
            if (!saved)
            {
                await ShowInfoDialog(owner, T("Itch.Uninstall.SavePending", "Retromind could not save the installation status. Run Uninstall again to finish the operation."));
                return false;
            }
            if (target != null)
            {
                try { await Task.Run(() => ItchUninstall.Release(dataRoot, target)); }
                catch (Exception ex) when (IsRemovalError(ex))
                {
                    await ShowInfoDialog(owner, T("Itch.Uninstall.JournalRemaining", "The installation status was saved. Retromind could not clear the completed removal record."));
                }
            }
            if (Workspace.FindParentNode(item) is { } node)
                await RefreshItemPresentationAsync(node);
            var message = remains
                ? string.Format(T("Itch.Uninstall.GameFilesKeptFormat", "Game marked as not installed. Any remaining files were kept at:\n{0}"), hasPath ? path : storedPath)
                : T("Itch.Uninstall.GameRemoved", "Game uninstalled.");
            message += "\n\n" + (prefixPath == null
                ? T("Itch.Uninstall.PrefixUntouched", "Wine and Proton prefixes were kept.")
                : prefixLeftovers
                    ? string.Format(T("Itch.Uninstall.PrefixFilesKeptFormat", "Some prefix files were kept at:\n{0}"), prefixPath)
                    : T("Itch.Uninstall.PrefixRemoved", "The selected Wine or Proton prefix was removed."));
            await ShowInfoDialog(owner, message);
            return true;
        }
        catch (Exception ex) when (IsRemovalError(ex))
        {
            await ShowInfoDialog(owner, T("Itch.Uninstall.Interrupted", "Uninstallation could not finish. Check the original drive and folder before running Uninstall again. Files that cannot be verified are kept."));
            return false;
        }
    }

    private enum RemovalMode { GameFiles, WholeGame }
    private sealed record RemovalChoice(ItchRemovalPlan? Plan);

    private async Task<RemovalChoice?> ChooseRemovalAsync(Window owner, MediaItem item, ItchUpdateTarget target,
        string dataRoot, string path, bool sharedDirectory)
    {
        ItchRemovalPlan? originals = null;
        StoreDirectoryDeletionHelper.DirectoryIdentity? wholeGame = null;
        StoreDirectoryDeletionHelper.DirectoryIdentity? prefix;
        using (BeginBusyCursor(owner))
        {
            if (!sharedDirectory)
            {
                originals = await TryPreviewAsync(() => ItchUninstall.Preview(dataRoot, target, path, ProtectedPaths(path)));
                try { wholeGame = await Task.Run(() => ItchUninstall.CaptureWholeGame(dataRoot, target, path)); }
                catch (Exception ex) when (IsRemovalError(ex)) { /* Complete removal needs a proven game folder. */ }
            }
            prefix = await Task.Run(() => StoreMutationSafety.FindOwnedPrefix(item, path, deletePrefix: true));
            if (prefix is { } candidate && (TouchesInstallerArchive(candidate.Path) ||
                await IsPrefixUsedByAnotherItemAsync(candidate.Path, item) ||
                await Task.Run(() => ItchInstallation.IsInUse(candidate.Path))))
                prefix = null;
        }

        var standard = new ItchChoiceDialog.Choice<RemovalMode>(RemovalMode.GameFiles,
            originals != null
                ? T("Itch.Uninstall.GameFilesMode", "Remove game files (keep saves and mods)")
                : T("Itch.Uninstall.StatusOnlyMode", "Mark as not installed (keep all game files)"));
        var full = new ItchChoiceDialog.Choice<RemovalMode>(RemovalMode.WholeGame,
            wholeGame != null
                ? T("Itch.Uninstall.FullMode", "Uninstall completely (delete the entire game folder)")
                : T("Itch.Uninstall.FullUnavailable", "Complete uninstall unavailable for this folder"), wholeGame != null);
        var removePrefix = new CheckBox
        {
            Content = T("Itch.Uninstall.DeletePrefix", "Also remove the Wine or Proton prefix"),
            IsVisible = prefix != null,
            IsChecked = false
        };
        var chosen = await ItchChoiceDialog.ChooseAsync(owner,
            T("Itch.Uninstall.Action", "Uninstall itch.io game"), [standard, full],
            T("Itch.Uninstall.Review", "Review removal"), standard, removePrefix);
        if (chosen == null)
            return null;

        var plan = chosen.Value == RemovalMode.GameFiles ? originals : null;
        using var cursor = BeginBusyCursor(owner);
        if (chosen.Value == RemovalMode.WholeGame && wholeGame is { } folder)
        {
            var tree = await Task.Run(() => ItchUninstall.PreviewWholeTree(folder, target.StoredPath, target, entireGame: true));
            plan = new(target, null, null, Guid.NewGuid(), [], [], [], WholeGame: tree);
        }
        if (removePrefix.IsChecked == true && prefix is { } owned)
        {
            var storedPrefix = StoreInstallPathHelper.ToStoredPath(owned.Path, Workspace.Settings.PreferPortableLaunchPaths, dataRoot);
            var manualHash = await Task.Run(() => target.ReadReceipt(dataRoot)) is { PackageOrigin: ItchPackageOrigin.ManualFile } receipt
                ? receipt.Sha256 : null;
            var tree = await Task.Run(() => ItchUninstall.PreviewWholeTree(owned, storedPrefix, target, entireGame: false, manualHash));
            plan = (plan ?? new ItchRemovalPlan(target, null, null, Guid.NewGuid(), [], [], [])) with { Prefix = tree };
        }
        return new(plan);
    }

    private static async Task<T?> TryPreviewAsync<T>(Func<T?> inspect) where T : class
    {
        try { return await Task.Run(inspect); }
        catch (Exception ex) when (IsRemovalError(ex)) { return null; }
    }

    private bool TouchesInstallerArchive(string path)
    {
        return Touches(Workspace.Settings.Downloads.EffectiveGogArchiveDirectory) ||
               Touches(Workspace.Settings.Downloads.EffectiveItchArchiveDirectory) ||
               Touches(Workspace.Settings.Downloads.EffectiveLocalArchiveDirectory);

        bool Touches(string? configured)
        {
            if (!StoreInstallPathHelper.TryResolveStoredPath(configured, out var archive))
                return false;
            try
            {
                var physical = Services.WinePrefixService.ResolvePrefixReferencePath(archive, includeBroken: true) ?? archive;
                return ItchArchiveStore.Overlaps(path, physical) || ItchArchiveStore.Overlaps(path, archive);
            }
            catch (Exception ex) when (IsRemovalError(ex)) { return true; }
        }
    }

    internal static void ApplyUninstalledState(MediaItem item, string retainedReceipt, string? revision = null)
    {
        var fields = new Dictionary<string, string>(item.CustomFields, item.CustomFields.Comparer);
        if (fields.Remove(CustomFieldKeyHelper.StoreInstallPath, out var path))
            fields[CustomFieldKeyHelper.StoreItchRetainedPath] = path;
        fields[CustomFieldKeyHelper.StoreItchRetainedReceipt] = retainedReceipt;
        if (revision != null)
            fields[CustomFieldKeyHelper.StoreItchRetainedRevision] = revision;
        fields.Remove(CustomFieldKeyHelper.StoreInstallationReceipt);
        fields.Remove(CustomFieldKeyHelper.StoreInstalledVersion);
        fields.Remove(CustomFieldKeyHelper.StoreItchPackageOrigin);
        fields.Remove(CustomFieldKeyHelper.StoreItchDisplayVersion);
        fields.Remove(CustomFieldKeyHelper.StoreItchProviderVersion);
        fields.Remove(CustomFieldKeyHelper.StoreItchBuild);
        fields.Remove(CustomFieldKeyHelper.StoreUpdateAvailable);
        fields.Remove(CustomFieldKeyHelper.StoreUpdateLastCheckedUtc);
        fields.Remove(CustomFieldKeyHelper.StoreUpdateLastStatus);
        fields.Remove(CustomFieldKeyHelper.StoreItchArchivedUpdate);
        fields.Remove(CustomFieldKeyHelper.StoreItchOfferedBuild);
        fields.Remove(CustomFieldKeyHelper.StoreItchUpdateContext);
        item.CustomFields = fields;
    }

    private static string[] ProtectedPaths(string path) =>
        [Path.Combine(path, "pfx"), Path.Combine(path, "drive_c"), Path.Combine(path, "dosdevices")];

    private static bool IsRemovalError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ItchException or ArgumentException or NotSupportedException;

    private static string FormatRemovalPreview(ItchRemovalPlan plan) =>
        string.Join("\n",
            string.Format(T("Itch.Uninstall.RemoveFormat", "Remove {0} verified original files and managed empty folders"), plan.Remove.Length),
            string.Format(T("Itch.Uninstall.KeepFormat", "Keep {0} changed or additional paths (including any contents)"), plan.Keep.Length));

    private static string[] RemovalDetails(ItchRemovalPlan plan)
    {
        var remove = T("Itch.Uninstall.RemovePathFormat", "Remove  {0}");
        var keep = T("Itch.Uninstall.KeepPathFormat", "Keep  {0}");
        return [.. plan.Remove.Select(entry => string.Format(remove, entry.Path + (entry.Sha256 == null ? "/" : ""))),
            .. plan.Keep.Select(path => string.Format(keep,
                new string(path.Select(character => char.IsControl(character) ? ' ' : character).ToArray())))];
    }
}
