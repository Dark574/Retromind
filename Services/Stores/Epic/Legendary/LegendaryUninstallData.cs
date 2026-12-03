using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Epic.Legendary;

internal sealed record LegendaryUninstallRegistration(
    string AppName, string InstallPath, string Version, string Platform, bool IsDlc,
    string? EglGuid, IReadOnlySet<string> InstallTags)
{
    internal bool Matches(LegendaryUninstallRegistration other) =>
        AppName == other.AppName && InstallPath == other.InstallPath && Version == other.Version &&
        Platform == other.Platform && IsDlc == other.IsDlc && EglGuid == other.EglGuid &&
        InstallTags.SetEquals(other.InstallTags);
}

internal sealed record LegendaryUninstallManifest(string Path, string Hash);

internal static class LegendaryUninstallData
{
    internal static Dictionary<string, LegendaryUninstallRegistration> ReadRegistry(string configDirectory)
    {
        using var document = ReadDocument(Path.Combine(configDirectory, "installed.json"));
        var result = new Dictionary<string, LegendaryUninstallRegistration>(StringComparer.Ordinal);
        foreach (var member in document.RootElement.EnumerateObject())
        {
            var registration = ReadRegistration(member.Value);
            if (member.Name != registration.AppName || !result.TryAdd(member.Name, registration))
                throw new JsonException("Ambiguous Legendary registration.");
        }
        return result;
    }

    internal static LegendaryUninstallRegistration ReadRegistration(JsonElement element)
    {
        var name = RequiredString(element, "app_name");
        var path = RequiredString(element, "install_path");
        var version = RequiredString(element, "version");
        var platform = OptionalString(element, "platform") ?? "Windows";
        var isDlc = element.TryGetProperty("is_dlc", out var dlc) && dlc.GetBoolean();
        var guid = OptionalString(element, "egl_guid");
        var tags = element.TryGetProperty("install_tags", out var rawTags)
            ? ReadTags(rawTags)
            : new HashSet<string>(StringComparer.Ordinal);
        return new LegendaryUninstallRegistration(name, path, version, platform, isDlc,
            string.IsNullOrEmpty(guid) ? null : guid, tags);
    }

    // Legendary's installed.json has no parent field. The pinned backend joins its cached
    // main-game catalog ID to the DLC's metadata.mainGameItem.id when uninstalling a base game.
    internal static string[] GetRelatedDlcs(string configDirectory, string appName,
        IReadOnlyDictionary<string, LegendaryUninstallRegistration> registry, CancellationToken ct)
    {
        var metadata = Path.Combine(configDirectory, "metadata");
        if (StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(metadata))
            throw new IOException("The Legendary metadata directory contains a symbolic link.");
        var catalog = new Dictionary<string, (string? Id, string? Parent)>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(metadata))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var document = ReadDocument(path);
                var entry = document.RootElement;
                var name = OptionalString(entry, "app_name");
                if (name == null || !registry.ContainsKey(name))
                    continue;

                var data = entry.GetProperty("metadata");
                var parent = data.TryGetProperty("mainGameItem", out var main)
                    ? RequiredString(main, "id")
                    : null;
                if (!catalog.TryAdd(name, (OptionalString(data, "id"), parent)))
                    throw new IOException("Ambiguous local Legendary DLC metadata.");
            }
            catch (JsonException)
            {
                // An invalid metadata file cannot supply an association. Missing required
                // records are rejected below, as are non-regular or redirected cache files.
            }
        }

        if (!catalog.TryGetValue(appName, out var gameMetadata) || string.IsNullOrWhiteSpace(gameMetadata.Id) ||
            gameMetadata.Parent != null)
            throw new IOException("Legendary cannot verify the selected base game's catalog identity.");
        var result = new List<string>();
        foreach (var app in registry.Values)
        {
            // Legendary may fetch absent metadata during a main-game uninstall, even with cached assets.
            // A raw is_dlc=false flag alone cannot rule out an implicit cascade.
            if (!catalog.TryGetValue(app.AppName, out var child) || (app.IsDlc && child.Parent == null))
                throw new IOException("Legendary cannot establish which game owns an installed DLC.");
            if (child.Parent == null || child.Parent != gameMetadata.Id)
                continue;

            // The main uninstall follows the cached catalog even if the installed entry
            // incorrectly claims this app is a base game. Never run either command in that case.
            if (!app.IsDlc)
                throw new IOException("Legendary has inconsistent DLC registration and catalog metadata.");
            result.Add(app.AppName);
        }
        return result.Order(StringComparer.Ordinal).ToArray();
    }

    internal static LegendaryUninstallManifest CaptureManifest(string configDirectory,
        LegendaryUninstallRegistration game)
    {
        var directory = Path.Combine(configDirectory, "manifests");
        // Matches the versioned Windows filename and fallback in Legendary 0.21.1.
        var local = Path.Combine(directory, ManifestName($"{game.AppName}_{game.Platform}_{game.Version}"));
        if (LinuxFileSystemHelper.ReadEntryIdentity(local) == null)
            local = Path.Combine(directory, ManifestName($"{game.AppName}_{game.Version}"));
        using var file = OpenRegularFile(local);
        return new LegendaryUninstallManifest(local, Convert.ToHexString(SHA256.HashData(file)));

        static string ManifestName(string name) =>
            string.Concat(name.Where(character => !"<>:\"/\\|?*".Contains(character))) + ".manifest";
    }

    internal static HashSet<string> ReadTags(JsonElement tags) =>
        tags.EnumerateArray().Select(tag => tag.GetString() ?? throw new JsonException("Invalid install tag."))
            .ToHashSet(StringComparer.Ordinal);

    internal static string RequiredString(JsonElement element, string property) =>
        OptionalString(element, property) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new JsonException($"Legendary did not report {property}.");

    private static string? OptionalString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.GetString() : null;

    private static JsonDocument ReadDocument(string path)
    {
        using var file = OpenRegularFile(path);
        return JsonDocument.Parse(file);
    }

    private static FileStream OpenRegularFile(string path)
    {
        if (StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path) ||
            !LinuxFileSystemHelper.IsRegularFile(path))
            throw new IOException("A local Legendary data file is unavailable or is not a regular file.");
        return File.OpenRead(path);
    }
}
