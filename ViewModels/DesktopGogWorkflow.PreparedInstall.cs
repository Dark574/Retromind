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
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

internal sealed partial class DesktopGogWorkflow
{
    private static string PreparedGogSourceUnavailableMessage => T("Downloads.Reason.GogPreparedSourceUnavailable",
        "The prepared GOG installer is unavailable or has changed. Reconnect its archive or explicitly prepare the download again.");

    private async Task<bool> PreflightPreparedGogDlcsAsync(Window owner, GogPreparedInstallPlan plan,
        GogInstallerPackage basePackage, string installPath, DownloadSettings settings)
    {
        if (basePackage.Platform == GogInstallPlatform.Windows &&
            string.IsNullOrWhiteSpace(EmulatorResolverHelper.ResolveSystemWine()))
        {
            await ShowInfoDialog(owner, T("Gog.Dlc.SystemWineRequired", "Installing or updating Windows DLCs requires system Wine."));
            return false;
        }

        var estimate = basePackage.Files.Aggregate(0L,
            (total, file) => StoreDiskSpaceHelper.SaturatingAdd(total, file.ExpectedSize ?? 0));
        foreach (var component in plan.Dlcs!.Where(part => part.State != GogInstallComponentState.Retained))
        {
            using var source = await OpenPreparedGogSourceAsync(owner, settings, component);
            if (source == null)
                return false;
            if (source.Package.BaseProductId != basePackage.GameId ||
                (!string.Equals(source.Package.Language, basePackage.Language, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(source.Package.Language, "neutral", StringComparison.OrdinalIgnoreCase)))
            {
                await ShowInfoDialog(owner, PreparedGogSourceUnavailableMessage);
                return false;
            }
            if (!await ConfirmGogInstallSpaceAsync(owner, source.Package, source.Files.StagingDirectory, installPath,
                    useTemporaryLinuxDestination: false))
                return false;
            estimate = source.Package.Files.Aggregate(estimate,
                (total, file) => StoreDiskSpaceHelper.SaturatingAdd(total, file.ExpectedSize ?? 0));
        }
        var needed = StoreDiskSpaceHelper.SaturatingAdd(estimate, GogInstallSpaceService.FreeSpaceReserveBytes);
        if (GogInstallSpaceService.TryGetAvailableBytes(installPath, out var available) && available < needed)
            return await ShowConfirmDialog(owner, string.Format(CultureInfo.CurrentCulture,
                T("Gog.Install.FamilySpaceWarning", "The game and all add-ons may need at least {0}. Available in the installation folder is {1}. Continue?"),
                GogInstallSpaceService.FormatByteSize(needed), GogInstallSpaceService.FormatByteSize(available)));
        return true;
    }

    private async Task<bool> ApplyPreparedGogDlcsAsync(MediaItem item, GogPreparedInstallPlan plan,
        IReadOnlyList<GogDlcInstallationState> previous, Window owner, ProcessLogViewModel log, DownloadSettings settings,
        PrefixResolution? prefix, Func<string, Task<bool>> isReferenced, GogArchiveInstallAuthorization? authorization,
        QueuedGogPayload? queuedPayload,
        GogComponentCheckpoint checkpoint)
    {
        var platform = plan.Base.Platform == "linux" ? GogInstallPlatform.Linux : GogInstallPlatform.Windows;
        var executable = plan.ExecutionOrder();
        var entries = executable
            .Select(part => new GogDlcCatalogEntry(new GogDlcCatalogItem(part.Product, part.Title ?? part.Product, [platform]),
                T("Gog.Install.PlatformLinux", "Linux"), T("Gog.Install.PlatformWindows", "Windows"),
                T("Gog.Dlc.NoSeparateInstaller", "No separate installer"), T("Gog.Dlc.UpToDate", "Up to date"),
                T("Gog.Dlc.UpdateAvailable", "Update available"), T("Gog.Dlc.UpdateUnknown", "Update status unknown"),
                platform, isInstalled: true, installedState: previous.FirstOrDefault(state => state.ProductId == part.Product)))
            .ToArray();
        var result = await InstallGogDlcsAsync(item, entries, owner, log.Token, settings, log, prefix, reapplyInstalled: true,
            isInstallDirectoryReferenced: isReferenced, previousInstallations: previous, reapplyAuthorization: authorization,
            preparedDlcs: queuedPayload?.Dlcs, localPlan: plan, queueJob: queuedPayload?.Job, checkpointComponent: checkpoint);
        var complete = entries.All(entry => result.InstalledProductIds.Contains(entry.ProductId)) &&
            !Workspace.StorePersistence.IsDlcSavePending(item);
        if (complete)
        {
            foreach (var part in executable)
                plan = plan.WithComponent(part with { State = GogInstallComponentState.Applied });
            plan = plan.SettleBlocked();
            foreach (var part in plan.Dlcs!.Where(part => part.State == GogInstallComponentState.Blocked))
                checkpoint(part.Product, part.State, problem: part.Problem);
            complete = plan.Dlcs!.All(part => part.IsSatisfied || part.State == GogInstallComponentState.Skipped);
        }
        SetGogDlcUpdateAvailability(item, !complete);
        return await Workspace.SaveStoreMetadata() && complete;
    }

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
