using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services;

public partial class FileManagementService
{
    public sealed record AssetImportRequest(string SourceFilePath, AssetType Type);
    internal static AssetRemoval? CaptureAssetRemoval(MediaAsset asset) =>
        AssetRemoval.Capture(asset.RelativePath, asset.Type);

    internal void RemoveUnreferencedAssets(
        IReadOnlyList<AssetRemoval> removals, IEnumerable<MediaNode> roots)
    {
        var references = CountLibraryAssetReferences(roots, excludedSubtree: null);
        foreach (var removal in removals.DistinctBy(candidate => candidate.Path, FileSystemPathIdentity.Comparer))
        {
            if (references.ContainsKey(removal.Path))
                continue;
            try
            {
                var path = RequireSafeAssetMutationPath(removal.Path);
                var file = new FileInfo(path);
                if (!file.Exists || file.Length != removal.Length || file.LastWriteTimeUtc != removal.LastWriteTimeUtc)
                    continue;
                if (removal.ReplacementPath != null)
                {
                    var replacement = new FileInfo(RequireSafeAssetMutationPath(removal.ReplacementPath));
                    if (!replacement.Exists || replacement.Length != removal.Length)
                        continue;
                }

                TryInvalidateImageCache(path);
                File.Delete(path);
            }
            catch (Exception ex)
            {
                ReportAssetFailure("FileManagement.AssetCleanupFailed", ErrorSeverity.Diagnostic,
                    "DeleteSavedAsset", removal.Type, ex, removal.Path);
            }
        }
    }

    internal static IReadOnlySet<string> GetAssetPathsOutsideCategory(IEnumerable<MediaNode> roots, MediaNode category) =>
        CountLibraryAssetReferences(roots, category).Keys.ToHashSet(FileSystemPathIdentity.Comparer);

    private static Dictionary<string, int> CountLibraryAssetReferences(IEnumerable<MediaNode> roots, MediaNode? excludedSubtree)
    {
        var items = new List<MediaItem>();
        var nodeAssets = new List<MediaAsset>();
        var pending = new Stack<MediaNode>(roots);
        var seen = new HashSet<MediaNode>(ReferenceEqualityComparer.Instance);
        while (pending.TryPop(out var node))
        {
            if (ReferenceEquals(node, excludedSubtree) || !seen.Add(node))
                continue;
            items.AddRange(node.Items);
            nodeAssets.AddRange(node.Assets);
            foreach (var child in node.Children)
                pending.Push(child);
        }
        return CountAssetPathReferences(items, nodeAssets);
    }

    internal async Task<MediaAsset> PrepareEditorAssetRenameAsync(PreparedAssetTransaction transaction,
        MediaItem item, string newTitle, List<string> nodePath, MediaAsset asset, List<AssetRemoval> removals)
    {
        string? destination = null;
        try
        {
            var original = CaptureAssetRemoval(asset);
            if (original == null)
                return asset;
            var nodeFolder = RequireSafeAssetMutationPath(ResolveNodeFolder(nodePath));
            destination = ResolveItemAssetRenameDestination(item, newTitle, nodeFolder, asset.Type, original.Path);
            if (destination == null)
                return asset;

            var renamed = new MediaAsset
            {
                Id = asset.Id,
                Type = asset.Type,
                RelativePath = Path.GetRelativePath(AppPaths.DataRoot, destination)
            };
            await CopyAssetAtomicallyAsync(original.Path, destination, asset.Type).ConfigureAwait(false);
            transaction.TrackCreatedAsset(renamed);
            removals.Add(original with { ReplacementPath = destination });
            return renamed;
        }
        catch (Exception ex)
        {
            ReportAssetFailure("FileManagement.AssetRenameFailed", ErrorSeverity.Warning,
                "PrepareEditorAssetRename", asset.Type, ex, asset.RelativePath, destination);
            return asset;
        }
    }

