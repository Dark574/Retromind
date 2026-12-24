using System.Globalization;

namespace Retromind.Resources;

public static class GameArchiveStrings
{
    internal static string Get(string key, string fallback) =>
        Strings.ResourceManager.GetString("GameArchive." + key, Strings.Culture) ?? fallback;

    internal static string FormatItchVersion(string? manual, string? original, long? build) =>
        !string.IsNullOrWhiteSpace(manual) ? manual : !string.IsNullOrWhiteSpace(original) ? original :
        build is > 0 ? string.Format(CultureInfo.CurrentCulture, Get("Build", "Build {0}"), build) : Get("Unknown", "Unknown");

    internal static string FormatItchOfferVersion(string? version, long? build)
    {
        var label = FormatItchVersion(null, version, build);
        return build > 0 && !string.IsNullOrWhiteSpace(version)
            ? label + " · " + string.Format(CultureInfo.CurrentCulture, Get("Build", "Build {0}"), build) : label;
    }

    public static string Title => Get("Title", "Game archive");
    public static string Settings => Get("Configuration.Settings", "Game archive settings");
    public static string ConfigurationIntro => Get("Configuration.Intro", "Keep installers in the game archive for later offline installation.");
    public static string ConfigurationFolder => Get("Configuration.Folder", "Archive folder");
    public static string ConfigurationStructure => Get("Configuration.Structure", "Retromind creates three folders: GOG, itch.io and Lokal.");
    public static string ConfigurationLegacy => Get("Configuration.Legacy", "Existing archives remain in their current locations until migration.");
    public static string ConfigurationLimited => Get("Configuration.Limited", "Safe removal is unavailable on this drive.");
    public static string ConfigurationImport => Get("Configuration.Import", "Copy packages into the relevant folder, then register them using Add in the game archive.");
    public static string ItchCleanupRemove => Get("ItchCleanup.Remove", "Automatically remove superseded itch.io packages after successful archiving");
    public static string ItchCleanupTitle => Get("ItchCleanup.Title", "itch.io archive packages");
    public static string ItchCleanupSafety => Get("ItchCleanup.Safety", "Older packages are removed only when a newer release is conclusively verified.");
    public static string Download => Get("Download", "Download…");
    public static string Add => Get("Add", "Add…");
    public static string SearchItchProductUpdates => Get("ItchUpdates.SearchProduct", "Check for itch.io updates");
    public static string CheckItchUpdates => Get("ItchUpdates.Menu", "itch.io (check only)");
    public static string DownloadItchUpdates => Get("ItchUpdates.DownloadMenu", "itch.io (check and download)");
    public static string DownloadItchProductUpdates => Get("ItchUpdates.DownloadProduct", "Check and download archive updates");
    public static string DownloadDetectedItchUpdate => Get("ItchUpdates.DownloadDetected", "Download detected archive update…");
    public static string CheckGogUpdates => Get("ItchUpdates.GogMenu", "GOG (check and download)");
    public static string Check => Get("Check", "Check local archive");
    public static string Source => Get("Source", "Source");
    public static string Updates => Get("Updates", "Updates");
    public static string ImportGog => Get("ImportGog", "Import existing GOG installers");
    public static string ImportItch => Get("ImportItch", "Import existing itch.io packages");
    public static string CheckGog => Get("CheckGog", "Check GOG installer contents");
    public static string RecoverGog => Get("RecoverGog", "Recover GOG archive");
    public static string ReviewGogCleanup => Get("ReviewGogCleanup", "Recheck GOG cleanup status");
    public static string ConfigureItch => Get("ConfigureItch", "Choose or reconnect itch.io archive");
    public static string SetupFromInstallation => Get("InstallHint.Setup", "Set up game archive…");
    public static string KeepInstallerPrompt => Get("InstallHint.GogTitle", "Want to keep the installer for later?");
    public static string KeepPackagePrompt => Get("InstallHint.ItchTitle", "Want to keep the game package for later?");
    public static string KeepInstallerDescription => Get("InstallHint.GogText", "Save it in the game archive to install this game again without downloading it.");
    public static string KeepPackageDescription => Get("InstallHint.ItchText", "Save the package in the game archive to install this game again without downloading it.");
    public static string InstallSetupFailed => Get("InstallHint.Failed", "The archive could not be set up. You can still install the game.");
    public static string SearchUnrecordedFiles => Get("FileSearch.Title", "Find unrecorded files");
    public static string SearchUnrecordedAgain => Get("FileSearch.Again", "Search again");
    public static string ShowIgnoredFiles => Get("FileSearch.ShowIgnored", "Show ignored files");
    public static string FileSearchLimits => Get("FileSearch.Limits", "Locations that could not be checked");
    public static string Packages => Get("Packages", "Archived packages");
    public static string EditVersion => Get("EditVersion", "Display version");
    public static string SaveVersion => Get("SaveVersion", "Save version");
    public static string VersionHint => Get("VersionHint", "Leave empty to reset");
    public static string EditItchAssociation => Get("EditItchAssociation", "Edit provider association…");
    public static string InstallItch => Get("InstallItch", "Install offline…");
    public static string Empty => Get("Empty", "No archived products match.");
}
