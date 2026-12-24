using System;
using System.Collections.Generic;

namespace Retromind.Helpers;

public static class CustomFieldKeyHelper
{
    private const string InternalStorePrefix = "Store.";
    internal const string LocalInstallDirectory = "Local.InstallDirectory";
    internal const string LocalArchiveProduct = "Local.ArchiveProduct";
    internal const string LocalArchiveInstallReceipt = "Local.ArchiveInstallReceipt";
    internal const string LocalArchivePackage = "Local.ArchivePackage";
    internal const string LocalArchiveVersion = "Local.ArchiveVersion";

    public const string StoreProviderId = InternalStorePrefix + "ProviderId";
    public const string StoreGameId = InternalStorePrefix + "GameId";
    internal const string StoreItchCollectionIds = InternalStorePrefix + "ItchCollectionIds";
    internal const string StoreItchAvailability = InternalStorePrefix + "ItchAvailability";
    internal const string StoreItchBrowserLaunch = InternalStorePrefix + "ItchBrowserLaunch";
    internal const string StoreItchRetainedReceipt = InternalStorePrefix + "ItchRetainedReceipt";
    internal const string StoreItchRetainedRevision = InternalStorePrefix + "ItchRetainedRevision";
    internal const string StoreItchRetainedPath = InternalStorePrefix + "ItchRetainedPath";
    internal const string StoreItchArchiveProduct = InternalStorePrefix + "ItchArchiveProduct";
    internal const string StoreItchDisplayVersion = InternalStorePrefix + "ItchDisplayVersion";
    internal const string StoreItchArchiveVersionGeneration = InternalStorePrefix + "ItchArchiveVersionGeneration";
    internal const string StoreItchVersionOverride = InternalStorePrefix + "ItchVersionOverride";
    internal const string StoreItchProviderVersion = InternalStorePrefix + "ItchProviderVersion";
    internal const string StoreItchBuild = InternalStorePrefix + "ItchBuild";
    internal const string StoreItchPackageOrigin = InternalStorePrefix + "ItchPackageOrigin";
    internal const string StoreInstallationReceipt = InternalStorePrefix + "InstallationReceipt";
    public const string StoreInstallPath = InternalStorePrefix + "InstallPath";
    public const string StoreInstallPlatform = InternalStorePrefix + "InstallPlatform";
    public const string StoreInstallRunnerVersionId = InternalStorePrefix + "InstallRunnerVersionId";
    public const string StoreInstallWindowsInstallerPreference = InternalStorePrefix + "InstallWindowsInstallerPreference";
    public const string StoreAvailableRevision = InternalStorePrefix + "AvailableRevision";
    public const string StoreAutomaticUpdatesExcluded = InternalStorePrefix + "AutomaticUpdatesExcluded";
    public const string StoreInstalledVersion = InternalStorePrefix + "InstalledVersion";
    public const string StoreInstalledInstallerSignature = InternalStorePrefix + "InstalledInstallerSignature";
    internal const string StoreGogVerifiedInstallerLanguage = InternalStorePrefix + "GogVerifiedInstallerLanguage";
    public const string StoreUpdateAvailable = InternalStorePrefix + "UpdateAvailable";
    public const string StoreDlcUpdateAvailable = InternalStorePrefix + "DlcUpdateAvailable";
    public const string StoreUpdateLastCheckedUtc = InternalStorePrefix + "LastUpdateCheckUtc";
    internal const string StoreItchOfferedBuild = InternalStorePrefix + "ItchOfferedBuild";
    internal const string StoreItchUpdateContext = InternalStorePrefix + "ItchUpdateContext";
    internal const string StoreItchArchivedUpdate = InternalStorePrefix + "ItchArchivedUpdate";
    public const string StoreUpdateLastStatus = InternalStorePrefix + "LastUpdateCheckStatus";
    public const string StoreUpdateRetryAfterUtc = InternalStorePrefix + "UpdateRetryAfterUtc";
    public const string StoreUninstallRemainingInstallPath = InternalStorePrefix + "UninstallRemainingInstallPath";

    internal static string? ItchDisplayVersion(IReadOnlyDictionary<string, string> fields) =>
        fields.TryGetValue(StoreItchVersionOverride, out var individual)
            ? string.IsNullOrEmpty(individual) ? null : individual
            : fields.GetValueOrDefault(StoreItchDisplayVersion);

    internal static void ClearItchUpdateFields(IDictionary<string, string> fields)
    {
        fields.Remove(StoreUpdateAvailable);
        fields.Remove(StoreUpdateLastCheckedUtc);
        fields.Remove(StoreUpdateLastStatus);
        fields.Remove(StoreItchArchivedUpdate);
        fields.Remove(StoreItchOfferedBuild);
        fields.Remove(StoreItchUpdateContext);
    }

    internal static bool IsExcludedFromAutomaticUpdates(IReadOnlyDictionary<string, string> fields) =>
        fields.GetValueOrDefault(StoreAutomaticUpdatesExcluded) == "true";

    public static bool IsInternal(string? key)
    {
        return !string.IsNullOrWhiteSpace(key) &&
               (key.Trim().StartsWith(InternalStorePrefix, StringComparison.OrdinalIgnoreCase) ||
                key.Trim().Equals(LocalInstallDirectory, StringComparison.OrdinalIgnoreCase) ||
                key.Trim().Equals(LocalArchiveProduct, StringComparison.OrdinalIgnoreCase) ||
                key.Trim().Equals(LocalArchiveInstallReceipt, StringComparison.OrdinalIgnoreCase) ||
                (key.Trim().Equals(LocalArchiveVersion, StringComparison.OrdinalIgnoreCase) ||
                key.Trim().Equals(LocalArchivePackage, StringComparison.OrdinalIgnoreCase)));
    }
}
