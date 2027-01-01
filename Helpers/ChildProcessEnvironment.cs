using System;
using System.Diagnostics;

namespace Retromind.Helpers;

internal static class ChildProcessEnvironment
{
    private const string GogSecret = "RETROMIND_GOG_CLIENT_SECRET";
    private const string ScraperPassword = "RETROMIND_SCREENSCRAPER_DEVELOPER_PASSWORD";

    // Drop the inherited snapshot before any launch-specific overrides.
    internal static void RemoveInheritedCredentials(ProcessStartInfo startInfo)
    {
        startInfo.Environment.Remove(GogSecret);
        startInfo.Environment.Remove(ScraperPassword);
    }

    // A later merge may include a copy of the parent environment. Independent
    // values configured for this launch still participate in normal precedence.
    internal static bool IsCopiedCredential(string key, string? value) =>
        key is GogSecret or ScraperPassword &&
        string.Equals(value, Environment.GetEnvironmentVariable(key), StringComparison.Ordinal);
}
