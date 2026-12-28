using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;

namespace Retromind.Services;

public enum LibraryHealthIssueKind
{
    MissingAsset,
    OrphanedAsset,
    MissingLaunchFile,
    InconsistentEntry,
    GogArchive
}

public enum LibraryHealthIssueReason
{
    AssetFileMissing,
    OrphanedAssetFile,
    LaunchFileMissing,
    EmptyAssetPath,
    InvalidAssetPath,
    DuplicateAssetReference,
    EmptyLaunchPath,
    InvalidLaunchPath,
    MissingNodeId,
    DuplicateNodeId,
    MissingItemId,
    DuplicateItemId,
    AssetFolderUnreadable,
    ArchiveFinding,
    AmbiguousPackagingImage,
    PackagingTypeMismatch
}

public sealed record LibraryHealthIssue(
    LibraryHealthIssueKind Kind,
    LibraryHealthIssueReason Reason,
    string Owner,
    string NodePath,
    string Location,
    long? SizeBytes = null)
{
    internal GogArchiveLocalFinding? ArchiveFinding { get; init; }
    internal AssetType? PackagingType { get; init; }
    internal AssetType? FolderType { get; init; }
    internal AssetType? FilenameType { get; init; }
    internal IReadOnlyList<PackagingFindingOwner> Candidates { get; init; } = [];
    internal bool HasProtectedCandidates { get; init; }
}

internal sealed record PackagingFindingOwner(string Title, string NodePath, string Id);

public sealed record LibraryHealthReport(
    IReadOnlyList<LibraryHealthIssue> Issues,
    int NodeCount,
    int ItemCount,
    int AssetReferenceCount,
    int AssetFileCount)
{
    internal GogArchiveLocalCheck? Archive { get; init; }
}

/// <summary>
/// Performs a read-only consistency check between the loaded library tree and
/// Retromind-managed asset folders, with a separate metadata check of the
/// confirmed GOG installer archive.
/// </summary>
public sealed class LibraryHealthService
{
    private static readonly AssetType[] ManagedAssetTypes = Enum.GetValues<AssetType>()
        .Where(static type => type != AssetType.Unknown)
        .ToArray();

    private readonly string _dataRoot;
    private readonly string _libraryRoot;
    private readonly StringComparer _pathComparer;
    private readonly GogArchiveManifestStore _archive;
    private readonly GogArchiveCheckStore? _checkStore;
    private readonly object _archiveCheckLock = new();
    private readonly Dictionary<GogArchiveTarget, ArchiveScan> _archiveScans = [];
    private (GogArchiveLocalCheck? Latest, GogArchiveLocalCheck? Successful) _archiveChecks;
    private long _archiveCheckRun;

    internal GogArchiveLocalCheck? LastArchiveCheck => ArchiveChecks.Latest;
    internal (GogArchiveLocalCheck? Latest, GogArchiveLocalCheck? Successful) ArchiveChecks
    {
        get { lock (_archiveCheckLock) return _archiveChecks; }
    }
    internal event Action? ArchiveChecked;

    public LibraryHealthService()
        : this(AppPaths.DataRoot, AppPaths.LibraryRoot)
    {
    }

    internal LibraryHealthService(string dataRoot, string libraryRoot, GogArchiveCheckStore? checkStore = null)
    {
        _dataRoot = Path.GetFullPath(dataRoot);
        _libraryRoot = Path.GetFullPath(libraryRoot);
        _checkStore = checkStore;
        _archive = new(checks: checkStore);
        _pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
    }

    public Task<LibraryHealthReport> ScanAsync(
        IEnumerable<MediaNode> rootNodes,
        CancellationToken cancellationToken = default,
        DownloadSettings? downloadSettings = null, bool filterProtected = false)
    {
        ArgumentNullException.ThrowIfNull(rootNodes);

        // The observable tree belongs to the UI thread. Capture only immutable
        // values here, then perform all filesystem work on a background thread.
        var snapshot = CreateSnapshot(rootNodes, filterProtected, cancellationToken);
        if (downloadSettings == null || !GogArchiveTarget.Capture(downloadSettings).IsConfirmed)
            return Task.Run(() => ScanCore(snapshot, cancellationToken), cancellationToken);
        return ScanWithArchiveAsync(snapshot, downloadSettings, cancellationToken);
    }