    /// <summary>
    /// Prepared file changes for an editor save. Until <see cref="Commit"/> is called,
    /// disposing the transaction removes copied imports and restores quarantined deletions.
    /// </summary>
    public sealed class PreparedAssetTransaction : IDisposable
    {
        private readonly FileManagementService _owner;
        private readonly List<MediaAsset> _createdAssets = new();
        private readonly List<MediaAsset> _pendingImportCleanup = new();
        private readonly List<(string OriginalPath, string QuarantinePath, AssetType Type)> _quarantinedFiles = new();
        private readonly HashSet<AssetType> _assetTypes = new();
        private readonly Dictionary<string, string> _pendingMarkers = new(FileSystemPathIdentity.Comparer);
        private readonly string _quarantineDirectory;
        private bool _completed;
        private bool _rollbackStarted;
        private bool _quarantineCreated;

        internal PreparedAssetTransaction(FileManagementService owner)
        {
            _owner = owner;
            _quarantineDirectory = Path.Combine(
                AppPaths.DataRoot,
                ".asset-transactions",
                Guid.NewGuid().ToString("N"));
        }

        public IReadOnlyList<MediaAsset> ImportedAssets => _createdAssets;

        internal string QuarantineDirectory => _quarantineDirectory;

        internal string CreateQuarantineDirectory()
        {
            var directory = RequireSafeAssetMutationPath(_quarantineDirectory);
            Directory.CreateDirectory(directory);
            _quarantineCreated = true;
            return directory;
        }

        internal void TrackCreatedAsset(MediaAsset asset)
        {
            _createdAssets.Add(asset);
            _pendingImportCleanup.Add(asset);
            _assetTypes.Add(asset.Type);
        }

