using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;

namespace Retromind.ViewModels;

// Capture and apply on the UI thread. The worker reads only the captured paths and prefixes.
internal sealed class StartupAssetScanSnapshot
{
    internal const int ApplyBatchSize = 500;

    private readonly List<MediaNode> _chain;
    private readonly string[] _nodeAssetPaths;

    private StartupAssetScanSnapshot(List<MediaNode> chain, CancellationToken cancellationToken)
    {
        _chain = chain;
        NodePath = chain.Select(node => node.Name).ToList();
        var node = chain[^1];
        _nodeAssetPaths = node.Assets.Select(asset => asset.RelativePath).ToArray();
        Items = new ItemSnapshot[node.Items.Count];
        for (var i = 0; i < Items.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Items[i] = new ItemSnapshot(node.Items[i]);
        }
        Children = node.Children.ToArray();
    }

    internal List<string> NodePath { get; }
    internal ItemSnapshot[] Items { get; }
    internal MediaNode[] Children { get; }
    internal MediaNode Node => _chain[^1];
    internal IEnumerable<string> ReferencePaths => _nodeAssetPaths.Concat(Items.SelectMany(item => item.ReferencePaths));

    internal static StartupAssetScanSnapshot[] CaptureLibrary(ObservableCollection<MediaNode> roots, CancellationToken token)
    {
        var result = new List<StartupAssetScanSnapshot>();
        foreach (var root in roots)
            Capture([root]);
        return result.ToArray();

        void Capture(List<MediaNode> chain)
        {
            token.ThrowIfCancellationRequested();
            var snapshot = new StartupAssetScanSnapshot(chain, token);
            result.Add(snapshot);
            foreach (var child in snapshot.Children)
                Capture([.. chain, child]);
        }
    }

    internal static PackagingAssetScanScope CreatePackagingScope(
        FileManagementService scanner, StartupAssetScanSnapshot[] library, StartupAssetScanSnapshot? target,
        ItemSnapshot[] candidates, CancellationToken token)
    {
        var categories = library.Select(snapshot => (snapshot.NodePath,
            snapshot.Items.Select(item => item.Prefix)));
        if (target != null)
            categories = categories.Append((target.NodePath, candidates.Select(item => item.Prefix)));
        return scanner.CreatePackagingScanScope(categories, library.SelectMany(snapshot => snapshot.ReferencePaths)
            .Concat(candidates.SelectMany(item => item.ReferencePaths)), token);
    }

    internal static bool IsLibraryCurrent(ObservableCollection<MediaNode> roots, StartupAssetScanSnapshot[] library)
        => roots.SequenceEqual(library.Where(snapshot => snapshot._chain.Count == 1).Select(snapshot => snapshot.Node)) &&
           library.All(snapshot => snapshot.IsNodeCurrent(roots) &&
               snapshot.Node.Children.SequenceEqual(snapshot.Children) &&
               snapshot.Node.Items.Count == snapshot.Items.Length &&
               snapshot.Node.Assets.Select(asset => asset.RelativePath).SequenceEqual(snapshot._nodeAssetPaths) &&
               snapshot.Items.Select((item, index) => ReferenceEquals(item.Item, snapshot.Node.Items[index]) &&
                   item.IsCurrent()).All(current => current));

    private bool IsNodeCurrent(ObservableCollection<MediaNode> roots)
    {
        var siblings = roots;
        for (var i = 0; i < _chain.Count; i++)
        {
            var node = _chain[i];
            if (node.Name != NodePath[i] || !siblings.Contains(node))
                return false;
            siblings = node.Children;
        }
        return true;
    }

    internal static StartupAssetScanSnapshot? Capture(ObservableCollection<MediaNode> roots, MediaNode node,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var chain = PathHelper.GetNodeChain(node, roots);
        return chain.Count == 0 ? null : new StartupAssetScanSnapshot(chain, cancellationToken);
    }

    internal bool ApplyBatch(ObservableCollection<MediaNode> roots,
        List<(ItemSnapshot Item, List<MediaAsset> Assets)> scanned, int start, CancellationToken cancellationToken,
        bool acceptPackaging = false, MediaItem? editing = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsNodeCurrent(roots))
            return false;