    private async Task<LibraryHealthReport> ScanWithArchiveAsync(LibrarySnapshot snapshot, DownloadSettings settings, CancellationToken ct)
    {
        var library = Task.Run(() => ScanCore(snapshot, ct), ct);
        var local = CheckArchiveAsync(settings, ct);
        await Task.WhenAll(library, local).ConfigureAwait(false);
        var report = await library.ConfigureAwait(false);
        var archive = await local.ConfigureAwait(false);
        return report with
        {
            Archive = archive,
            Issues = report.Issues.Concat(archive.Findings.Select(finding => new LibraryHealthIssue(
                LibraryHealthIssueKind.GogArchive, LibraryHealthIssueReason.ArchiveFinding,
                finding.Assignment?.ProductTitle ?? finding.Assignment?.ProductId ?? string.Empty,
                settings.EffectiveGogArchiveDirectory ?? GogInstallerArchive.DefaultRoot, finding.Path, finding.Size)
                { ArchiveFinding = finding })).ToArray()
        };
    }

    internal async Task<GogArchiveLocalCheck> CheckArchiveAsync(DownloadSettings settings, CancellationToken ct,
        IProgress<GogArchiveLocalProgress>? progress = null)
    {
        var target = GogArchiveTarget.Capture(settings);
        ArchiveScan scan;
        lock (_archiveCheckLock)
        {
            if (!_archiveScans.TryGetValue(target, out scan!) || scan.Result.IsCompleted || scan.Stop.IsCancellationRequested)
            {
                scan = new(_archiveCheckLock);
                if (ct.IsCancellationRequested)
                    scan.Stop.Cancel();
                var run = ++_archiveCheckRun;
                _archiveChecks.Latest = new(target, GogArchiveLocalStatus.Running, DateTimeOffset.Now, []);
                var started = scan;
                scan.Result = Task.Run(() => RunArchiveCheckAsync(settings, run, started, started.Stop.Token));
                _archiveScans[target] = scan;
            }
            scan.Followers.Add(progress);
        }

        try { return await scan.Result.WaitAsync(ct).ConfigureAwait(false); }
        finally
        {
            bool last;
            lock (_archiveCheckLock)
            {
                scan.Followers.Remove(progress);
                last = scan.Followers.Count == 0;
                if (last && _archiveScans.GetValueOrDefault(target) == scan)
                    _archiveScans.Remove(target);
            }
            if (last)
            {
                using (scan.Stop)
                {
                    if (!scan.Result.IsCompleted)
                    {
                        await scan.Stop.CancelAsync().ConfigureAwait(false);
                        try { await scan.Result.ConfigureAwait(false); }
                        catch (OperationCanceledException) when (scan.Stop.IsCancellationRequested) { }
                    }
                }
            }
        }
    }

    private sealed class ArchiveScan(object gate) : IProgress<GogArchiveLocalProgress>
    {
        internal CancellationTokenSource Stop { get; } = new();
        internal List<IProgress<GogArchiveLocalProgress>?> Followers { get; } = [];
        internal Task<GogArchiveLocalCheck> Result { get; set; } = null!;

        public void Report(GogArchiveLocalProgress value)
        {
            IProgress<GogArchiveLocalProgress>?[] followers;
            lock (gate) followers = [.. Followers];
            foreach (var follower in followers)
                follower?.Report(value);
        }
    }

