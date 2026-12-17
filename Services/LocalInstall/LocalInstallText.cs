using Retromind.Resources;

namespace Retromind.Services.LocalInstall;

internal static class LocalInstallText
{
    internal static string Get(string key, string fallback) =>
        Strings.ResourceManager.GetString("LocalInstall." + key, Strings.Culture) ?? fallback;
}
