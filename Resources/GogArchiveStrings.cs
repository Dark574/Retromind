namespace Retromind.Resources;

public static class GogArchiveStrings
{
    public static string Get(string key, string fallback) =>
        Strings.ResourceManager.GetString("GogArchive." + key, Strings.Culture) ?? fallback;

    public static string Scan => Get("Scan", "Scan archive");
    public static string ManualId => Get("ManualId", "GOG title or product ID");
    public static string Assign => Get("Assign", "Assign for this session");
    public static string Clear => Get("Clear", "Clear assignment");
    public static string Installers => Get("Installers", "Installer sets");
    public static string Protected => Get("Protected", "Unverified or protected files");
}