    private async Task<GogArchiveLocalCheck> RunArchiveCheckAsync(DownloadSettings settings, long run, ArchiveScan scan, CancellationToken ct)
    {
        var target = GogArchiveTarget.Capture(settings);
        ArchiveChecked?.Invoke();

        try
        {
            ct.ThrowIfCancellationRequested();
            scan.Report(new(false));
            var archive = _archive.CheckLocalInventory(settings, ct, captureObservation: _checkStore != null, progress: scan);
            ct.ThrowIfCancellationRequested();
            await RecordAsync(archive).ConfigureAwait(false);
            PublishArchiveCheck(run, archive);
            return archive;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var attempt = new GogArchiveLocalCheck(target, GogArchiveLocalStatus.Cancelled, DateTimeOffset.Now, []);
            await RecordAsync(attempt).ConfigureAwait(false);
            PublishArchiveCheck(run, attempt);
            throw;
        }
        catch
        {
            var attempt = new GogArchiveLocalCheck(target, GogArchiveLocalStatus.Unavailable, DateTimeOffset.Now, []);
            await RecordAsync(attempt).ConfigureAwait(false);
            PublishArchiveCheck(run, attempt);
            throw;
        }

        Task RecordAsync(GogArchiveLocalCheck result) => _checkStore == null ? Task.CompletedTask
            : Task.Run(() =>
            {
                lock (_archiveCheckLock)
                    if (run != _archiveCheckRun)
                        return;
                _checkStore.RecordLocal(result);
            });
    }

    private void PublishArchiveCheck(long run, GogArchiveLocalCheck archive)
    {
        lock (_archiveCheckLock)
        {
            if (run != _archiveCheckRun)
                return;
            _archiveChecks.Latest = archive;
            if (archive.Status == GogArchiveLocalStatus.Complete)
                _archiveChecks.Successful = archive;
        }
        ArchiveChecked?.Invoke();
    }

    private LibrarySnapshot CreateSnapshot(
        IEnumerable<MediaNode> rootNodes,
        bool filterProtected,
        CancellationToken cancellationToken)
    {
        var nodes = new List<NodeSnapshot>();
        foreach (var root in rootNodes)
            CaptureNode(root, Array.Empty<string>(), nodes, filterProtected, cancellationToken);

        return new LibrarySnapshot(nodes);
    }

    private void CaptureNode(
        MediaNode node,
        IReadOnlyList<string> parentPath,
        ICollection<NodeSnapshot> nodes,
        bool filterProtected,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var path = parentPath.Append(node.Name ?? string.Empty).ToArray();
        var items = node.Items.Select(item => new ItemSnapshot(
            item.Id ?? string.Empty,
            item.Title ?? string.Empty,
            item.MediaType,
            item.LauncherArgs ?? string.Empty,
            filterProtected && item.IsProtected,
            item.Assets.Select(CreateAssetSnapshot).ToArray(),
            item.Files.Select(file => new FileSnapshot(file.Kind, file.Path ?? string.Empty)).ToArray()))
            .ToArray();

        nodes.Add(new NodeSnapshot(
            node.Id ?? string.Empty,
            node.Name ?? string.Empty,
            string.Join(" / ", path.Where(static segment => !string.IsNullOrWhiteSpace(segment))),
            path.ToList(),
            node.Assets.Select(CreateAssetSnapshot).ToArray(),
            items));

        foreach (var child in node.Children)
            CaptureNode(child, path, nodes, filterProtected, cancellationToken);
    }

    private static AssetSnapshot CreateAssetSnapshot(MediaAsset asset) =>
        new(asset.Type, asset.RelativePath ?? string.Empty);

    private LibraryHealthReport ScanCore(
        LibrarySnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var issues = new List<LibraryHealthIssue>();
        var referencedAssets = new HashSet<string>(_pathComparer);
        var visibleReferences = new HashSet<string>(_pathComparer);
        var scannedAssetFolders = new HashSet<string>(_pathComparer);
        var nodeIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var itemIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var itemCount = 0;
        var assetReferenceCount = 0;
        var assetFileCount = 0;

        foreach (var node in snapshot.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckIdentity(node.Id, node.Name, node.NodePath, isNode: true, nodeIds, issues);
            CheckAssets(node.Assets, node.Name, node.NodePath, visibleReferences, issues, ref assetReferenceCount);

            foreach (var item in node.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.Hidden)
                {
                    foreach (var asset in item.Assets)
                        if (TryResolveDataPath(asset.Path, out var path))
                            referencedAssets.Add(path);
                    continue;
                }
                itemCount++;
                CheckIdentity(item.Id, item.Title, node.NodePath, isNode: false, itemIds, issues);
                CheckAssets(item.Assets, item.Title, node.NodePath, visibleReferences, issues, ref assetReferenceCount);
                CheckLaunchFiles(item, node.NodePath, issues);
            }
        }

