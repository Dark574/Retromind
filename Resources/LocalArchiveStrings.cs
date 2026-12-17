namespace Retromind.Resources;

public static class LocalArchiveStrings
{
    internal static string Get(string key) =>
        Strings.ResourceManager.GetString("LocalArchive." + key, Strings.Culture) ?? key;

    public static string Add => Get(nameof(Add));
}