        internal void ReserveScrapedPath(string destination)
        {
            var directory = RequireSafeAssetMutationPath(Path.Combine(Path.GetDirectoryName(destination)!, PendingScrapeFolder));
            Directory.CreateDirectory(directory);
            var marker = RequireSafeAssetMutationPath(Path.Combine(directory, Path.GetFileName(destination)));
            using (new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            _pendingMarkers.Add(destination, marker);
            if (OperatingSystem.IsLinux())
            {
                LinuxFileSystemHelper.FlushDirectory(directory);
                LinuxFileSystemHelper.FlushDirectory(Path.GetDirectoryName(directory)!);
            }
        }

        internal void TrackQuarantinedFile(string originalPath, string quarantinePath, AssetType type)
        {
            _quarantinedFiles.Add((originalPath, quarantinePath, type));
            _assetTypes.Add(type);
        }

        public void Commit() => Complete(raiseLibraryChanged: true, retainPendingMarkers: false);

        internal void CommitAfterLibrarySave(bool retainPendingMarkers = false) =>
            Complete(raiseLibraryChanged: false, retainPendingMarkers);

        private void Complete(bool raiseLibraryChanged, bool retainPendingMarkers)
        {
            if (_completed)
                return;
            if (_rollbackStarted)
                throw new InvalidOperationException("An asset transaction cannot be committed after rollback has started.");

            _completed = true;
            if (raiseLibraryChanged)
                _owner.RaiseLibraryChanged();
            if (!retainPendingMarkers)
                ReleaseScrapedPaths();
            TryDeleteQuarantine();
        }

        public void Rollback()
        {
            if (_completed)
                return;

            _rollbackStarted = true;
            var failures = new List<Exception>();

            // Remove imports before restoring originals, so cleanup can never delete a restored original.
            for (var i = _pendingImportCleanup.Count - 1; i >= 0; i--)
            {
                var asset = _pendingImportCleanup[i];
                try
                {
                    var createdPath = RequireSafeAssetMutationPath(asset.RelativePath);
                    if (_quarantinedFiles.Any(file => FileSystemPathIdentity.Equals(file.QuarantinePath, createdPath)))
                        throw new IOException("Import cleanup cannot delete a quarantined original.");
                    TryInvalidateImageCache(createdPath);
                    // File.Delete handles a missing file, but does not hide access errors like File.Exists.
                    File.Delete(createdPath);
                    if (_pendingMarkers.ContainsKey(createdPath) && OperatingSystem.IsLinux())
                        LinuxFileSystemHelper.FlushDirectory(Path.GetDirectoryName(createdPath)!);
                    _pendingImportCleanup.RemoveAt(i);
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                    _owner.ReportAssetFailure("FileManagement.AssetRollbackFailed", ErrorSeverity.Error,
                        "RemoveImportedAsset", asset.Type, ex, asset.RelativePath);
                }
            }

            for (var i = _quarantinedFiles.Count - 1; i >= 0; i--)
            {
                var (originalPath, quarantinePath, type) = _quarantinedFiles[i];
                try
                {
                    RequireSafeAssetMutationPath(quarantinePath);
                    RequireSafeAssetMutationPath(originalPath);
                    // An import that could not be removed may still occupy the original path. Do not restore
                    // underneath a pending cleanup step that would delete the original on a later retry.
                    if (_pendingImportCleanup.Any(asset => AppPaths.TryResolveDataPathInsideRoot(asset.RelativePath, out var path) &&
                                                          FileSystemPathIdentity.Equals(path, originalPath)))
                        continue; // The failed import cleanup was already reported; keep restoration pending.

                    var originalDirectory = Path.GetDirectoryName(originalPath);
                    if (!string.IsNullOrWhiteSpace(originalDirectory))
                        Directory.CreateDirectory(originalDirectory);

                    File.Move(quarantinePath, originalPath, overwrite: false);
                    _quarantinedFiles.RemoveAt(i);
                    TryInvalidateImageCache(originalPath);
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                    _owner.ReportAssetFailure("FileManagement.AssetRollbackFailed", ErrorSeverity.Error,
                        "RestoreQuarantinedAsset", type, ex, quarantinePath, originalPath);
                }
            }

            // An unremoved copy retains its marker across restarts.
            ReleaseScrapedPaths();
            if (failures.Count > 0)
                throw new AggregateException("Asset file rollback did not complete.", failures);

            _completed = true;
            TryDeleteQuarantine();
        }

        private void ReleaseScrapedPaths()
        {
            foreach (var (destination, marker) in _pendingMarkers.ToArray())
            {
                if (_rollbackStarted && _pendingImportCleanup.Any(asset =>
                        FileSystemPathIdentity.Equals(AppPaths.ResolveDataPathInsideRootOrEmpty(asset.RelativePath), destination)))
                    continue;

                try
                {
                    File.Delete(RequireSafeAssetMutationPath(marker));
                    _pendingMarkers.Remove(destination);
                    var directory = Path.GetDirectoryName(marker)!;
                    if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory);
                }
                catch (Exception ex)
                {
                    _owner.ReportAssetFailure("FileManagement.AssetCleanupFailed", ErrorSeverity.Diagnostic,
                        "ReleaseScrapedPath", null, ex, marker);
                }
            }
        }

        public void Dispose()
        {
            if (_completed || _rollbackStarted)
                return;

            try
            {
                Rollback();
            }
            catch
            {
                // Rollback reported each failed step. Retain its pending work and quarantine for an
                // explicit retry; Dispose must neither retry/log the same failure nor commit cleanup.
            }
        }

        private void TryDeleteQuarantine()
        {
            if (!_quarantineCreated)
                return;
            try
            {
                var safeQuarantineDirectory = RequireSafeAssetMutationPath(_quarantineDirectory);

                try
                {
                    _owner._deleteQuarantineDirectory(safeQuarantineDirectory);
                }
                catch (DirectoryNotFoundException)
                {
                    // The directory may already have been removed externally.
                }

                var parent = Path.GetDirectoryName(safeQuarantineDirectory);
                if (!string.IsNullOrWhiteSpace(parent) &&
                    Directory.Exists(parent) &&
                    !Directory.EnumerateFileSystemEntries(parent).Any())
                {
                    Directory.Delete(parent);
                }
            }
            catch (Exception ex)
            {
                // Commit or rollback is complete. Cleanup failure must not change that outcome.
                _owner.ReportAssetFailure("FileManagement.AssetCleanupFailed", ErrorSeverity.Diagnostic,
                    "DeleteQuarantine", _assetTypes.Count == 1 ? _assetTypes.Single() : null, ex, _quarantineDirectory);
            }
        }
    }

