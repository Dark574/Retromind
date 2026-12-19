using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Views;

namespace Retromind.ViewModels;

internal abstract class DesktopStoreWorkflow(DesktopStoreWorkspace workspace)
{
    protected DesktopStoreWorkspace Workspace { get; } = workspace;
    protected ObservableCollection<MediaNode> RootItems => Workspace.GetRootItems();
    protected Window? CurrentWindow => Workspace.GetWindow();
    protected IStorageProvider? StorageProvider => Workspace.GetStorageProvider();
    protected bool IsMultiSelectModeActive => Workspace.GetMultiSelectionActive();
    private bool _ownsOperationGuard;
    private int _foregroundOperations;
    internal bool HasForegroundOperation => _ownsOperationGuard || _foregroundOperations > 0;

    protected IDisposable TrackForegroundOperation()
    {
        _foregroundOperations++;
        return new ForegroundOperation(this);
    }

    private sealed class ForegroundOperation(DesktopStoreWorkflow owner) : IDisposable
    {
        public void Dispose() => owner._foregroundOperations--;
    }
    protected bool IsLaunchInProgress
    {
        get => Workspace.GetOperationInProgress();
        set
        {
            _ownsOperationGuard = value;
            Workspace.SetOperationInProgress(value);
        }
    }

    protected Task<bool> SaveData() => Workspace.SaveLibraryAsync();
    internal event Action<InstalledGameVersion, bool>? InstallationCompleted;
    internal event Action<InstalledGameVersion>? InstallationApplied;

    protected async Task<bool> SaveInstalledGameAsync(MediaItem item, InstalledGameVersion installed, Action? release = null,
        Action<InstalledGameVersion>? onApplied = null, Guid? installationToken = null,
        Func<InstalledGameVersion, bool>? beforeSave = null)
    {
        StampInstallation(item, installationToken);
        var proof = StoreInstallationReceipt.Read(item);
        if (proof != null && release != null)
            Workspace.StorePersistence.TrackBase(item, proof, Workspace.GetLibraryVersion?.Invoke() ?? 0, release);
        installed = installed with { Receipt = proof?.Receipt };
        if (beforeSave?.Invoke(installed) == false)
            return false;
        onApplied?.Invoke(installed);
        InstallationApplied?.Invoke(installed);
        var saved = await Workspace.SaveStoreMetadata();
        saved |= Workspace.StorePersistence.IsPublished(proof);
        InstallationCompleted?.Invoke(installed, saved);
        return saved;
    }

    protected void StampInstallation(MediaItem item, Guid? installationToken = null)
    {
        item.CustomFields[CustomFieldKeyHelper.StoreInstallationReceipt] = (installationToken ?? Guid.NewGuid()).ToString("N");
        Workspace.MarkLibraryDirty();
    }

    protected void NotifyPlayAvailabilityChanged() => Workspace.RefreshActions();
    protected Task RefreshItemPresentationAsync(MediaNode node) => Workspace.RefreshItemAsync(node);

    internal static bool ShouldOfferInstallForItem(MediaItem? item) =>
        GogMediaItemStateHelper.ShouldOfferInstall(item) || EpicMediaItemStateHelper.ShouldOfferInstall(item) ||
        DesktopItchWorkflow.ShouldOfferInstall(item);

    protected static string T(string key, string fallback) => ViewModelBase.T(key, fallback);
    protected static string OperationSavePendingMessage() => DesktopPersistenceCoordinator.OperationSavePendingMessage();
    protected static IDisposable BeginBusyCursor(Window owner) => new BusyCursorScope(owner);
    protected static Task<bool> ShowConfirmDialog(Window owner, string message) => DesktopDialogs.ShowConfirmAsync(owner, message);
    protected static Task ShowInfoDialog(Window owner, string message, bool showCopyButton = true) =>
        DesktopDialogs.ShowInfoAsync(owner, message, showCopyButton);

    protected Dictionary<string, int> BuildStoreUsageCountByGameId(string providerId)
    {
        var usageByGameId = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var root in RootItems)
            CollectStoreUsageRecursive(root, providerId, usageByGameId);

