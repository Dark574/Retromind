using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services;

/// <summary>
/// Service responsible for scanning directories and importing media files.
/// Includes logic to handle multi-disc games by grouping files into a single MediaItem.
/// </summary>
public class ImportService
{
    private static readonly Regex CueFileReferenceRegex = new(
        "^\\s*FILE\\s+(?:\"(?<quoted>[^\"]+)\"|(?<plain>.+?))\\s+\\S+\\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Recursively scans a directory for files matching the specified extensions.
    /// Handles inaccessible directories gracefully and optimizes for large file counts.
    /// </summary>
    /// <param name="sourceFolder">The root directory path to scan.</param>
    /// <param name="extensions">List of file extensions to include (e.g., ".iso", "rom").</param>
    /// <param name="progress">Optional scan and preparation progress.</param>
    /// <param name="cancellationToken">Cancellation token for the import.</param>
    /// <param name="includeFilesWithoutExtension">Also include regular files without a file extension.</param>
    /// <returns>A list of created <see cref="MediaItem"/> objects.</returns>
    public Task<List<MediaItem>> ImportFromFolderAsync(
        string sourceFolder,
        string[] extensions,
        IProgress<FolderImportProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool includeFilesWithoutExtension = false)
    {
        return Task.Run(() =>
        {
            var results = new List<MediaItem>();

            // Normalize extensions: ensure they start with '.' and use a case-insensitive HashSet for O(1) lookups.
            var validExtensions = extensions
                .Select(e => e.Trim())
                .Select(e => e.StartsWith(".") ? e : "." + e)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var enumOptions = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
            };

            try
            {
                var selectedFiles = new List<string>();
                long filesScanned = 0;
                var searchPattern = includeFilesWithoutExtension ? "*" : "*.*";
                foreach (var file in Directory.EnumerateFiles(sourceFolder, searchPattern, enumOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    filesScanned++;

                    var extension = Path.GetExtension(file);
                    var matches = validExtensions.Contains(extension) || (includeFilesWithoutExtension && extension.Length == 0);
                    if (matches && LinuxFileSystemHelper.IsRegularImportFile(file))
                        selectedFiles.Add(file);

                    if (filesScanned == 1 || filesScanned % 256 == 0)
                    {
                        progress?.Report(new FolderImportProgress(
                            FolderImportStage.ScanningFiles,
                            filesScanned,
                            selectedFiles.Count));
                    }
                }

                progress?.Report(new FolderImportProgress(
                    FolderImportStage.ScanningFiles,
                    filesScanned,
                    selectedFiles.Count));
                cancellationToken.ThrowIfCancellationRequested();

                selectedFiles.Sort(static (left, right) =>
                {
                    var comparison = StringComparer.OrdinalIgnoreCase.Compare(left, right);
                    return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(left, right);
                });

                var referencedCuePayloads = FindReferencedCuePayloads(
                    selectedFiles,
                    progress,
                    cancellationToken);

                // Collect launchable candidates and their explicit disc markers.
                // A CUE file is the launch descriptor; referenced BIN/IMG track files are payload only.
                var candidates = new List<FolderImportFile>(
                    capacity: Math.Min(selectedFiles.Count, 4096));

                for (var fileIndex = 0; fileIndex < selectedFiles.Count; fileIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var file = selectedFiles[fileIndex];
                    if (referencedCuePayloads.Contains(file))
                        continue;

                    var originalTitle = Path.GetFileNameWithoutExtension(file);
                    var (cleanTitle, discIndex, discLabel) =
                        MultiDiscFileNameHelper.Parse(originalTitle);
                    if (discIndex == null && !string.Equals(discLabel, "Scen", StringComparison.OrdinalIgnoreCase))
                    {
                        cleanTitle = originalTitle;
                        discLabel = null;
                    }
                    var groupingKey = MultiDiscFileNameHelper.GetGroupingKey(cleanTitle);

                    candidates.Add(new FolderImportFile(groupingKey, cleanTitle, file, discIndex, discLabel));

                    if (fileIndex == 0 || (fileIndex + 1) % 256 == 0)
                    {
                        progress?.Report(new FolderImportProgress(
                            FolderImportStage.PreparingItems,
                            filesScanned,
                            selectedFiles.Count,
                            fileIndex + 1,
                            selectedFiles.Count));
                    }
                }

                progress?.Report(new FolderImportProgress(
                    FolderImportStage.PreparingItems,
                    filesScanned,
                    selectedFiles.Count,
                    selectedFiles.Count,
                    selectedFiles.Count));
                cancellationToken.ThrowIfCancellationRequested();

                foreach (var group in GroupFolderDiscs(candidates)
                    .OrderBy(group => group.First().GroupingKey, StringComparer.OrdinalIgnoreCase))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var orderedFiles = group
                        .OrderBy(c => c.Index ?? int.MaxValue)
                        .ThenBy(c => c.Label, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(c => c.FullPath, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var groupingKey = orderedFiles[0].GroupingKey;
                    var displayTitle = orderedFiles
                        .Select(c => c.CleanTitle)
                        .FirstOrDefault(title =>
                            string.Equals(title, groupingKey, StringComparison.OrdinalIgnoreCase))
                        ?? orderedFiles[0].CleanTitle;

                    var item = new MediaItem
                    {
                        Title = displayTitle,
                        MediaType = MediaType.Native,
                        Files = orderedFiles.Select(c => new MediaFileRef
                        {
                            Kind = MediaFileKind.Absolute,
                            Path = c.FullPath,
                            Index = c.Index,
                            Label = c.Label
                        }).ToList()
                    };

                    // Ensure we always have a stable primary entry (Disc 1 / first file)
                    if (item.Files.Count > 0 && item.Files.All(f => !f.Index.HasValue))
                    {
                        item.Files[0].Index = 1;
                        item.Files[0].Label ??= "Disc 1";
                    }

                    results.Add(item);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not PlatformNotSupportedException)
            {
                Debug.WriteLine($"[ImportService] Error importing from '{sourceFolder}': {ex.Message}");
            }

            return results;
        }, cancellationToken);
    }

    private sealed record FolderImportFile(string GroupingKey, string CleanTitle, string FullPath, int? Index, string? Label);

    private static IEnumerable<IEnumerable<FolderImportFile>> GroupFolderDiscs(IEnumerable<FolderImportFile> files)
    {
        foreach (var directory in files.GroupBy(file => Path.GetDirectoryName(file.FullPath), FileSystemPathIdentity.Comparer))
        {
            foreach (var title in directory.GroupBy(file => file.GroupingKey, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var single in title.Where(file => file.Label == null))
                    yield return new[] { single };

                var marked = title.Where(file => file.Label != null).ToList();
                if (marked.Count == 0)
                    continue;

                if (HaveDistinctDiscSlots(marked))
                {
                    yield return marked;
                    continue;
                }

                // Different formats can each hold their own full edition. When the
                // numbers still collide within one format, leave those files separate.
                foreach (var format in marked.GroupBy(file => Path.GetExtension(file.FullPath), StringComparer.OrdinalIgnoreCase))
                {
                    if (HaveDistinctDiscSlots(format))
                        yield return format;
                    else
                        foreach (var file in format)
                            yield return new[] { file };
                }
            }
        }

        static bool HaveDistinctDiscSlots(IEnumerable<FolderImportFile> candidates)
        {
            var slots = new HashSet<int?>();
            return candidates.All(candidate => slots.Add(candidate.Index));
        }
    }

    private static HashSet<string> FindReferencedCuePayloads(
        List<string> selectedFiles,
        IProgress<FolderImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        var selectedPaths = selectedFiles.ToHashSet(FileSystemPathIdentity.Comparer);
        var referencedPaths = new HashSet<string>(FileSystemPathIdentity.Comparer);
        HashSet<string>? invalidatedCues = null;
        var cueCount = selectedFiles.Count(path =>
            path.EndsWith(".cue", StringComparison.OrdinalIgnoreCase));
        var processedCueCount = 0;

        foreach (var cuePath in selectedFiles.Where(path =>
                     path.EndsWith(".cue", StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var cueDirectory = Path.GetDirectoryName(cuePath) ?? string.Empty;
                using var stream = LinuxFileSystemHelper.OpenImportCue(cuePath);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var match = CueFileReferenceRegex.Match(line);
                    if (!match.Success)
                        continue;

                    var referencedName = match.Groups["quoted"].Success
                        ? match.Groups["quoted"].Value
                        : match.Groups["plain"].Value.Trim();
                    referencedName = referencedName
                        .Replace('\\', Path.DirectorySeparatorChar)
                        .Replace('/', Path.DirectorySeparatorChar);

                    var referencedPath = Path.GetFullPath(Path.Combine(cueDirectory, referencedName));
                    if (selectedPaths.Contains(referencedPath))
                        referencedPaths.Add(referencedPath);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not PlatformNotSupportedException)
            {
                // Keep malformed or unreadable regular descriptors, but not a replaced FIFO or broken link.
                if (!LinuxFileSystemHelper.IsRegularImportFile(cuePath))
                    (invalidatedCues ??= new(FileSystemPathIdentity.Comparer)).Add(cuePath);
            }

            processedCueCount++;
            progress?.Report(new FolderImportProgress(
                FolderImportStage.ReadingCueFiles,
                MatchingFileCount: selectedFiles.Count - (invalidatedCues?.Count ?? 0),
                CompletedCount: processedCueCount,
                TotalCount: cueCount));
        }

        if (invalidatedCues != null)
            selectedFiles.RemoveAll(invalidatedCues.Contains);
        return referencedPaths;
    }
}
