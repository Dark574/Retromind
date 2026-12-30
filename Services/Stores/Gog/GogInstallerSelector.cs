using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;

namespace Retromind.Services.Stores.Gog;

internal static class GogInstallerSelector
{
    internal static ImmutableArray<GogInstallPlatform> SupportedPlatforms { get; } =
        [GogInstallPlatform.Linux, GogInstallPlatform.Windows];

    internal static string OsName(GogInstallPlatform platform) =>
        platform == GogInstallPlatform.Linux ? "linux" : "windows";

    internal static IReadOnlyList<GogInstallPlatform> AvailablePlatforms(JsonElement product)
    {
        var systems = Installers(product)
            .Where(HasInstallerFiles)
            .Select(group => GogJsonValueReader.ReadString(group, "os"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return SupportedPlatforms.Where(platform => systems.Contains(OsName(platform))).ToArray();
    }

    /// <summary>
    /// The selected group borrows the product's JsonDocument. Consume it before disposing the document.
    /// A single link qualifies the group. The caller validates all parts of the winning group.
    /// </summary>
    internal static bool TrySelect(JsonElement product, GogInstallPlatform platform, out JsonElement installer,
        string? language = null)
    {
        installer = default;
        var requested = GogInstallerFingerprint.NormalizeOptionalLanguage(language);
        var os = OsName(platform);
        var bestRank = 0;
        foreach (var group in Installers(product))
        {
            if (!string.Equals(GogJsonValueReader.ReadString(group, "os"), os, StringComparison.OrdinalIgnoreCase))
                continue;

            var candidate = GogInstallerFingerprint.NormalizeOptionalLanguage(GogJsonValueReader.ReadString(group, "language"));
            if (requested != null && candidate != requested && candidate != "neutral")
                continue;
            if (!HasInstallerFiles(group))
                continue;

            // Keep the first group at each rank. Continue inspecting later entries
            // so malformed elements still surface even after a preferred match.
            var preferred = requested == null ? candidate is "en" or "en-us" : candidate == requested;
            var rank = preferred ? 2 : 1;
            if (rank <= bestRank)
                continue;

            installer = group;
            bestRank = rank;
        }

        return bestRank > 0;
    }

    private static IEnumerable<JsonElement> Installers(JsonElement product) =>
        product.TryGetProperty("downloads", out var downloads) && downloads.ValueKind == JsonValueKind.Object &&
        downloads.TryGetProperty("installers", out var installers) && installers.ValueKind == JsonValueKind.Array
            ? installers.EnumerateArray()
            : [];

    private static bool HasInstallerFiles(JsonElement group) =>
        group.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array &&
        files.EnumerateArray().Any(file => !string.IsNullOrWhiteSpace(GogJsonValueReader.ReadString(file, "downlink")));
}
