using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores;
using Retromind.Views;

namespace Retromind.ViewModels;

internal static class DesktopArchiveInstallSetup
{
    internal static async Task<ArchiveInstallHint?> CreateHintAsync(DesktopStoreWorkspace workspace, bool itch,
        System.Action<DownloadSettings> configured)
    {
        var settings = workspace.Settings.Downloads;
        if (!Eligible(settings) || await Task.Run(() => GameArchiveConfiguration.IsConfigured(settings, AppPaths.DataRoot)) ||
            settings != workspace.Settings.Downloads)
            return null;

        return new ArchiveInstallHint(itch, MarkShown, async (owner, ct) =>
        {
            if (await ConfigureAsync(workspace, owner, ct) is not { } enabled)
                return false;
            configured(enabled);
            return true;
        });

        bool MarkShown()
        {
            var current = workspace.Settings.Downloads;
            if (!Eligible(current)) return false;
            workspace.Settings.Downloads = current with { FirstArchiveInstallHintPending = false };
            workspace.SaveSettingsOnly?.Invoke();
            return true;
        }
    }

    private static bool Eligible(DownloadSettings settings) =>
        settings.FirstArchiveInstallHintPending && settings.GameArchiveDisabled && settings.GameArchiveRoot == null;

    internal static async Task<DownloadSettings?> ConfigureAsync(DesktopStoreWorkspace workspace, Window owner, CancellationToken ct)
    {
        var settings = workspace.Settings.Downloads;
        if (!settings.GameArchiveDisabled || settings.GameArchiveRoot != null)
            return null;

        var dataRoot = AppPaths.DataRoot;
        var provider = workspace.GetStorageProvider() ?? owner.StorageProvider;
        var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = GameArchiveStrings.SetupFromInstallation,
            AllowMultiple = false,
            SuggestedStartLocation = await provider.TryGetFolderFromPathAsync(dataRoot)
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } path || !owner.IsVisible || settings != workspace.Settings.Downloads)
            return null;

        return await ConfirmSelectedFolderAsync(workspace, settings, path, () => owner.IsVisible, ct);
    }

    internal static async Task<DownloadSettings?> ConfirmSelectedFolderAsync(DesktopStoreWorkspace workspace,
        DownloadSettings settings, string path, System.Func<bool> current, CancellationToken ct)
    {
        if (!current() || settings != workspace.Settings.Downloads ||
            !settings.GameArchiveDisabled || settings.GameArchiveRoot != null)
            return null;
        var dataRoot = AppPaths.DataRoot;
        ct.ThrowIfCancellationRequested();
        var portable = workspace.Settings.PreferPortableLaunchPaths;
        var references = StorePrefixUsage.Capture(workspace.GetRootItems(), null, workspace.Settings);
        var confirmed = await Task.Run(() =>
        {
            var anchor = GameArchiveConfiguration.CaptureSetupAnchor(path, dataRoot);
            if (new StorePrefixUsage(path, false, new AppSettings { PreferPortableLaunchPaths = portable }).IsUsed(references))
                throw new GameArchiveConfigurationException(GameArchiveConnection.Invalid);
            return GameArchiveConfiguration.Confirm(settings, path, dataRoot, portable, ct, anchor);
        }, ct);
        if (!current() || ct.IsCancellationRequested || settings != workspace.Settings.Downloads)
            return null;

        var updated = confirmed with { GameArchiveDisabled = false, FirstArchiveInstallHintPending = false };
        workspace.Settings.Downloads = updated;
        workspace.SaveSettingsOnly?.Invoke();
        workspace.ArchiveSettingsChanged?.Invoke();
        return updated;
    }
}
