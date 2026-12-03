using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores;

namespace Retromind.Services;

/// <summary>
/// Resolves the media path passed to a launcher and creates optional multi-disc playlists.
/// </summary>
public sealed class LaunchPlaylistService
{
    private readonly string _libraryRootPath;
    private readonly IErrorService _errorService;
    private readonly Action<Stream, IReadOnlyList<string>> _writePlaylist;

    public LaunchPlaylistService(string libraryRootPath, IErrorService errorService)
        : this(libraryRootPath, errorService, WritePlaylist)
    {
    }

    internal LaunchPlaylistService(string libraryRootPath, IErrorService errorService,
        Action<Stream, IReadOnlyList<string>> writePlaylist)
    {
        _libraryRootPath = libraryRootPath ?? throw new ArgumentNullException(nameof(libraryRootPath));
        _errorService = errorService ?? throw new ArgumentNullException(nameof(errorService));
        _writePlaylist = writePlaylist ?? throw new ArgumentNullException(nameof(writePlaylist));
    }

    public string? ResolveLaunchFilePath(
        MediaItem item,
        List<string>? nodePath,
        bool usePlaylistForMultiDisc)
    {
        if (!UsesPlaylist(item, nodePath, usePlaylistForMultiDisc))
            return item.GetPrimaryLaunchPath();

        // Missing references can arrive from malformed persisted data. In that case the
        // primary-disc selection is ambiguous, so do not invent a different launch target.
        var primary = item.Files.Exists(file => file == null) ? null : item.GetPrimaryLaunchPath();
        // A malformed primary path cannot provide a safe fallback either.
        if (!IsValidEntry(primary))
            primary = null;

        var playlistPath = CreateOrUpdatePlaylist(item, nodePath!, primary);
        return string.IsNullOrWhiteSpace(playlistPath) ? primary : playlistPath;
    }

    internal static bool UsesPlaylist(MediaItem item, List<string>? nodePath, bool usePlaylistForMultiDisc) =>
        usePlaylistForMultiDisc && item.Files is { Count: > 1 } && nodePath is { Count: > 0 };

    internal static string? GetPlannedPlaylistPath(MediaItem item, List<string> nodePath, string libraryRootPath) =>
        item.Files.TrueForAll(file => ResolvePlaylistEntry(file) != null)
            ? BuildPlaylistPath(item, nodePath, libraryRootPath)
            : null;