        return usageByGameId;
    }

    private static void CollectStoreUsageRecursive(
        MediaNode node,
        string providerId,
        IDictionary<string, int> usageByGameId)
    {
        foreach (var item in node.Items)
        {
            if (!StoreGameIdentityHelper.TryGetIdentity(item, out var itemProviderId, out var storeGameId) ||
                !string.Equals(itemProviderId, providerId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (usageByGameId.TryGetValue(storeGameId, out var existingCount))
                usageByGameId[storeGameId] = existingCount + 1;
            else
                usageByGameId[storeGameId] = 1;
        }

        foreach (var child in node.Children)
            CollectStoreUsageRecursive(child, providerId, usageByGameId);
    }

    protected async Task<bool> CanChangeStoreLinkAsync(
        MediaItem item,
        string targetProviderId,
        string targetDisplayName,
        Window owner)
    {
        var blockReason = StoreLinkChangeService.GetBlockReason(item, targetProviderId);
        if (blockReason != StoreLinkChangeBlockReason.ManagedInstallation)
            return blockReason == StoreLinkChangeBlockReason.None;

        var currentProviderId = StoreProviderBadgeHelper.GetProviderId(item);
        await ShowInfoDialog(
            owner,
            string.Format(
                T(
                    "Store.Link.UninstallFirstFormat",
                    "Uninstall the current {0} installation before switching this item to {1}. The library item, media and metadata remain available after uninstallation."),
                StoreProviderBadgeHelper.GetToolTip(currentProviderId) ?? currentProviderId,
                targetDisplayName));
        return false;
    }

    protected Dictionary<string, int> BuildStoreUsageCountExcludingItem(
        string providerId,
        MediaItem excludedItem)
    {
        var usageByGameId = BuildStoreUsageCountByGameId(providerId);
        if (!StoreGameIdentityHelper.TryGetIdentity(
                excludedItem,
                out var itemProviderId,
                out var gameId) ||
            !string.Equals(itemProviderId, providerId, StringComparison.OrdinalIgnoreCase) ||
            !usageByGameId.TryGetValue(gameId, out var count))
        {
            return usageByGameId;
        }

        if (count > 1)
            usageByGameId[gameId] = count - 1;
        else
            usageByGameId.Remove(gameId);

        return usageByGameId;
    }

    protected Task<bool> IsInstallDirectoryUsedByAnotherItemAsync(string installRoot, MediaItem linkedItem) =>
        IsPrefixUsedByAnotherItemAsync(installRoot, linkedItem, separatePrefix: false);

    protected async Task<StoreDirectoryDeletionHelper.DirectoryIdentity> CaptureUninstallTargetAsync(MediaItem item)
    {
        if (!StoreInstallPathHelper.TryResolveStoredPath(
                item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath), out var path))
            throw new IOException(T("Store.InstallPathUnavailable", "The saved game folder is missing or invalid."));
        return await Task.Run(() => StoreMutationSafety.CaptureInstallDirectory(path, removeRoot: true));
    }

    protected async Task<bool> CheckConfirmedUninstallTargetAsync(
        StoreDirectoryDeletionHelper.DirectoryIdentity confirmed, MediaItem item, string path)
    {
        if (!FileSystemPathIdentity.Equals(confirmed.Path, Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))))
            throw new IOException(string.Format(T("Store.InstallPathChangedFormat",
                "The game folder changed after confirmation: {0}"), path));
        await Task.Run(confirmed.Verify);
        return await IsInstallDirectoryUsedByAnotherItemAsync(confirmed.Path, item);
    }

    protected static string PreservedPrefixMessage(string prefixPath) => string.Format(T("Store.PrefixPreservedFormat",
        "The Wine/Proton prefix was kept for safety. It may be shared or lack proof that Retromind owns it:\n{0}"),
        prefixPath);

    protected async Task<bool> IsPrefixUsedByAnotherItemAsync(string path, MediaItem linkedItem, bool separatePrefix = true)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (snapshot, version) = await UiThreadHelper.InvokeAsync(() =>
                (StorePrefixUsage.Capture(RootItems, linkedItem, Workspace.Settings), CurrentVersion()));
            var referenced = await Task.Run(() => new StorePrefixUsage(path, separatePrefix,
                new AppSettings { PreferPortableLaunchPaths = snapshot.PreferPortableLaunchPaths }).IsUsed(snapshot));
            if (referenced || version == await UiThreadHelper.InvokeAsync(CurrentVersion))
                return referenced;
        }

        // A library which continues changing cannot authorize a destructive operation.
        return true;
    }

    protected async Task<IReadOnlyList<StorePrefixUsage.SharedGame>?> FindSharedInstallGamesAsync(
        string path, MediaItem item)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (snapshot, version) = await UiThreadHelper.InvokeAsync(() =>
                (StorePrefixUsage.Capture(RootItems, item, Workspace.Settings), CurrentVersion()));
            var games = await Task.Run(() => new StorePrefixUsage(path, separatePrefix: false,
                new AppSettings { PreferPortableLaunchPaths = snapshot.PreferPortableLaunchPaths })
                .FindSharedInstallGames(snapshot));
            if (games == null || version == await UiThreadHelper.InvokeAsync(CurrentVersion))
                return games;
        }

        return null;
    }

    private (int? Library, int? Settings) CurrentVersion() =>
        (Workspace.GetLibraryVersion?.Invoke(), Workspace.GetSettingsVersion?.Invoke());

    protected bool IsAdditionalInstallerReserved(MediaItem? item) =>
        item != null && Workspace.IsAdditionalInstallerReserved?.Invoke(item) == true;

    protected IDisposable? TryBeginStoreOperation()
    {
        if (IsLaunchInProgress)
            return null;
        IsLaunchInProgress = true;
        return new StoreOperation(this);
    }

    private sealed class StoreOperation(DesktopStoreWorkflow owner) : IDisposable
    {
        public void Dispose() => owner.IsLaunchInProgress = false;
    }

    protected static string BuildShortErrorDetail(Exception ex) =>
        BuildShortErrorDetail(ex.Message);

    protected static string BuildShortErrorDetail(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "Unknown error";

        var compact = message.Trim().Replace(Environment.NewLine, " ", StringComparison.Ordinal).Trim();
        return compact.Length <= 260 ? compact : compact[..260] + "...";
    }

    protected static void AppendProcessLog(ProcessLogViewModel logVm, string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        UiThreadHelper.Post(() => logVm.AppendLine(line));
    }
}
