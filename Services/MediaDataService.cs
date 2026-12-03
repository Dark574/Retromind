using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources; 

namespace Retromind.Services;

/// <summary>
/// Manages the persistence of the media library tree.
/// Handles loading, saving, and backup restoration of the JSON database.
/// </summary>
public class MediaDataService
{
    private const string FileName = "retromind_tree.json";
    private const string BackupFileName = "retromind_tree.bak";
    private const string TempFileName = "retromind_tree.tmp";

    // Store in writable DataRoot (AppImage-safe)
    private string FilePath => Path.Combine(AppPaths.DataRoot, FileName);
    private string BackupPath => Path.Combine(AppPaths.DataRoot, BackupFileName);
    private string TempPath => Path.Combine(AppPaths.DataRoot, TempFileName);

    // Serialize library IO to avoid concurrent temp/backup/replace races.
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    
    /// <summary>
    /// Serializes the given nodes to JSON using the library serializer options.
    /// Call this on a snapshot to avoid cross-thread collection access.
    /// </summary>
    public string Serialize(ObservableCollection<MediaNode> nodes)
    {
        var options = CreateSerializerOptions();
        return JsonSerializer.Serialize(nodes, options);
    }

    /// <summary>
    /// Creates a detached snapshot of the library tree.
    /// This should be called on the UI thread to avoid cross-thread access.
    /// </summary>
    public ObservableCollection<MediaNode> CreateSnapshot(ObservableCollection<MediaNode> nodes)
    {
        var snapshot = new ObservableCollection<MediaNode>();
        if (nodes == null) return snapshot;

        foreach (var node in nodes)
            snapshot.Add(CloneNode(node));

        return snapshot;
    }