    private static string BuildPlaylistPath(MediaItem item, List<string> nodePath, string libraryRootPath)
    {
        var nodeFolder = PathHelper.ResolveNodeFolder(nodePath, libraryRootPath);
        var id = item.Id ?? string.Empty;
        const string encodedPrefix = "~retromind-id-";
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || id.StartsWith(encodedPrefix, StringComparison.Ordinal) ||
            id.Any(c => c is '/' or '\\' || char.IsControl(c) || char.IsSurrogate(c)) || Encoding.UTF8.GetByteCount(id) > 100)
            id = encodedPrefix + Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(id.AsSpan()))).ToLowerInvariant();
        return Path.GetFullPath(Path.Combine(nodeFolder, "Playlists", $"{id}_{SanitizeForFilename(item.Title)}.m3u"));
    }

    private static string? ResolvePlaylistEntry(MediaFileRef? file)
    {
        if (file == null || !IsValidEntry(file.Path))
            return null;
        var resolved = file.Kind switch
        {
            MediaFileKind.Absolute => file.Path,
            MediaFileKind.LibraryRelative => AppPaths.ResolveDataPathInsideRootOrEmpty(file.Path),
            _ => null
        };
        return IsValidEntry(resolved) ? resolved : null;
    }

    private string? CreateOrUpdatePlaylist(MediaItem item, List<string> nodePath, string? primary)
    {
        string? fullPath = null;
        string? temporaryPath = null;
        StoreDirectoryDeletionHelper.DirectoryIdentity directory = default;
        LinuxFileSystemHelper.EntryIdentity? temporaryEntry = null;
        var operation = "ResolveDiscs";
        var context = new Dictionary<string, string>
        {
            ["ItemId"] = item.Id,
            ["DiscCount"] = item.Files.Count.ToString(CultureInfo.InvariantCulture),
            ["FallbackToPrimary"] = (primary != null).ToString()
        };
        Exception? failure = null;
        try
        {
            var ordered = new List<MediaFileRef>(item.Files);
            if (ordered.Exists(file => file == null))
                throw new InvalidDataException("A configured disc reference is missing.");

            ordered.Sort(static (left, right) =>
            {
                var leftIndex = left.Index ?? int.MaxValue;
                var rightIndex = right.Index ?? int.MaxValue;
                var comparison = leftIndex.CompareTo(rightIndex);
                if (comparison != 0)
                    return comparison;

                comparison = string.Compare(left.Label, right.Label, StringComparison.OrdinalIgnoreCase);
                return comparison != 0
                    ? comparison
                    : string.Compare(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);
            });

            var lines = new List<string>(ordered.Count);
            foreach (var file in ordered)
            {
                var resolved = ResolvePlaylistEntry(file);
                if (resolved == null)
                {
                    context["DiscPath"] = file.Path;
                    context["DiscKind"] = file.Kind.ToString();
                    throw new InvalidDataException("A configured disc has an empty, invalid, or unresolvable playlist path.");
                }

                lines.Add(resolved);
            }

            operation = "CreateDirectory";
            fullPath = BuildPlaylistPath(item, nodePath, _libraryRootPath);
            var playlistsFolder = Path.GetDirectoryName(fullPath)!;
            if (!StoreMutationSafety.Contains(Path.GetFullPath(_libraryRootPath), playlistsFolder))
                throw new IOException($"The playlist directory is outside the library: '{playlistsFolder}'.");
            directory = StoreDirectoryDeletionHelper.PrepareDirectory(playlistsFolder);
            operation = "PublishPlaylist";
            var original = StoreDirectoryDeletionHelper.ReadRegularChild(directory, fullPath);

            operation = "WritePlaylist";
            var candidatePath = Path.Combine(playlistsFolder, $".retromind-{Guid.NewGuid():N}.tmp");
            directory.Verify();
            using (var stream = new FileStream(candidatePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryPath = candidatePath;
                temporaryEntry = StoreDirectoryDeletionHelper.ReadRegularChild(directory, temporaryPath, singleLink: true);
                _writePlaylist(stream, lines);
                stream.Flush(flushToDisk: true);
            }

            // Same-directory rename publishes only a complete file; never truncate the old playlist.
            operation = "PublishPlaylist";
            if (temporaryEntry == null || StoreDirectoryDeletionHelper.ReadRegularChild(directory, temporaryPath, singleLink: true) != temporaryEntry ||
                StoreDirectoryDeletionHelper.ReadRegularChild(directory, fullPath) != original || !LinuxFileSystemHelper.TryRename(temporaryPath, fullPath))
                throw new IOException($"The playlist path changed during publication: '{fullPath}'.");
            temporaryPath = null;
            return fullPath;
        }
        catch (Exception ex)
        {
            failure = ex;
            return null;
        }
        finally
        {
            if (temporaryPath != null)
            {
                try
                {
                    if (StoreDirectoryDeletionHelper.ReadRegularChild(directory, temporaryPath, singleLink: true) != temporaryEntry)
                        throw new IOException("The temporary playlist entry changed.");
                    File.Delete(temporaryPath);
                }
                catch (Exception ex)
                {
                    // Retain the original failure and report cleanup only as context on that report.
                    context["TemporaryPath"] = temporaryPath;
                    context["CleanupFailure"] = ex.GetType().Name;
                }
            }

            if (failure != null)
            {
                context["Operation"] = operation;
                if (fullPath != null)
                    context["PlaylistPath"] = fullPath;
                try
                {
                    _errorService.Report(new ErrorReport("Launcher.PlaylistCreationFailed", ErrorSeverity.Warning,
                        nameof(LaunchPlaylistService),
                        primary != null
                            ? "The multi-disc playlist could not be created. Launching the primary file instead; any previous playlist is not used."
                            : "The multi-disc playlist could not be created and no valid primary launch path is available.",
                        failure, Context: context));
                }
                catch
                {
                    // Diagnostic output must not change the launch fallback or prevent cleanup.
                }
            }
        }
    }

    private static bool IsValidEntry(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.IndexOfAny(['\r', '\n', '\0']) < 0;

    private static void WritePlaylist(Stream stream, IReadOnlyList<string> lines)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(false, true), leaveOpen: true);
        foreach (var line in lines)
            writer.WriteLine(line);
    }

    private static string SanitizeForFilename(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "Unknown";

        var sanitized = input.Replace(' ', '_');

        foreach (var character in Path.GetInvalidFileNameChars())
            sanitized = sanitized.Replace(character.ToString(), string.Empty);

        while (sanitized.Contains("__", StringComparison.Ordinal))
            sanitized = sanitized.Replace("__", "_", StringComparison.Ordinal);

        const int maxLength = 80;
        return sanitized.Length > maxLength ? sanitized[..maxLength] : sanitized;
    }
}