        referencedAssets.UnionWith(visibleReferences);
        var folders = snapshot.Nodes.ToLookup(node => Path.GetFullPath(PathHelper.ResolveNodeFolder(node.Segments, _libraryRoot)),
            _pathComparer);
        foreach (var categoryFolders in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = categoryFolders.First();
            var candidates = PackagingAssetMatcher.Index(
                categoryFolders.SelectMany(category => category.Items.Select(item => (Category: category, Item: item))),
                candidate => FileManagementService.BuildItemAssetPrefix(candidate.Item.Title, candidate.Item.Id));
            foreach (var type in ManagedAssetTypes)
            {
                var folder = Path.Combine(categoryFolders.Key, type.ToString());
                if (!scannedAssetFolders.Add(folder) || !Directory.Exists(folder))
                    continue;

                var packaging = AssetNameHelper.IsPackagingImage(type);
                if (packaging ? !AppPaths.TryResolveDataPathWithoutLinks(folder, _dataRoot, out _) : IsSymbolicLink(folder))
                {
                    issues.Add(new LibraryHealthIssue(
                        LibraryHealthIssueKind.InconsistentEntry,
                        LibraryHealthIssueReason.AssetFolderUnreadable,
                        node.Name,
                        node.NodePath,
                        folder));
                    continue;
                }

                try
                {
                    foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var normalized = Path.GetFullPath(file);
                        if (FileManagementService.IsPendingScrapePath(normalized) && !referencedAssets.Contains(normalized))
                            continue;
                        if (packaging && (PackagingAssetMatcher.IsTemporary(file) || !PackagingAssetMatcher.IsSafeFile(file)))
                            continue;
                        assetFileCount++;
                        var referenced = referencedAssets.Contains(normalized);
                        if (PackagingAssetMatcher.ReadFile(normalized, type) is { } image &&
                            (packaging || AssetNameHelper.IsPackagingImage(image.NamedType)))
                        {
                            if (!packaging && !AppPaths.TryResolveDataPathWithoutLinks(normalized, _dataRoot, out _))
                                continue;
                            var owners = candidates[image.Prefix].ToArray();
                            if (referenced && !visibleReferences.Contains(normalized) ||
                                owners.Length > 0 && owners.All(owner => owner.Item.Hidden) && !visibleReferences.Contains(normalized))
                                continue;

                            if (image.HasTypeConflict || !referenced && owners.Length > 1)
                            {
                                issues.Add(new(LibraryHealthIssueKind.InconsistentEntry,
                                    image.HasTypeConflict ? LibraryHealthIssueReason.PackagingTypeMismatch :
                                        LibraryHealthIssueReason.AmbiguousPackagingImage,
                                    node.Name, node.NodePath, normalized)
                                {
                                    PackagingType = packaging ? type : image.NamedType,
                                    FolderType = type,
                                    FilenameType = image.HasTypeConflict ? image.NamedType : null,
                                    Candidates = owners.Where(owner => !owner.Item.Hidden)
                                        .Select(owner => new PackagingFindingOwner(owner.Item.Title, owner.Category.NodePath, owner.Item.Id))
                                        .OrderBy(owner => owner.NodePath, StringComparer.Ordinal).ThenBy(owner => owner.Id, StringComparer.Ordinal)
                                        .ToArray(),
                                    HasProtectedCandidates = owners.Any(owner => owner.Item.Hidden)
                                });
                                continue;
                            }
                        }
                        if (referenced)
                            continue;

                        issues.Add(new LibraryHealthIssue(
                            LibraryHealthIssueKind.OrphanedAsset,
                            LibraryHealthIssueReason.OrphanedAssetFile,
                            node.Name,
                            node.NodePath,
                            normalized,
                            TryGetFileSize(normalized)) { PackagingType = packaging ? type : null });
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    issues.Add(new LibraryHealthIssue(
                        LibraryHealthIssueKind.InconsistentEntry,
                        LibraryHealthIssueReason.AssetFolderUnreadable,
                        node.Name,
                        node.NodePath,
                        folder));
                }
            }
        }