    /// <summary>
    /// Saves a pre-serialized JSON snapshot to disk asynchronously using
    /// the same atomic write strategy as SaveAsync.
    /// </summary>
    public async Task SaveJsonAsync(string json)
    {
        if (json == null) throw new ArgumentNullException(nameof(json));

        await _ioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(AppPaths.DataRoot);

            // 1) Write to temp first
            await WriteTemporaryLibraryAsync(json).ConfigureAwait(false);

            // 2) Backup current file (best effort)
            if (File.Exists(FilePath))
            {
                try
                {
                    File.Copy(FilePath, BackupPath, overwrite: true);
                }
                catch
                {
                    // best effort
                }
            }

            // 3) Atomic replace
            File.Move(TempPath, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[MediaDataService] Save failed: {ex.Message}");

            // Cleanup temp file if something went wrong
            try
            {
                if (File.Exists(TempPath)) File.Delete(TempPath);
            }
            catch
            {
                // ignore
            }

            // Optional: Try to restore backup if the main file got lost during the move
            try
            {
                if (!File.Exists(FilePath) && File.Exists(BackupPath))
                {
                    File.Copy(BackupPath, FilePath, overwrite: true);
                }
            }
            catch
            {
                // ignore
            }

            // The caller must know that persistence failed. In particular, the
            // library tracker may only clear its dirty state after a successful write.
            throw;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    /// <summary>
    /// Validates and restores a serialized library through the normal atomic write gate.
    /// </summary>
    public async Task RestoreJsonAsync(string json)
    {
        ValidateSerializedLibrary(json);
        await SaveJsonAsync(json).ConfigureAwait(false);
    }

    internal async Task RestoreWithSettingsAsync(string json, Func<Task> restoreSettings)
    {
        ValidateSerializedLibrary(json);
        await _ioGate.WaitAsync().ConfigureAwait(false);
        var rollbackPath = FilePath + $".{Guid.NewGuid():N}.rollback";
        var retainRollback = false;
        try
        {
            Directory.CreateDirectory(AppPaths.DataRoot);
            var hadLibrary = File.Exists(FilePath);
            if (hadLibrary)
                File.Copy(FilePath, rollbackPath);

            await WriteTemporaryLibraryAsync(json).ConfigureAwait(false);
            File.Move(TempPath, FilePath, overwrite: true);
            try
            {
                await restoreSettings().ConfigureAwait(false);
            }
            catch (Exception restoreFailure)
            {
                try
                {
                    if (hadLibrary)
                        File.Move(rollbackPath, FilePath, overwrite: true);
                    else
                        File.Delete(FilePath);
                }
                catch (Exception rollbackFailure)
                {
                    retainRollback = true;
                    throw new AggregateException("The metadata restore failed and the previous library could not be restored.",
                        restoreFailure, rollbackFailure);
                }
                throw;
            }

            if (hadLibrary)
            {
                try { File.Move(rollbackPath, BackupPath, overwrite: true); }
                catch (IOException) { retainRollback = true; }
                catch (UnauthorizedAccessException) { retainRollback = true; }
            }
        }
        finally
        {
            TryDeleteRestoreFile(TempPath);
            if (!retainRollback)
                TryDeleteRestoreFile(rollbackPath);
            _ioGate.Release();
        }
    }

    private static void TryDeleteRestoreFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task WriteTemporaryLibraryAsync(string json)
    {
        await using var file = new FileStream(TempPath, FileMode.Create, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous);
        await using var writer = new StreamWriter(file);
        await writer.WriteAsync(json).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
        file.Flush(flushToDisk: true);
    }

    internal static void ValidateSerializedLibrary(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new JsonException("The serialized library is empty.");

        var roots = JsonSerializer.Deserialize<ObservableCollection<MediaNode>>(json)
            ?? throw new JsonException("The serialized library contains null instead of a media tree.");

        ValidateLibraryStructure(roots);
    }

    /// <summary>
    /// Loads the library from disk. 
    /// Attempts to load the main file first, then falls back to the backup if corruption is detected.
    /// </summary>
    /// <returns>The media tree, or a new empty tree when no persisted library exists yet.</returns>
    /// <exception cref="LibraryLoadException">
    /// Thrown when persisted library data exists but neither the primary file nor its backup can be loaded.
    /// </exception>
    public async Task<ObservableCollection<MediaNode>> LoadAsync()
    {
        await _ioGate.WaitAsync().ConfigureAwait(false);
        Exception? primaryError = null;
        Exception? backupError = null;
        try
        {
            Directory.CreateDirectory(AppPaths.DataRoot);

            // Cleanup stale temp file (e.g. after crash during SaveAsync)
            try
            {
                if (File.Exists(TempPath))
                    File.Delete(TempPath);
            }
            catch
            {
                // ignore
            }

            ObservableCollection<MediaNode>? result = null;
            var mainFileExists = PathEntryExists(FilePath);

            // 1. Try loading the main file
            if (mainFileExists)
            {
                try
                {
                    result = await LoadFromFileAsync(FilePath).ConfigureAwait(false);
                }
                catch (JsonException ex)
                {
                    primaryError = ex;
                    Console.Error.WriteLine($"[MediaDataService] CRITICAL: Main DB corrupt: {ex.Message}");

                    // Quarantine the corrupt file for manual inspection
                    try
                    {
                        var corruptPath = FilePath + ".corrupt-" + DateTime.Now.Ticks;
                        File.Move(FilePath, corruptPath, overwrite: true);
                    }
                    catch
                    {
                        // ignore
                    }
                }
                catch (Exception ex)
                {
                    primaryError = ex;
                    Console.Error.WriteLine($"[MediaDataService] General Load Error: {ex.Message}");
                }
            }

            if (result != null)
                return result;

            // 2. If main file failed or didn't exist, try backup
            var backupFileExists = PathEntryExists(BackupPath);
            if (backupFileExists)
            {
                Console.WriteLine("[MediaDataService] Attempting to restore from backup...");
                try
                {
                    result = await LoadFromFileAsync(BackupPath).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    backupError = ex;
                    Console.Error.WriteLine($"[MediaDataService] Failed to load backup: {ex.Message}");
                }
            }

            if (result != null)
                return result;

            // No files means a legitimate first start. Existing but unreadable or
            // invalid files must never be treated as an authoritative empty library.
            if (!mainFileExists && !backupFileExists)
                return new ObservableCollection<MediaNode>();

            throw new LibraryLoadException(primaryError, backupError);
        }
        catch (LibraryLoadException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new LibraryLoadException(
                primaryError ?? ex,
                primaryError != null ? backupError ?? ex : backupError);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private static async Task<ObservableCollection<MediaNode>> LoadFromFileAsync(string path)
    {
        using var stream = File.OpenRead(path);
        var roots = await JsonSerializer.DeserializeAsync<ObservableCollection<MediaNode>>(stream)
                        .ConfigureAwait(false)
                    ?? throw new JsonException($"Library file '{path}' contains null instead of a media tree.");

        ValidateLibraryStructure(roots);
        return roots;
    }

    private static void ValidateLibraryStructure(ObservableCollection<MediaNode> roots)
    {
        for (var nodeIndex = 0; nodeIndex < roots.Count; nodeIndex++)
            ValidateNode(roots[nodeIndex], $"$[{nodeIndex}]");
    }

    private static void ValidateNode(MediaNode? node, string path)
    {
        if (node == null)
            throw InvalidNull(path);

        if (node.Assets == null)
            throw InvalidNull($"{path}.Assets");
        for (var assetIndex = 0; assetIndex < node.Assets.Count; assetIndex++)
        {
            if (node.Assets[assetIndex] == null)
                throw InvalidNull($"{path}.Assets[{assetIndex}]");
        }

        if (node.Items == null)
            throw InvalidNull($"{path}.Items");
        for (var itemIndex = 0; itemIndex < node.Items.Count; itemIndex++)
            ValidateItem(node.Items[itemIndex], $"{path}.Items[{itemIndex}]");

        if (node.Children == null)
            throw InvalidNull($"{path}.Children");
        for (var childIndex = 0; childIndex < node.Children.Count; childIndex++)
            ValidateNode(node.Children[childIndex], $"{path}.Children[{childIndex}]");

        ValidateDictionaryValues(node.EnvironmentOverrides, $"{path}.EnvironmentOverrides");
        ValidateOptionalList(node.NativeWrappersOverride, $"{path}.NativeWrappersOverride");
    }

    private static void ValidateItem(MediaItem? item, string path)
    {
        if (item == null)
            throw InvalidNull(path);

        if (item.Assets == null)
            throw InvalidNull($"{path}.Assets");
        for (var assetIndex = 0; assetIndex < item.Assets.Count; assetIndex++)
        {
            if (item.Assets[assetIndex] == null)
                throw InvalidNull($"{path}.Assets[{assetIndex}]");
        }

        if (item.Files == null)
            throw InvalidNull($"{path}.Files");
        for (var fileIndex = 0; fileIndex < item.Files.Count; fileIndex++)
        {
            var file = item.Files[fileIndex];
            if (file == null)
                throw InvalidNull($"{path}.Files[{fileIndex}]");
            if (file.Path == null)
                throw InvalidNull($"{path}.Files[{fileIndex}].Path");
        }

        if (item.Tags == null)
            throw InvalidNull($"{path}.Tags");
        for (var tagIndex = 0; tagIndex < item.Tags.Count; tagIndex++)
        {
            if (item.Tags[tagIndex] == null)
                throw InvalidNull($"{path}.Tags[{tagIndex}]");
        }

        if (item.CustomFields == null)
            throw InvalidNull($"{path}.CustomFields");
        ValidateDictionaryValues(item.CustomFields, $"{path}.CustomFields");

        if (item.EnvironmentOverrides == null)
            throw InvalidNull($"{path}.EnvironmentOverrides");
        ValidateDictionaryValues(item.EnvironmentOverrides, $"{path}.EnvironmentOverrides");

        ValidateOptionalList(item.NativeWrappersOverride, $"{path}.NativeWrappersOverride");
        ValidateOptionalList(item.GogDlcInstallations, $"{path}.GogDlcInstallations");
    }

    private static void ValidateDictionaryValues(
        Dictionary<string, string>? values,
        string path)
    {
        if (values == null)
            return;

        foreach (var pair in values)
        {
            if (pair.Value == null)
                throw InvalidNull($"{path}[{JsonSerializer.Serialize(pair.Key)}]");
        }
    }

    private static void ValidateOptionalList<T>(IReadOnlyList<T>? values, string path)
        where T : class
    {
        if (values == null)
            return;

        for (var index = 0; index < values.Count; index++)
        {
            if (values[index] == null)
                throw InvalidNull($"{path}[{index}]");
        }
    }

    private static JsonException InvalidNull(string path) =>
        new($"Library member '{path}' must not be null.");

    private static bool PathEntryExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static MediaNode CloneNode(MediaNode node)
    {
        var clone = new MediaNode
        {
            Id = node.Id,
            Name = node.Name,
            IsExpanded = node.IsExpanded,
            RandomizeCovers = node.RandomizeCovers,
            RandomizeMusic = node.RandomizeMusic,
            AutoProtectNewChildren = node.AutoProtectNewChildren,
            DefaultEmulatorId = node.DefaultEmulatorId,
            GameSystemId = node.GameSystemId,
            ThemePath = node.ThemePath,
            Description = node.Description,
            SystemPreviewThemeId = node.SystemPreviewThemeId,
            LogoFallbackEnabled = node.LogoFallbackEnabled,
            WallpaperFallbackEnabled = node.WallpaperFallbackEnabled,
            VideoFallbackEnabled = node.VideoFallbackEnabled,
            MarqueeFallbackEnabled = node.MarqueeFallbackEnabled,
            NativeWrappersOverride = CloneWrappers(node.NativeWrappersOverride),
            EnvironmentOverrides = CloneEnvironmentOverridesOrNull(node.EnvironmentOverrides)
        };

        var assets = new ObservableCollection<MediaAsset>();
        if (node.Assets != null)
        {
            foreach (var asset in node.Assets)
                assets.Add(CloneAsset(asset));
        }
        clone.Assets = assets;

        var items = new ObservableCollection<MediaItem>();
        if (node.Items != null)
        {
            foreach (var item in node.Items)
                items.Add(CloneItem(item));
        }
        clone.Items = items;

        var children = new ObservableCollection<MediaNode>();
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                children.Add(CloneNode(child));
        }
        clone.Children = children;

        return clone;
    }

    private static MediaItem CloneItem(MediaItem item)
    {
        var clone = new MediaItem
        {
            Id = item.Id,
            Title = item.Title,
            Files = CloneFiles(item.Files),
            MediaType = item.MediaType,
            Description = item.Description,
            Developer = item.Developer,
            Publisher = item.Publisher,
            Platform = item.Platform,
            GameSystemId = item.GameSystemId,
            RetroAchievementsGame = CloneRetroAchievementsGameIdentity(
                item.RetroAchievementsGame),
            Source = item.Source,
            Genre = item.Genre,
            Series = item.Series,
            ReleaseType = item.ReleaseType,
            SortTitle = item.SortTitle,
            PlayMode = item.PlayMode,
            MaxPlayers = item.MaxPlayers,
            ReleaseDate = item.ReleaseDate,
            Rating = item.Rating,
            Status = item.Status,
            IsFavorite = item.IsFavorite,
            IsProtected = item.IsProtected,
            EmulatorId = item.EmulatorId,
            LauncherPath = item.LauncherPath,
            LauncherArgs = item.LauncherArgs,
            WorkingDirectory = item.WorkingDirectory,
            XdgConfigPath = item.XdgConfigPath,
            XdgDataPath = item.XdgDataPath,
            XdgCachePath = item.XdgCachePath,
            XdgStatePath = item.XdgStatePath,
            XdgBasePath = item.XdgBasePath,
            PrefixPath = item.PrefixPath,
            RunnerVersionId = item.RunnerVersionId,
            OverrideWatchProcess = item.OverrideWatchProcess,
            LastPlayed = item.LastPlayed,
            PlayCount = item.PlayCount,
            TotalPlayTime = item.TotalPlayTime,
            NativeWrappersOverride = CloneWrappers(item.NativeWrappersOverride),
            EnvironmentOverrides = CloneEnvironmentOverrides(item.EnvironmentOverrides),
            CustomFields = CloneEnvironmentOverrides(item.CustomFields),
            GogDlcInstallations = CloneGogDlcInstallations(item.GogDlcInstallations)
        };

        var tags = new ObservableCollection<string>();
        if (item.Tags != null)
        {
            foreach (var tag in item.Tags)
                tags.Add(tag);
        }
        clone.Tags = tags;

        var assets = new ObservableCollection<MediaAsset>();
        if (item.Assets != null)
        {
            foreach (var asset in item.Assets)
                assets.Add(CloneAsset(asset));
        }
        clone.Assets = assets;

        return clone;
    }

    private static List<GogDlcInstallationState>? CloneGogDlcInstallations(
        List<GogDlcInstallationState>? installations)
    {
        if (installations == null || installations.Count == 0)
            return null;

        return installations
            .Select(static installation => new GogDlcInstallationState
            {
                ProductId = installation.ProductId,
                Title = installation.Title,
                Platform = installation.Platform,
                Incomplete = installation.Incomplete,
                InstalledVersion = installation.InstalledVersion,
                InstalledInstallerSignature = installation.InstalledInstallerSignature,
                InstalledProviderSignature = installation.InstalledProviderSignature
            })
            .ToList();
    }

    private static RetroAchievementsGameIdentity? CloneRetroAchievementsGameIdentity(
        RetroAchievementsGameIdentity? identity)
    {
        if (identity == null)
            return null;

        return new RetroAchievementsGameIdentity
        {
            GameId = identity.GameId,
            ConsoleId = identity.ConsoleId,
            GameSystemId = identity.GameSystemId,
            Hash = identity.Hash,
            Title = identity.Title
        };
    }

    private static MediaAsset CloneAsset(MediaAsset asset)
    {
        return new MediaAsset
        {
            Id = asset.Id,
            Type = asset.Type,
            RelativePath = asset.RelativePath
        };
    }

    private static List<MediaFileRef> CloneFiles(List<MediaFileRef>? files)
    {
        var cloned = new List<MediaFileRef>();
        if (files == null) return cloned;

        foreach (var file in files)
        {
            if (file == null) continue;
            cloned.Add(new MediaFileRef
            {
                Kind = file.Kind,
                Path = file.Path,
                Label = file.Label,
                Index = file.Index
            });
        }

        return cloned;
    }

    private static List<LaunchWrapper>? CloneWrappers(List<LaunchWrapper>? wrappers)
    {
        if (wrappers == null) return null;

        var cloned = new List<LaunchWrapper>(wrappers.Count);
        foreach (var wrapper in wrappers)
        {
            if (wrapper == null) continue;
            cloned.Add(new LaunchWrapper
            {
                Path = wrapper.Path,
                Args = wrapper.Args
            });
        }

        return cloned;
    }

    private static Dictionary<string, string> CloneEnvironmentOverrides(Dictionary<string, string>? overrides)
    {
        var cloned = new Dictionary<string, string>(StringComparer.Ordinal);
        if (overrides == null) return cloned;

        foreach (var kv in overrides)
            cloned[kv.Key] = kv.Value;
        return cloned;
    }

    private static Dictionary<string, string>? CloneEnvironmentOverridesOrNull(Dictionary<string, string>? overrides)
    {
        if (overrides == null)
            return null;

        var cloned = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in overrides)
            cloned[kv.Key] = kv.Value;
        return cloned;
    }

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        return new JsonSerializerOptions
        {
            WriteIndented = true,
            IgnoreReadOnlyProperties = true
        };
    }
}
