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
    internal const string FileName = "retromind_tree.json";
    private const string BackupFileName = "retromind_tree.bak";
    private const string TempFileName = "retromind_tree.tmp";

    // Store in writable DataRoot (AppImage-safe)
    private string FilePath => Path.Combine(AppPaths.DataRoot, FileName);
    private string BackupPath => Path.Combine(AppPaths.DataRoot, BackupFileName);
    private string TempPath => Path.Combine(AppPaths.DataRoot, TempFileName);

    // Serialize library IO to avoid concurrent temp/backup/replace races.
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private LibraryLoadException? _loadFailure;
    private bool _loaded;
    private bool _loadedFromBackup;
    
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
        => CreateSnapshot(nodes, null);

    internal ObservableCollection<MediaNode> CreateSnapshot(ObservableCollection<MediaNode> nodes, ShelfLibraryEdit? shelfEdit)
    {
        var snapshot = new ObservableCollection<MediaNode>();
        if (nodes == null) return snapshot;

        foreach (var node in nodes)
            snapshot.Add(CloneNode(node, shelfEdit));

        return snapshot;
    }

    /// <summary>
    /// Saves a pre-serialized JSON snapshot to disk asynchronously using
    /// the same atomic write strategy as SaveAsync.
    /// </summary>
    public Task SaveJsonAsync(string json) => SaveJsonCoreAsync(json, restoring: false);

    internal Task SaveArtworkEditAsync(string json) => SaveJsonCoreAsync(json, restoring: false, preserveArtworkReferences: true);

    /// <summary>
    /// Validates and restores a serialized library through the normal atomic write gate.
    /// </summary>
    public Task RestoreJsonAsync(string json)
    {
        ValidateSerializedLibrary(json);
        return SaveJsonCoreAsync(json, restoring: true);
    }

    private async Task SaveJsonCoreAsync(string json, bool restoring, bool preserveArtworkReferences = false)
    {
        ArgumentNullException.ThrowIfNull(json);
        await _ioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            MetadataRestoreTransaction.RequireNoPending(AppPaths.DataRoot);
            Directory.CreateDirectory(AppPaths.DataRoot);
            if (!restoring)
            {
                if (_loadFailure != null)
                    throw _loadFailure;
                if (!_loaded)
                    await VerifyExistingLibraryAsync().ConfigureAwait(false);
            }

            try
            {
                MetadataFileStorage.PrepareTemporaryPath(TempPath);
                await MetadataFileStorage.WriteNewAsync(TempPath, json).ConfigureAwait(false);
                if (!restoring && !_loadedFromBackup)
                    MetadataFileStorage.TryPublishCopy(FilePath, BackupPath);

                if (preserveArtworkReferences)
                    PublishArtworkEdit();
                else
                {
                    MetadataFileStorage.Publish(TempPath, FilePath);
                    LinuxFileSystemHelper.FlushDirectory(Path.GetDirectoryName(FilePath)!);
                }
                _loadFailure = null;
                _loaded = true;
                _loadedFromBackup = false;
            }
            finally
            {
                MetadataFileStorage.TryDeleteTemporaryFile(TempPath);
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private void PublishArtworkEdit()
    {
        var primary = FilePath;
        var directory = Path.GetDirectoryName(primary)!;
        var rollback = MetadataFileStorage.Exists(primary) ? primary + "." + Guid.NewGuid().ToString("N") + ".rollback" : null;
        var retainRecovery = false;
        try
        {
            if (rollback != null)
                MetadataFileStorage.CopyNew(primary, rollback);
            MetadataFileStorage.Publish(TempPath, primary);
            try
            {
                LinuxFileSystemHelper.FlushDirectory(directory);
            }
            catch (IOException writeFailure)
            {
                try
                {
                    if (rollback != null)
                        MetadataFileStorage.Publish(rollback, primary);
                    else
                        File.Delete(primary);
                    LinuxFileSystemHelper.FlushDirectory(directory);
                }
                catch (Exception recoveryFailure) when (recoveryFailure is IOException or UnauthorizedAccessException)
                {
                    retainRecovery = true;
                    throw new ArtworkLibraryRecoveryException(writeFailure, recoveryFailure);
                }
                throw;
            }
        }
        finally
        {
            if (!retainRecovery && rollback != null)
                MetadataFileStorage.TryDeleteTemporaryFile(rollback);
        }
    }

    private async Task VerifyExistingLibraryAsync()
    {
        try
        {
            if (MetadataFileStorage.Exists(FilePath))
                await LoadFromFileAsync(FilePath).ConfigureAwait(false);
            else if (MetadataFileStorage.Exists(BackupPath) || MetadataFileStorage.HasPreviousData(FilePath))
                throw new IOException("Load the existing library before saving it.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new LibraryLoadException(ex, null);
        }
    }

    internal async Task RestoreWithSettingsAsync(string libraryJson, string settingsJson,
        SettingsService.RestoreScope settingsRestore)
    {
        await _ioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await settingsRestore.RestoreBothAsync(libraryJson, settingsJson).ConfigureAwait(false);
            _loadFailure = null;
            _loaded = true;
            _loadedFromBackup = false;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    internal static void ValidateSerializedLibrary(string json) => _ = ReadValidatedLibrary(json);

    internal static ObservableCollection<MediaNode> ReadValidatedLibrary(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new JsonException("The serialized library is empty.");

        var roots = JsonSerializer.Deserialize<ObservableCollection<MediaNode>>(json)
            ?? throw new JsonException("The serialized library contains null instead of a media tree.");

        ValidateLibraryStructure(roots);
        return roots;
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
            MetadataRestoreTransaction.RequireNoPending(AppPaths.DataRoot);
            Directory.CreateDirectory(AppPaths.DataRoot);
            MetadataFileStorage.TryDeleteTemporaryFile(TempPath);
            MetadataFileStorage.TryDeleteTemporaryFile(MetadataFileStorage.CopyTemporaryPath(BackupPath));

            var mainFileExists = MetadataFileStorage.Exists(FilePath);
            if (mainFileExists)
            {
                try
                {
                    return AcceptLoaded(await LoadFromFileAsync(FilePath).ConfigureAwait(false));
                }
                catch (JsonException ex)
                {
                    primaryError = ex;
                    MetadataFileStorage.TryQuarantine(FilePath, ".corrupt-");
                }
                catch (Exception ex)
                {
                    primaryError = ex;
                }
            }

            var backupFileExists = MetadataFileStorage.Exists(BackupPath);
            if (backupFileExists)
            {
                try
                {
                    return AcceptLoaded(await LoadFromFileAsync(BackupPath).ConfigureAwait(false), fromBackup: true);
                }
                catch (Exception ex)
                {
                    backupError = ex;
                }
            }

            if (!mainFileExists && !backupFileExists && !MetadataFileStorage.HasPreviousData(FilePath))
                return AcceptLoaded(new ObservableCollection<MediaNode>());

            throw new LibraryLoadException(
                primaryError ?? (!backupFileExists ? new IOException("Previous library recovery files exist.") : null),
                backupError);
        }
        catch (Exception ex)
        {
            _loadFailure = ex as LibraryLoadException ??
                new LibraryLoadException(primaryError ?? ex, primaryError != null ? backupError ?? ex : backupError);
            throw _loadFailure;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private ObservableCollection<MediaNode> AcceptLoaded(ObservableCollection<MediaNode> roots, bool fromBackup = false)
    {
        _loaded = true;
        _loadedFromBackup = fromBackup;
        _loadFailure = null;
        return roots;
    }

    private static async Task<ObservableCollection<MediaNode>> LoadFromFileAsync(string path)
    {
        using var stream = MetadataFileStorage.OpenRead(path);
        var roots = await JsonSerializer.DeserializeAsync<ObservableCollection<MediaNode>>(stream)
                        .ConfigureAwait(false)
                    ?? throw new JsonException($"Library file '{path}' contains null instead of a media tree.");

        ValidateLibraryStructure(roots);
        LinuxFileSystemHelper.FlushDirectory(Path.GetDirectoryName(path)!);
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

    private static MediaNode CloneNode(MediaNode node, ShelfLibraryEdit? shelfEdit)
    {
        var clone = new MediaNode
        {
            ShelfView = node.ShelfView,
            ShelfPackaging = node.ShelfPackaging,
            ShelfBoard = node.ShelfBoard,
            ShelfPreferOriginal = node.ShelfPreferOriginal,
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
                items.Add(CloneItem(item, shelfEdit));
        }
        clone.Items = items;

        var children = new ObservableCollection<MediaNode>();
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                children.Add(CloneNode(child, shelfEdit));
        }
        clone.Children = children;

        shelfEdit?.Apply(node, clone);
        return clone;
    }

    internal static MediaItem CloneItem(MediaItem item, ShelfLibraryEdit? shelfEdit = null)
    {
        var clone = new MediaItem
        {
            ShelfPackaging = item.ShelfPackaging,
            DismissedPackagingPaths = item.DismissedPackagingPaths?.ToList(),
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
            PauseDownloadsWhilePlaying = item.PauseDownloadsWhilePlaying,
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

        shelfEdit?.Apply(item, clone);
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
                InstalledProviderSignature = installation.InstalledProviderSignature,
                InstalledLocalRevision = installation.InstalledLocalRevision,
                LocalInstallPathHash = installation.LocalInstallPathHash,
                InstallationReceipt = installation.InstallationReceipt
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
