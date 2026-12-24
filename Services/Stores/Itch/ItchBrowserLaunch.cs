using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal static class ItchBrowserLaunch
{
    internal static bool IsExpected(MediaItem item) =>
        StoreProviderBadgeHelper.GetProviderId(item) == StoreProviderBadgeHelper.ItchProviderId &&
        (item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreItchBrowserLaunch) ||
         item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPlatform) == ItchPlatform.Browser);

    internal static async Task<LaunchResult> OpenAsync(MediaItem item, string dataRoot,
        Func<string, CancellationToken, Task<bool>> open, CancellationToken ct)
    {
        if (await Task.Run(() => Page(item, dataRoot), ct).ConfigureAwait(false) is not { } page)
            return LaunchResult.Failed(Strings.ResourceManager.GetString("Itch.Browser.PageUnavailable", Strings.Culture) ??
                "The saved start page is missing or unsafe. Check the game folder and restore the page or choose the package again.");

        return await open(page, ct).ConfigureAwait(false) ? LaunchResult.Started :
            LaunchResult.Failed(Strings.ResourceManager.GetString("Itch.Browser.OpenFailed", Strings.Culture) ??
                "The start page could not be opened. Check your default browser, then try Play again.");
    }

    private static string? Page(MediaItem item, string dataRoot)
    {
        if (!IsExpected(item) || StoreInstallationReceipt.Read(item) is not { Store: DownloadStore.Itch, Receipt: { } identity } installed ||
            !StoreInstallPathHelper.TryResolveStoredPath(item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath), out var path, dataRoot) ||
            item.GetPrimaryFile() is not { Kind: MediaFileKind.Absolute or MediaFileKind.LibraryRelative } primary ||
            Path.IsPathRooted(primary.Path) != (primary.Kind == MediaFileKind.Absolute) ||
            !StoreInstallPathHelper.TryResolveStoredPath(primary.Path, out var launchPath, dataRoot))
            return null;

        try
        {
            var directory = StoreMutationSafety.CaptureInstallDirectory(path, removeRoot: true);
            if (ItchInstallation.ReadReceipt(directory) is not { Launch.Browser: true } receipt ||
                receipt.Job.ToString("N") != identity.Token || receipt.Item != item.Id ||
                receipt.ProductKey != installed.StoreGameId || receipt.Platform != installed.Platform || receipt.Sha256 != installed.Revision ||
                !ItchLaunchTarget.IsSafe(receipt.Launch, directory, receipt.Platform) ||
                !FileSystemPathIdentity.Equals(launchPath, Path.Combine(directory.Path, receipt.Launch.Path)))
                return null;
            directory.Verify();
            return launchPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ItchException)
        {
            return null;
        }
    }
}
