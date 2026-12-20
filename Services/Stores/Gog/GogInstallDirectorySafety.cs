using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

internal enum GogInstallDirectoryStatus
{
    NewDirectory,
    EmptyDirectory,
    OwnedDirectory,
    InvalidPath,
    DangerousPath,
    SymbolicLink,
    UnreadableDirectory,
    UnownedDirectory
}

internal readonly record struct GogInstallDirectoryAssessment(
    GogInstallDirectoryStatus Status,
    string FullPath)
{
    public bool IsAllowed => Status is
        GogInstallDirectoryStatus.NewDirectory or
        GogInstallDirectoryStatus.EmptyDirectory or
        GogInstallDirectoryStatus.OwnedDirectory;
}

/// <summary>
/// Owns the safety contract for GOG install directories. A non-empty directory
/// is considered Retromind-managed only when its marker matches the current item.
/// </summary>
internal static class GogInstallDirectorySafety
{
    public const string MarkerFileName = ".retromind-install.json";

    public static GogInstallDirectoryAssessment Assess(
        string? installPath,
        MediaItem item,
        bool rejectSymbolicLinks)
    {
        if (string.IsNullOrWhiteSpace(installPath))
            return new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.InvalidPath, string.Empty);

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(installPath);
        }
        catch
        {
            return new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.InvalidPath, installPath);
        }

        if (IsDangerousPath(fullPath))
            return new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.DangerousPath, fullPath);

        try
        {
            // Path.GetFullPath is only a lexical normalization. Check every existing
            // component as well so an ancestor link cannot redirect the operation.
            if (ContainsSymbolicLinkInPath(fullPath))
                return new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.SymbolicLink, fullPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] Could not inspect install path '{fullPath}': {ex.Message}");
            return new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.UnreadableDirectory, fullPath);
        }

        if (File.Exists(fullPath))
            return new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.InvalidPath, fullPath);

        if (!Directory.Exists(fullPath))
            return new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.NewDirectory, fullPath);

        try
        {
            if (rejectSymbolicLinks && ContainsSymbolicLink(fullPath))
            {
                return new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.SymbolicLink, fullPath);
            }

            using var entries = Directory.EnumerateFileSystemEntries(fullPath).GetEnumerator();
            if (!entries.MoveNext())
                return new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.EmptyDirectory, fullPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] Could not inspect install directory '{fullPath}': {ex.Message}");
            return new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.UnreadableDirectory, fullPath);
        }

        return HasOwnershipMarker(fullPath, item)
            ? new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.OwnedDirectory, fullPath)
            : new GogInstallDirectoryAssessment(GogInstallDirectoryStatus.UnownedDirectory, fullPath);
    }

    public static bool HasOwnershipMarker(string fullPath, MediaItem item) => ReadOwnedMarker(fullPath, item) != null;

    public static bool IsIncomplete(string fullPath, MediaItem item) => ReadOwnedMarker(fullPath, item)?.Incomplete == true;

    private static InstallMarker? ReadOwnedMarker(string fullPath, MediaItem item)
    {
        var markerPath = Path.Combine(fullPath, MarkerFileName);
        InstallMarker? marker;
        try
        {
            if (ContainsSymbolicLinkInPath(markerPath) ||
                LinuxFileSystemHelper.ReadEntryIdentity(markerPath, out var links) is not { IsRegularFile: true } file ||
                links != 1 || LinuxFileSystemHelper.ReadEntryIdentity(fullPath)?.MountId != file.MountId)
                return null;
            var json = File.ReadAllText(markerPath);
            marker = JsonSerializer.Deserialize<InstallMarker>(json);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Warning] Failed to read install marker at '{markerPath}': {ex.Message}");
            return null;
        }

        if (marker == null ||
            !string.Equals(marker.ProviderId, StoreProviderIds.Gog, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreGameId, out var gameId) ||
            !string.Equals(marker.StoreGameId, gameId, StringComparison.Ordinal))
        {
            Debug.WriteLine($"[Warning] Install marker StoreGameId mismatch: expected '{gameId}', got '{marker.StoreGameId}'.");
            return null;
        }

        if (!string.Equals(marker.MediaItemId, item.Id, StringComparison.Ordinal))
        {
            Debug.WriteLine($"[Warning] Install marker MediaItemId mismatch: expected '{item.Id}', got '{marker.MediaItemId}'.");
            return null;
        }

        return marker;
    }

    public static void WriteMarker(string installPath, MediaItem item, bool incomplete = false,
        StoreDirectoryDeletionHelper.DirectoryIdentity? expected = null)
    {
        if (string.IsNullOrWhiteSpace(installPath))
            throw new ArgumentException("Install path is required.", nameof(installPath));

        if (!item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreGameId, out var gameId) ||
            string.IsNullOrWhiteSpace(gameId))
        {
            throw new InvalidOperationException("The media item has no GOG game ID.");
        }

        var fullPath = Path.GetFullPath(installPath);
        if (ContainsSymbolicLinkInPath(fullPath))
            throw new IOException($"The GOG install directory contains a symbolic link: '{fullPath}'.");
        if (expected == null)
            Directory.CreateDirectory(fullPath);
        var root = expected ?? StoreDirectoryDeletionHelper.CaptureDirectory(fullPath);
        if (!FileSystemPathIdentity.Equals(root.Path, Path.TrimEndingDirectorySeparator(fullPath)))
            throw new IOException($"The GOG install directory changed: '{fullPath}'.");
        root.Verify();

        var marker = new InstallMarker(
            ProviderId: StoreProviderIds.Gog,
            StoreGameId: gameId,
            MediaItemId: item.Id,
            Incomplete: incomplete);
        var markerPath = Path.Combine(fullPath, MarkerFileName);
        var original = LinuxFileSystemHelper.ReadEntryIdentity(markerPath);
        if (original != null && !HasOwnershipMarker(fullPath, item))
            throw new IOException($"The GOG ownership marker changed: '{markerPath}'.");
        var json = JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true });
        var temporaryPath = markerPath + $".tmp-{Guid.NewGuid():N}";
        LinuxFileSystemHelper.EntryIdentity? temporary = null;
        try
        {
            root.Verify();
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporary = LinuxFileSystemHelper.ReadEntryIdentity(temporaryPath);
                using var writer = new StreamWriter(stream, Encoding.UTF8);
                writer.Write(json);
            }
            root.Verify();
            if (temporary == null || LinuxFileSystemHelper.ReadEntryIdentity(temporaryPath, out var count) != temporary || count != 1 ||
                LinuxFileSystemHelper.ReadEntryIdentity(markerPath) != original ||
                (original != null && !HasOwnershipMarker(fullPath, item)) ||
                !LinuxFileSystemHelper.TryRename(temporaryPath, markerPath))
                throw new IOException($"The GOG ownership marker could not be published: '{markerPath}'.");
            temporary = null;
        }
        finally
        {
            if (temporary != null)
            {
                try
                {
                    root.Verify();
                    if (LinuxFileSystemHelper.ReadEntryIdentity(temporaryPath) == temporary)
                        File.Delete(temporaryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine($"[GOG] Could not discard an unpublished marker: {ex.Message}");
                }
            }
        }
    }

    internal static StoreDirectoryDeletionHelper.DirectoryIdentity CaptureDlcInstallDirectory(MediaItem item,
        string gameId, string requestedPath, CancellationToken ct)
    {
        if (GogMediaItemStateHelper.TryGetGameId(item) != gameId ||
            !GogInstallPathHelper.TryResolveStoredPath(item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath), out var path) ||
            !FileSystemPathIdentity.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(Path.GetFullPath(requestedPath))) ||
            Assess(path, item, rejectSymbolicLinks: false).Status != GogInstallDirectoryStatus.OwnedDirectory ||
            IsIncomplete(path, item))
            throw new IOException($"GOG DLC installation requires a reachable, fully installed game with a matching ownership marker: '{requestedPath}'.");

        var install = StoreMutationSafety.CaptureInstallDirectory(path, removeRoot: false);
        var launch = item.GetPrimaryLaunchPath();
        if (string.IsNullOrWhiteSpace(launch) || !Path.IsPathFullyQualified(launch) ||
            !FileSystemPathIdentity.Equals(Path.GetFullPath(launch), launch) ||
            !StoreMutationSafety.Contains(install.Path, launch))
            throw new IOException($"The GOG launch file '{launch}' does not belong to the registered game directory '{install.Path}'.");

        GogLinuxInstallTree.Inspect(install, ct).RequireSingleLinks();
        if (!LinuxFileSystemHelper.IsRegularFile(launch))
            throw new IOException($"The GOG launch file is missing or unsafe: '{launch}'.");
        install.Verify();
        return install;
    }

    /// <summary>
    /// Verifies that a non-managed directory is an existing GOG offline installation
    /// for the selected game and that the item's current launch file belongs to it.
    /// This is the ownership evidence used by the explicit legacy-link workflow.
    /// </summary>
    public static bool CanAdoptLegacyInstall(
        string installPath,
        MediaItem item,
        string storeGameId)
    {
        if (string.IsNullOrWhiteSpace(installPath) ||
            item == null ||
            string.IsNullOrWhiteSpace(storeGameId))
        {
            return false;
        }

        var launchPath = item.GetPrimaryLaunchPath();
        if (string.IsNullOrWhiteSpace(launchPath) || !File.Exists(launchPath))
            return false;

        string fullInstallPath;
        string fullLaunchPath;
        try
        {
            fullInstallPath = Path.GetFullPath(installPath);
            fullLaunchPath = Path.GetFullPath(launchPath);
        }
        catch
        {
            return false;
        }

        if (!IsPathEqualToOrBelow(fullLaunchPath, fullInstallPath))
            return false;

        // A pre-existing marker is ownership evidence for another managed state.
        // The legacy workflow may claim only genuinely unmarked offline installs.
        if (File.Exists(Path.Combine(fullInstallPath, MarkerFileName)))
            return false;

        var expectedFileName = $"goggame-{storeGameId.Trim()}.info";
        string? metadataPath;
        try
        {
            var rootMetadataPath = Path.Combine(fullInstallPath, expectedFileName);
            metadataPath = File.Exists(rootMetadataPath)
                ? rootMetadataPath
                : null;

            // Native Linux offline installers keep their GOG metadata below
            // <install root>/game while start.sh remains in the install root.
            // Require that launcher layout before accepting the nested file so
            // a walk from a game binary cannot incorrectly adopt only /game.
            if (metadataPath == null &&
                File.Exists(Path.Combine(fullInstallPath, "start.sh")))
            {
                var linuxMetadataPath = Path.Combine(fullInstallPath, "game", expectedFileName);
                if (File.Exists(linuxMetadataPath))
                    metadataPath = linuxMetadataPath;
            }
        }
        catch
        {
            return false;
        }

        if (metadataPath != null)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
                if (!document.RootElement.TryGetProperty("gameId", out var gameIdElement) ||
                    gameIdElement.ValueKind != JsonValueKind.String ||
                    !string.Equals(gameIdElement.GetString(), storeGameId.Trim(), StringComparison.Ordinal))
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }
        }
        else if (!MatchesLegacyLinuxGameInfo(fullInstallPath, storeGameId.Trim()))
        {
            return false;
        }

        var assessment = Assess(fullInstallPath, item, rejectSymbolicLinks: true);
        return assessment.Status == GogInstallDirectoryStatus.UnownedDirectory;
    }

    private static bool MatchesLegacyLinuxGameInfo(string installPath, string storeGameId) =>
        ReadLegacyLinuxGameInfo(installPath, storeGameId) != null;

    internal static string? ReadInstalledVersion(string installPath, string storeGameId, GogInstallPlatform platform)
    {
        if (!GogInstallService.IsArchiveProductId(storeGameId)) return null;
        if (platform == GogInstallPlatform.Linux && ReadLegacyLinuxGameInfo(installPath, storeGameId) is { } info)
            return ValidVersion(info.Version);
        try
        {
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(installPath);
            var name = $"goggame-{storeGameId}.info";
            var path = Path.Combine(directory.Path, name);
            if (StoreDirectoryDeletionHelper.ReadRegularChild(directory, path, singleLink: true) is not { } entry)
                return null;
            using var stream = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
            if (stream.Length > 1024 * 1024) return null;
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("gameId", out var id) ||
                id.ValueKind != JsonValueKind.String || id.GetString() != storeGameId ||
                !document.RootElement.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.String)
                return null;
            return ValidVersion(version.GetString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string? ValidVersion(string? version) =>
        version is { Length: > 0 and <= 256 } && !version.Any(char.IsControl) &&
        !string.IsNullOrWhiteSpace(version) ? version.Trim() : null;

    private static (string Version, string Language)? ReadLegacyLinuxGameInfo(string installPath, string storeGameId)
    {
        if (!storeGameId.All(char.IsAsciiDigit) ||
            !File.Exists(Path.Combine(installPath, "start.sh")) ||
            !File.Exists(Path.Combine(installPath, "support", "gog_com.shlib")) ||
            !Directory.Exists(Path.Combine(installPath, "game")))
            return null;

        try
        {
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(installPath);
            var path = Path.Combine(installPath, "gameinfo");
            if (StoreDirectoryDeletionHelper.ReadRegularChild(directory, path, singleLink: true) is not { } entry)
                return null;
            using var stream = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
            if (stream.Length > 4096)
                return null;
            using var reader = new StreamReader(stream);
            reader.ReadLine(); // Title.
            var version = reader.ReadLine();
            reader.ReadLine(); // Build identifier, distinct from the version.
            var language = reader.ReadLine();
            var firstId = reader.ReadLine();
            var secondId = reader.ReadLine();
            return firstId == storeGameId && secondId == storeGameId ? (version ?? "", language ?? "") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static bool IsDangerousPath(string fullPath) =>
        StoreInstallPathSafety.IsDangerousInstallPath(fullPath);

    /// <summary>
    /// Checks the target and every existing ancestor component for symbolic links.
    /// This closes the gap left by lexical path normalization, which does not resolve links.
    /// </summary>
    public static bool ContainsSymbolicLinkInPath(string path)
        => StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path);

    /// <summary>
    /// Deletes a directory tree without following symbolic links contained in it.
    /// The root and its ancestor path must not contain symbolic links.
    /// </summary>
    public static void DeleteDirectoryTreeWithoutFollowingLinks(
        string directoryPath,
        CancellationToken ct = default)
        => StoreDirectoryDeletionHelper.DeleteDirectoryTreeWithoutFollowingLinks(directoryPath, ct);

    private static bool ContainsSymbolicLink(string rootPath)
    {
        var pending = new Stack<string>();
        pending.Push(rootPath);

        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (IsSymbolicLink(entry))
                    return true;

                if (Directory.Exists(entry))
                    pending.Push(entry);
            }
        }

        return false;
    }

    private static bool IsSymbolicLink(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsPathEqualToOrBelow(string path, string potentialParent)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var fullPath = Path.GetFullPath(path);
        var fullParent = Path.GetFullPath(potentialParent);
        if (string.Equals(fullPath, fullParent, comparison))
            return true;

        var parentWithSeparator = fullParent.EndsWith(Path.DirectorySeparatorChar)
            ? fullParent
            : fullParent + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(parentWithSeparator, comparison);
    }

    private sealed record InstallMarker(
        string ProviderId,
        string StoreGameId,
        string MediaItemId,
        bool Incomplete = false);
}