        var items = Node.Items;
        var changed = false;
        var end = start + Math.Min(ApplyBatchSize, scanned.Count - start);
        for (var i = start; i < end; i++)
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            var (snapshot, assets) = scanned[i];
            // An insertion, move or reorder can invalidate the rest of this snapshot.
            if (i >= items.Count || !ReferenceEquals(items[i], snapshot.Item) || ReferenceEquals(snapshot.Item, editing) ||
                !snapshot.IsCurrent())
                continue;
            var existing = snapshot.Item.Assets;
            var legacy = assets.Where(asset => !AssetNameHelper.IsPackagingImage(asset.Type)).ToArray();
            var packaging = acceptPackaging ? assets.Where(asset => AssetNameHelper.IsPackagingImage(asset.Type)) : [];
            var currentPaths = existing.Select(asset => asset.RelativePath).ToHashSet(FileSystemPathIdentity.Comparer);
            var newPackaging = packaging.Where(asset => currentPaths.Add(asset.RelativePath)).ToArray();
            var legacyMatches = AssetsMatch(existing, legacy);
            if (legacyMatches && newPackaging.Length == 0)
            {
                if (acceptPackaging && existing.Any(asset => AssetNameHelper.IsPackagingImage(asset.Type)))
                    snapshot.Item.NotifyPackagingPathsChanged();
                continue;
            }

            if (!legacyMatches)
            {
                var missing = legacy.ToDictionary(asset => (asset.Type, asset.RelativePath));
                foreach (var asset in existing.ToArray())
                    if (!AssetNameHelper.IsPackagingImage(asset.Type) && !missing.Remove((asset.Type, asset.RelativePath)))
                        existing.Remove(asset);
                foreach (var asset in missing.Values)
                    existing.Add(asset);
            }
            foreach (var asset in newPackaging)
                existing.Add(asset);
            changed = true;
        }
        return changed;
    }

    private static bool AssetsMatch(IList<MediaAsset> existing, IReadOnlyList<MediaAsset> scanned)
    {
        var paths = new HashSet<(AssetType Type, string Path)>(existing.Count);
        var scannedTypeCount = 0;
        foreach (var asset in existing)
            if (!AssetNameHelper.IsPackagingImage(asset.Type))
            {
                paths.Add((asset.Type, asset.RelativePath));
                scannedTypeCount++;
            }
        if (scannedTypeCount != scanned.Count)
            return false;

        foreach (var asset in scanned)
        {
            if (!paths.Remove((asset.Type, asset.RelativePath)))
                return false;
        }
        return true;
    }

    internal readonly struct ItemSnapshot
    {
        private readonly string _title;
        private readonly string _id;
        private readonly ObservableCollection<MediaAsset> _collection;
        private readonly (MediaAsset Asset, Guid Id, AssetType Type, string Path)[] _assets;
        internal IReadOnlyList<string>? DismissedPaths { get; }

        internal ItemSnapshot(MediaItem item)
        {
            Item = item;
            _title = item.Title;
            _id = item.Id;
            _collection = item.Assets;
            _assets = _collection.Select(asset => (asset, asset.Id, asset.Type, asset.RelativePath)).ToArray();
            DismissedPaths = item.DismissedPackagingPaths?.ToArray();
            Prefix = FileManagementService.BuildItemAssetPrefix(_title, _id);
        }

        internal MediaItem Item { get; }
        internal string Prefix { get; }
        internal IEnumerable<MediaAsset> StoredAssets => _assets.Select(entry => new MediaAsset
            { Id = entry.Id, Type = entry.Type, RelativePath = entry.Path });
        internal IEnumerable<string> ReferencePaths => _assets.Select(asset => asset.Path);

        internal bool IsCurrent()
        {
            if (Item.Title != _title || Item.Id != _id || Item.HasTransientAssetPreviews ||
                !ReferenceEquals(Item.Assets, _collection) || _collection.Count != _assets.Length ||
                !(Item.DismissedPackagingPaths ?? []).SequenceEqual(DismissedPaths ?? []))
                return false;

            for (var i = 0; i < _assets.Length; i++)
            {
                var asset = _collection[i];
                if (_assets[i] != (asset, asset.Id, asset.Type, asset.RelativePath))
                    return false;
            }
            return true;
        }
    }
}
