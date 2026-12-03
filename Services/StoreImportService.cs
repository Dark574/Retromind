using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services;

/// <summary>
/// Service responsible for importing installed Steam games.
/// </summary>
public class StoreImportService
{
    private readonly AppSettings _settings;

    // --- Configuration ---

    // Known default paths for Steam libraries on Linux.
    private readonly string[] _steamPathSuffixes = 
    {
        Path.Combine(".steam", "steam", "steamapps"),
        Path.Combine(".local", "share", "Steam", "steamapps"),
        Path.Combine(".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam", "steamapps")
    };

    [Flags]
    private enum SteamAppState : uint
    {
        Uninstalled = 1,
        FullyInstalled = 4,
        FilesMissing = 32,
        SharedOnly = 64,
        FilesCorrupt = 128,
        Uninstalling = 2048
    }

    public StoreImportService(AppSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>
    /// Scans known Steam library folders for installed games.
    /// Filters out common runtime/tool entries (Proton, Steamworks).
    /// </summary>
    public async Task<List<MediaItem>> ImportSteamGamesAsync(
        string? manualLibraryPath = null,
        ICollection<string>? discoveredSteamAppsPaths = null)
    {
        return await Task.Run(async () =>
        {
            var results = new List<MediaItem>();
            
            var libraryPaths = await GetSteamLibraryPathsAsync(manualLibraryPath);
            if (libraryPaths.Count == 0)
            {
                Debug.WriteLine("[StoreImport] No Steam library found.");
                return results;
            }

            if (discoveredSteamAppsPaths != null)
            {
                foreach (var path in libraryPaths)
                    discoveredSteamAppsPaths.Add(path);
            }

            var seenAppIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var libraryPath in libraryPaths)
            {
                string[] acfFiles;
                try
                {
                    // Steam uses appmanifest_*.acf files for installed games
                    acfFiles = Directory.GetFiles(libraryPath, "appmanifest_*.acf");
                }
                catch (DirectoryNotFoundException)
                {
                    // Removable volumes can disappear between discovery and enumeration.
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine($"[StoreImport] Error scanning a Steam folder: {ex.GetType().Name}");
                    continue;
                }

                foreach (var file in acfFiles)
                {
                    var (item, appId) = await ParseSteamAcfFileAsync(file);
                    if (item != null && !string.IsNullOrWhiteSpace(appId) && seenAppIds.Add(appId))
                        results.Add(item);
                }
            }

            return results;
        });
    }

    private async Task<List<string>> GetSteamLibraryPathsAsync(string? manualLibraryPath)
    {
        var paths = new HashSet<string>(FileSystemPathIdentity.Comparer);

        var manualSteamApps = ResolveSteamAppsPath(manualLibraryPath);
        if (!string.IsNullOrWhiteSpace(manualSteamApps) && Directory.Exists(manualSteamApps))
            paths.Add(Path.GetFullPath(manualSteamApps));

        if (_settings.SteamLibraryPaths is { Count: > 0 })
        {
            foreach (var storedPath in _settings.SteamLibraryPaths)
            {
                var resolved = ResolveSteamAppsPath(storedPath);
                if (!string.IsNullOrWhiteSpace(resolved) && Directory.Exists(resolved))
                    paths.Add(Path.GetFullPath(resolved));
            }
        }

        foreach (var steamAppsPath in GetSteamAppsCandidatePaths())
        {
            if (Directory.Exists(steamAppsPath))
            {
                paths.Add(Path.GetFullPath(steamAppsPath));
            }
        }

        // Read libraryfolders.vdf for additional libraries (new + old formats).
        foreach (var steamAppsPath in paths.ToList())
        {
            var vdfPath = Path.Combine(steamAppsPath, "libraryfolders.vdf");
            if (!File.Exists(vdfPath)) continue;

            List<string> libraryRoots;
            try
            {
                libraryRoots = await ParseSteamLibraryFoldersAsync(vdfPath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Debug.WriteLine($"[StoreImport] Error reading a Steam library list: {ex.GetType().Name}");
                continue;
            }
            foreach (var root in libraryRoots)
            {
                if (ResolveSteamAppsPath(root) is { } steamApps)
                    paths.Add(steamApps);
            }
        }

        return paths.ToList();
    }

    private IEnumerable<string> GetSteamAppsCandidatePaths()
    {
        foreach (var home in GetHomeCandidates())
        {
            foreach (var suffix in _steamPathSuffixes)
                yield return Path.Combine(home, suffix);
        }
    }

    private static string? ResolveSteamAppsPath(string? inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
            return null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(inputPath);
        }
        catch (ArgumentException)
        {
            return null;
        }
        if (!Directory.Exists(fullPath))
            return null;

        var name = Path.GetFileName(fullPath);
        if (string.Equals(name, "steamapps", StringComparison.OrdinalIgnoreCase))
            return fullPath;

        var candidate = Path.Combine(fullPath, "steamapps");
        if (Directory.Exists(candidate))
            return candidate;

        if (string.Equals(name, "common", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Directory.GetParent(fullPath)?.FullName;
            if (!string.IsNullOrWhiteSpace(parent) &&
                string.Equals(Path.GetFileName(parent), "steamapps", StringComparison.OrdinalIgnoreCase))
            {
                return parent;
            }
        }

        try
        {
            if (Directory.GetFiles(fullPath, "appmanifest_*.acf").Length > 0)
                return fullPath;
        }
        catch
        {
            // Ignore invalid or inaccessible folders.
        }

        return null;
    }

    private IEnumerable<string> GetHomeCandidates()
    {
        var currentHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(currentHome))
            yield return currentHome;

        if (!ShouldAddRealHomeFallback())
            yield break;

        var realHome = EnvironmentPathHelper.TryGetRealUserHomePath();
        if (string.IsNullOrWhiteSpace(realHome))
            yield break;

        if (!FileSystemPathIdentity.Equals(currentHome, realHome))
            yield return realHome;
    }