    public async Task<PreparedAssetTransaction> PrepareAssetTransactionAsync(
        object entity,
        IReadOnlyList<string> nodePathStack,
        IReadOnlyList<AssetImportRequest> imports,
        IReadOnlyList<MediaAsset> deletions,
        bool protectScrapedPaths = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(nodePathStack);
        ArgumentNullException.ThrowIfNull(imports);
        ArgumentNullException.ThrowIfNull(deletions);

        var transaction = new PreparedAssetTransaction(this);
        var operation = "ImportAsset";
        AssetType? assetType = null;
        string? sourcePath = null;
        string? destinationPath = null;

        try
        {
            foreach (var import in imports)
            {
                cancellationToken.ThrowIfCancellationRequested();
                assetType = import.Type;
                sourcePath = import.SourceFilePath;
                destinationPath = null;
                if (string.IsNullOrWhiteSpace(import.SourceFilePath) || !File.Exists(import.SourceFilePath))
                    throw new FileNotFoundException("The selected asset source file no longer exists.", import.SourceFilePath);

                destinationPath = GetAssetImportDestinationPath(import.SourceFilePath, entity, nodePathStack.ToList(), import.Type);
                var importedAsset = new MediaAsset
                {
                    Type = import.Type,
                    RelativePath = Path.GetRelativePath(AppPaths.DataRoot, destinationPath)
                };
                if (protectScrapedPaths)
                    transaction.ReserveScrapedPath(destinationPath);
                await CopyAssetAtomicallyAsync(import.SourceFilePath, destinationPath, import.Type, cancellationToken,
                        flushToDisk: protectScrapedPaths)
                    .ConfigureAwait(false);
                transaction.TrackCreatedAsset(importedAsset);
                if (protectScrapedPaths && OperatingSystem.IsLinux())
                    LinuxFileSystemHelper.FlushDirectory(Path.GetDirectoryName(destinationPath)!);
            }

            var seenDeletionPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var asset in deletions)
            {
                if (asset == null || string.IsNullOrWhiteSpace(asset.RelativePath))
                    continue;

                operation = "QuarantineDeletion";
                assetType = asset.Type;
                sourcePath = asset.RelativePath;
                destinationPath = null;
                if (!AppPaths.TryResolveDataPathForMutation(asset.RelativePath, out var originalPath))
                    throw new IOException($"Asset path cannot be deleted safely: {asset.RelativePath}");

                if (!seenDeletionPaths.Add(originalPath) || !File.Exists(originalPath))
                    continue;

                var quarantineDirectory = transaction.CreateQuarantineDirectory();
                var quarantinePath = Path.Combine(
                    quarantineDirectory,
                    $"{Guid.NewGuid():N}_{Path.GetFileName(originalPath)}");
                quarantinePath = RequireSafeAssetMutationPath(quarantinePath);
                sourcePath = originalPath;
                destinationPath = quarantinePath;

                TryInvalidateImageCache(originalPath);
                File.Move(originalPath, quarantinePath, overwrite: false);
                transaction.TrackQuarantinedFile(originalPath, quarantinePath, asset.Type);
            }

            return transaction;
        }
        catch (Exception preparationError)
        {
            if (preparationError is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                ReportAssetFailure("FileManagement.AssetImportFailed", ErrorSeverity.Error,
                    operation, assetType, preparationError, sourcePath, destinationPath);
            try
            {
                transaction.Rollback();
            }
            catch (Exception rollbackError)
            {
                throw new AggregateException(
                    "Asset changes failed and could not be rolled back completely.",
                    preparationError,
                    rollbackError);
            }

            if (preparationError is OperationCanceledException && cancellationToken.IsCancellationRequested)
                throw;
            throw new IOException("Asset changes could not be prepared.", preparationError);
        }
    }

}
