namespace Retromind.Resources;

public static class GogArchiveStrings
{
    public static string Get(string key, string fallback) =>
        Strings.ResourceManager.GetString("GogArchive." + key, Strings.Culture) ?? fallback;

    public static string Scan => Get("Scan", "Scan archive");
    public static string ManualId => Get("ManualId", "GOG title or product ID");
    public static string Assign => Get("Assign", "Save assignment");
    public static string Clear => Get("Clear", "Clear assignment");
    public static string Installers => Get("Installers", "Installer sets");
    public static string Protected => Get("Protected", "Unverified or protected files");
    public static string Assignments => Get("Assignments", "Saved folder assignments");
    public static string AssignmentPath => Get("AssignmentPath", "Relative folder path");
    public static string LoadAssignments => Get("LoadAssignments", "Load assignments");
    public static string RestoreManifest => Get("RestoreManifest", "Restore previous manifest");
    public static string Packages => Get("Packages", "Package receipts");
    public static string AdoptSelected => Get("AdoptSelected", "Verify and take over selected set");
    public static string AdoptBulk => Get("AdoptBulk", "Verify and take over confirmed scope");
    public static string LoadReceipts => Get("LoadReceipts", "Load package receipts");
    public static string FindRecovery => Get("FindRecovery", "Find recovery proposals");
    public static string RecoverSelected => Get("RecoverSelected", "Restore selected assignments");
    public static string Overview => Get("Overview", "Archive overview");
    public static string InventoryActions => Get("InventoryActions", "Inventory and management");
    public static string ReloadOverview => Get("ReloadOverview", "Reload overview");
    public static string CheckUpdates => Get("CheckUpdates", "Check for installer updates");
    public static string CheckProductOffer => Get("CheckProductOffer", "Check selected GOG offer");
    public static string IntegrityNote => Get("IntegrityNote", "The overview uses saved receipts. File integrity has not been rechecked.");
    public static string SearchTitles => Get("SearchTitles", "Find a game by title");
    public static string AnyStatus => Get("AnyStatus", "All statuses");
    public static string AnyPlatform => Get("AnyPlatform", "All platforms");
    public static string AnyLanguage => Get("AnyLanguage", "All languages");
    public static string MetadataProblems => Get("MetadataProblems", "Metadata problems");
}