    private bool ShouldAddRealHomeFallback()
    {
        if (!_settings.UsePortableHomeInAppImage)
            return false;

        var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
        var appDir = Environment.GetEnvironmentVariable("APPDIR");
        return !string.IsNullOrWhiteSpace(appImage) || !string.IsNullOrWhiteSpace(appDir);
    }

    private static async Task<List<string>> ParseSteamLibraryFoldersAsync(string vdfPath)
    {
        var entries = await ReadSteamMetadataAsync(vdfPath);
        return (FindUnique(entries, "libraryfolders")?.Children ?? [])
            .Where(entry => entry.Key.Length != 0 && entry.Key.All(char.IsAsciiDigit))
            .Select(entry => entry.Value ?? (entry.Children is { } children ? FindUnique(children, "path")?.Value : null))
            .OfType<string>()
            .Where(Path.IsPathFullyQualified)
            .Distinct(FileSystemPathIdentity.Comparer)
            .ToList();
    }

    /// <summary>
    /// Parses a single Steam ACF manifest file.
    /// </summary>
    private static async Task<(MediaItem? Item, string? AppId)> ParseSteamAcfFileAsync(string filePath)
    {
        try
        {
            const string prefix = "appmanifest_";
            var fileId = Path.GetFileNameWithoutExtension(filePath)[prefix.Length..];
            var metadata = await ReadSteamMetadataAsync(filePath);
            if (FindUnique(metadata, "AppState")?.Children is not { } state ||
                !TryReadId(fileId, out var expected) ||
                !TryReadId(FindUnique(state, "appid")?.Value, out var actual) ||
                expected != actual ||
                FindUnique(state, "name")?.Value is not { } name || string.IsNullOrWhiteSpace(name) ||
                !IsInstalled(state, Path.GetDirectoryName(filePath)!))
                return (null, null);
            var appId = actual.ToString(CultureInfo.InvariantCulture);

            // Filter internal tools
            if (name.Contains("Steamworks Common Redist") || 
                name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase))
            {
                return (null, null);
            }

            return (new MediaItem
            {
                Title = name,
                // Use the steam command to launch the game (Steam will handle the URL argument).
                Files = new List<MediaFileRef>
                {
                    new()
                    {
                        Kind = MediaFileKind.Absolute,
                        Path = "steam",
                        Index = 1,
                        Label = "Steam"
                    }
                },
                LauncherArgs = $"steam://rungameid/{appId}",
                MediaType = MediaType.Command,
                Description = "Imported from Steam",
                Developer = "Valve / Steam",
                CustomFields = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [CustomFieldKeyHelper.StoreProviderId] = StoreProviderBadgeHelper.SteamProviderId,
                    [CustomFieldKeyHelper.StoreGameId] = appId
                }
            }, appId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            Debug.WriteLine($"[StoreImport] Skipping Steam manifest: {ex.GetType().Name}");
            return (null, null);
        }
    }

    private static bool IsInstalled(IReadOnlyList<SteamKeyValue> state, string steamApps)
    {
        if (!uint.TryParse(FindUnique(state, "StateFlags")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var flags) ||
            FindUnique(state, "installdir")?.Value is not { } directory ||
            string.IsNullOrWhiteSpace(directory) || directory is "." or ".." || directory.IndexOfAny(['/', '\\', '\0', ':']) >= 0)
            return false;

        // Steam can update or validate a game while retaining the FullyInstalled bit.
        // A first download has no fully installed payload, even when its folder already exists.
        const SteamAppState unusable = SteamAppState.Uninstalled | SteamAppState.FilesMissing |
            SteamAppState.SharedOnly | SteamAppState.FilesCorrupt | SteamAppState.Uninstalling;
        var appState = (SteamAppState)flags;
        return (appState & SteamAppState.FullyInstalled) != 0 && (appState & unusable) == 0 &&
               Directory.Exists(Path.Combine(steamApps, "common", directory));
    }

    private static bool TryReadId(string? value, out uint id) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id != 0;

    private static SteamKeyValue? FindUnique(IReadOnlyList<SteamKeyValue> entries, string key)
    {
        SteamKeyValue? match = null;
        foreach (var entry in entries)
        {
            if (!entry.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                continue;
            if (match != null)
                return null;
            match = entry;
        }
        return match;
    }

    private static async Task<IReadOnlyList<SteamKeyValue>> ReadSteamMetadataAsync(string path)
    {
        if (OperatingSystem.IsLinux() && !LinuxFileSystemHelper.IsRegularFile(path))
            throw new IOException("Steam metadata is not a regular file.");
        return new SteamKeyValues(await File.ReadAllTextAsync(path)).Read();
    }
}
