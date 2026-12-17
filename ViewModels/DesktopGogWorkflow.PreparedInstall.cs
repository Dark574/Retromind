using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Models;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

internal sealed partial class DesktopGogWorkflow
{
    private static string PreparedGogSourceUnavailableMessage => T("Downloads.Reason.GogPreparedSourceUnavailable",
        "The prepared GOG installer is unavailable or has changed. Reconnect its archive or explicitly prepare the download again.");

    private async Task<GogPreparedInstallSource?> OpenPreparedGogSourceAsync(Window owner, DownloadSettings settings,
        GogPreparedInstallComponent component)
    {
        try
        {
            return await Task.Run(() => _gogInstallerWorkflowService.OpenPreparedSource(settings, component, CancellationToken.None));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Debug.WriteLine($"[GOG] Prepared installer is unavailable: {ex.Message}");
            await ShowInfoDialog(owner, PreparedGogSourceUnavailableMessage);
            return null;
        }
    }

    private async Task<IReadOnlyList<GogInstallPlatform>?> LoadOnlineGogPlatformsAsync(Window owner, string product)
    {
        if (!await EnsureGogSignInForInstallAsync(owner))
            return null;
        var result = await LoadOnlineGogMetadataAsync<IReadOnlyList<GogInstallPlatform>>(owner,
            async () => await _gogInstallService.GetAvailableInstallerPlatformsAsync(product));
        return result.Value;
    }

    private async Task<(bool Success, GogInstallerPackage? Package)> LoadOnlineGogInstallerAsync(Window owner,
        string product, GogInstallPlatform platform)
    {
        var result = await LoadOnlineGogMetadataAsync(owner, () => _gogInstallService.ResolveInstallerPackageAsync(product, platform));
        return (result.Success, result.Value);
    }

    private async Task<(bool Success, TMetadata? Value)> LoadOnlineGogMetadataAsync<TMetadata>(
        Window owner, Func<Task<TMetadata?>> load) where TMetadata : class
    {
        try
        {
            try
            {
                return (true, await LoadAsync());
            }
            catch (Exception ex) when (GogInstallService.IsLikelyAuthenticationIssue(ex))
            {
                Debug.WriteLine($"[GOG] Installer metadata authentication issue: {ex.Message}");
                return await EnsureGogSignInForInstallAsync(owner, forceInteractiveSignIn: true)
                    ? (true, await LoadAsync()) : (false, null);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] Installer metadata failed: {ex.Message}");
            await ShowInfoDialog(owner, string.Format(
                T("Gog.Install.ResolveFailedFormat", "GOG installer metadata could not be loaded: {0}"), BuildShortErrorDetail(ex)));
            return (false, null);
        }

        async Task<TMetadata?> LoadAsync()
        {
            using (BeginBusyCursor(owner))
            {
                await Task.Yield();
                return await load();
            }
        }
    }
}