        return new LibraryHealthReport(
            issues.OrderBy(static issue => issue.Kind)
                .ThenBy(static issue => issue.NodePath, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(static issue => issue.Owner, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(static issue => issue.Location, StringComparer.Ordinal)
                .ToArray(),
            snapshot.Nodes.Count,
            itemCount,
            assetReferenceCount,
            assetFileCount);
    }

    private void CheckAssets(
        IReadOnlyList<AssetSnapshot> assets,
        string owner,
        string nodePath,
        ISet<string> referencedAssets,
        ICollection<LibraryHealthIssue> issues,
        ref int assetReferenceCount)
    {
        var ownerReferences = new HashSet<(AssetType Type, string Path)>();
        var packagingTypes = new Dictionary<string, AssetType>(_pathComparer);
        foreach (var asset in assets)
            if (AssetNameHelper.IsPackagingImage(asset.Type) && TryResolveDataPath(asset.Path, out var packagingPath))
                packagingTypes.TryAdd(packagingPath, asset.Type);
        var packagingReferences = new HashSet<string>(_pathComparer);
        var packagingDuplicates = new HashSet<string>(_pathComparer);
        foreach (var asset in assets)
        {
            assetReferenceCount++;
            if (string.IsNullOrWhiteSpace(asset.Path))
            {
                issues.Add(new LibraryHealthIssue(
                    LibraryHealthIssueKind.InconsistentEntry,
                    LibraryHealthIssueReason.EmptyAssetPath,
                    owner,
                    nodePath,
                    asset.Type.ToString()));
                continue;
            }

            if (!TryResolveDataPath(asset.Path, out var fullPath))
            {
                issues.Add(new LibraryHealthIssue(
                    LibraryHealthIssueKind.InconsistentEntry,
                    LibraryHealthIssueReason.InvalidAssetPath,
                    owner,
                    nodePath,
                    asset.Path));
                continue;
            }

            referencedAssets.Add(fullPath);
            if (packagingTypes.TryGetValue(fullPath, out var packagingType))
            {
                if (!packagingReferences.Add(fullPath))
                {
                    if (packagingDuplicates.Add(fullPath))
                        issues.Add(new(LibraryHealthIssueKind.InconsistentEntry, LibraryHealthIssueReason.DuplicateAssetReference,
                            owner, nodePath, fullPath) { PackagingType = packagingType });
                }
                else if (!File.Exists(fullPath))
                    issues.Add(new(LibraryHealthIssueKind.MissingAsset, LibraryHealthIssueReason.AssetFileMissing,
                        owner, nodePath, fullPath) { PackagingType = packagingType });
                continue;
            }
            if (!ownerReferences.Add((asset.Type, fullPath)))
            {
                issues.Add(new LibraryHealthIssue(
                    LibraryHealthIssueKind.InconsistentEntry,
                    LibraryHealthIssueReason.DuplicateAssetReference,
                    owner,
                    nodePath,
                    fullPath));
            }

            if (!File.Exists(fullPath))
            {
                issues.Add(new LibraryHealthIssue(
                    LibraryHealthIssueKind.MissingAsset,
                    LibraryHealthIssueReason.AssetFileMissing,
                    owner,
                    nodePath,
                    fullPath));
            }
        }
    }

    private void CheckLaunchFiles(
        ItemSnapshot item,
        string nodePath,
        ICollection<LibraryHealthIssue> issues)
    {
        foreach (var file in item.Files)
        {
            if (string.IsNullOrWhiteSpace(file.Path))
            {
                issues.Add(new LibraryHealthIssue(
                    LibraryHealthIssueKind.InconsistentEntry,
                    LibraryHealthIssueReason.EmptyLaunchPath,
                    item.Title,
                    nodePath,
                    string.Empty));
                continue;
            }

            // Store and browser protocol targets are launchable identifiers, not files.
            if (Uri.TryCreate(file.Path, UriKind.Absolute, out var uri) && !uri.IsFile)
                continue;

            // Command items may intentionally store a PATH-resolved executable token
            // such as "steam", "heroic" or "flatpak" in Files. Availability of
            // that command belongs to launch diagnostics, not JSON path integrity.
            if (IsCommandToken(file.Path) &&
                (item.MediaType == MediaType.Command || LooksLikeUriOrProtocol(item.LauncherArgs)))
                continue;

            string fullPath;
            try
            {
                fullPath = file.Kind switch
                {
                    MediaFileKind.LibraryRelative when TryResolveDataPath(file.Path, out var resolved) => resolved,
                    MediaFileKind.Absolute when Path.IsPathRooted(file.Path) => Path.GetFullPath(file.Path),
                    _ => string.Empty
                };
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                fullPath = string.Empty;
            }

            if (string.IsNullOrWhiteSpace(fullPath))
            {
                issues.Add(new LibraryHealthIssue(
                    LibraryHealthIssueKind.InconsistentEntry,
                    LibraryHealthIssueReason.InvalidLaunchPath,
                    item.Title,
                    nodePath,
                    file.Path));
            }
            else if (!File.Exists(fullPath))
            {
                issues.Add(new LibraryHealthIssue(
                    LibraryHealthIssueKind.MissingLaunchFile,
                    LibraryHealthIssueReason.LaunchFileMissing,
                    item.Title,
                    nodePath,
                    fullPath));
            }
        }
    }

    private static void CheckIdentity(
        string id,
        string owner,
        string nodePath,
        bool isNode,
        IDictionary<string, string> identities,
        ICollection<LibraryHealthIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            issues.Add(new LibraryHealthIssue(
                LibraryHealthIssueKind.InconsistentEntry,
                isNode ? LibraryHealthIssueReason.MissingNodeId : LibraryHealthIssueReason.MissingItemId,
                owner,
                nodePath,
                string.Empty));
            return;
        }

        if (identities.TryAdd(id, owner))
            return;

        issues.Add(new LibraryHealthIssue(
            LibraryHealthIssueKind.InconsistentEntry,
            isNode ? LibraryHealthIssueReason.DuplicateNodeId : LibraryHealthIssueReason.DuplicateItemId,
            owner,
            nodePath,
            id));
    }

    private bool TryResolveDataPath(string storedPath, out string fullPath)
        => AppPaths.TryResolveDataPathInsideRoot(storedPath, _dataRoot, out fullPath);

    private static bool IsSymbolicLink(string path)
    {
        try
        {
            return new DirectoryInfo(path).LinkTarget != null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static long? TryGetFileSize(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsCommandToken(string value) =>
        !value.Contains('/') &&
        !value.Contains('\\') &&
        !value.StartsWith(".", StringComparison.Ordinal);

    private static bool LooksLikeUriOrProtocol(string value)
    {
        if (value.Contains("://", StringComparison.Ordinal))
            return true;

        var colon = value.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && !(colon == 1 && char.IsLetter(value[0]));
    }

    private sealed record LibrarySnapshot(IReadOnlyList<NodeSnapshot> Nodes);
    private sealed record NodeSnapshot(
        string Id,
        string Name,
        string NodePath,
        List<string> Segments,
        IReadOnlyList<AssetSnapshot> Assets,
        IReadOnlyList<ItemSnapshot> Items);
    private sealed record ItemSnapshot(
        string Id,
        string Title,
        MediaType MediaType,
        string LauncherArgs,
        bool Hidden,
        IReadOnlyList<AssetSnapshot> Assets,
        IReadOnlyList<FileSnapshot> Files);
    private sealed record AssetSnapshot(AssetType Type, string Path);
    private sealed record FileSnapshot(MediaFileKind Kind, string Path);
}
