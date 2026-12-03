using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Helpers;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

internal sealed class GogLinuxInstallTree(StoreDirectoryDeletionHelper.DirectoryIdentity root)
{
    internal sealed record Entry(LinuxFileSystemHelper.EntryIdentity Identity, uint Links, string? LinkTarget);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _linkDependencies = new(StringComparer.Ordinal);
    private HardLinkChanges? _hardLinkChanges;
    internal IEnumerable<KeyValuePair<string, Entry>> Entries => _entries;
    internal string FullPath(string relative) => Path.Combine(root.Path, relative);
    internal Entry? Get(string relative) => _entries.GetValueOrDefault(relative);

    internal sealed class HardLinkChanges
    {
        private readonly Dictionary<(uint Major, uint Minor, ulong Inode), uint> _unlinked = new();

        internal uint Unlinked(LinuxFileSystemHelper.EntryIdentity id) =>
            _unlinked.GetValueOrDefault((id.DeviceMajor, id.DeviceMinor, id.Inode));

        internal void RecordUnlink(Entry? entry)
        {
            if (entry is { Identity.IsRegularFile: true } file && file.Links > Unlinked(file.Identity) + 1)
                _unlinked[(file.Identity.DeviceMajor, file.Identity.DeviceMinor, file.Identity.Inode)] = Unlinked(file.Identity) + 1;
        }
    }

    internal void TrackHardLinkChanges(HardLinkChanges changes) => _hardLinkChanges = changes;

    internal static GogLinuxInstallTree Inspect(StoreDirectoryDeletionHelper.DirectoryIdentity root, CancellationToken ct,
        string? subtree = null, bool allowLinks = true)
    {
        root.Verify();
        StoreDirectoryDeletionHelper.RequireNoMountedEntries(subtree == null ? root.Path : Path.Combine(root.Path, subtree),
            includeRoot: subtree != null);
        var tree = new GogLinuxInstallTree(root);
        var pending = new Stack<string>();
        if (subtree == null)
        {
            pending.Push(string.Empty);
        }
        else if (tree.Read(subtree) is { } entry)
        {
            if (!entry.Identity.IsDirectory)
                throw Unsafe(tree.FullPath(subtree));
            tree._entries.Add(subtree, entry);
            pending.Push(subtree);
        }

        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            tree.Verify(directory, tree.Get(directory));
            foreach (var path in Directory.EnumerateFileSystemEntries(tree.FullPath(directory)))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.Combine(directory, Path.GetFileName(path));
                var child = tree.Read(name) ?? throw Unsafe(path);
                if (!allowLinks && child.Identity.IsLink)
                    throw Unsafe(path);
                tree._entries.Add(name, child);
                if (child.Identity.IsDirectory)
                    pending.Push(name);
            }
        }

        foreach (var (name, entry) in tree._entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.LinkTarget != null)
                tree._linkDependencies.Add(name, tree.ResolveLink(name));
        }
        root.Verify();
        return tree;
    }

    internal void Verify(string relative, Entry? expected)
    {
        root.Verify();
        if (relative.Length == 0)
            return;

        // Check ancestor identities from the root outwards, including all mount boundaries.
        var parents = new Stack<string>();
        for (var parent = Path.GetDirectoryName(relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            parents.Push(parent);
        foreach (var parent in parents)
        {
            if (Get(parent) is not { Identity.IsDirectory: true } directory ||
                LinuxFileSystemHelper.ReadEntryIdentity(FullPath(parent)) != directory.Identity)
                throw Unsafe(FullPath(parent));
        }

        if (Read(relative) != expected)
            throw Unsafe(FullPath(relative));
    }

    internal void Remember(string relative) =>
        _entries[relative] = Read(relative) ?? throw Unsafe(FullPath(relative));

    internal IEnumerable<string> LinksInDependencyOrder()
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        foreach (var name in _linkDependencies.Keys)
            Visit(name);
        return ordered;

        void Visit(string name)
        {
            if (!visited.Add(name))
                return;
            foreach (var dependency in _linkDependencies[name])
                Visit(dependency);
            ordered.Add(name);
        }
    }

    internal void RequireSingleLinks()
    {
        foreach (var (path, entry) in _entries)
        {
            if (entry.Identity.IsRegularFile && entry.Links != 1)
                throw new IOException($"A file has multiple hard links: '{FullPath(path)}'.");
        }
    }

    internal static bool IsRetromindEntry(string name) =>
        name is GogInstallDirectorySafety.MarkerFileName or ".retromind-gog-installers";

    private Entry? Read(string relative)
    {
        var path = FullPath(relative);
        if (LinuxFileSystemHelper.ReadEntryIdentity(path, out var links) is not { } entry)
            return null;
        if (entry.MountId != root.Entry.MountId || !(entry.IsDirectory || entry.IsRegularFile || entry.IsLink))
            throw Unsafe(path);
        // Compare regular files against their observed count plus our own completed unlinks.
        if (entry.IsRegularFile && _hardLinkChanges != null)
            links += _hardLinkChanges.Unlinked(entry);
        return new Entry(entry, entry.IsDirectory ? 0 : links,
            entry.IsLink ? new FileInfo(path).LinkTarget ?? throw Unsafe(path) : null);
    }

    internal void VerifyNewLinkTarget(string name, string link) => ResolveLink(name, link);

    private HashSet<string> ResolveLink(string name, string? proposed = null)
    {
        var pending = new LinkedList<string>(name.Split('/'));
        var resolved = new List<string>();
        var dependencies = new HashSet<string>(StringComparer.Ordinal);
        var hops = 0;
        while (pending.First is { } first)
        {
            pending.RemoveFirst();
            var component = first.Value;
            if (component is "" or ".")
                continue;
            if (component == "..")
            {
                if (resolved.Count == 0)
                    throw Unsafe(FullPath(name));
                resolved.RemoveAt(resolved.Count - 1);
                continue;
            }

            var current = string.Join('/', resolved.Append(component));
            var entry = Get(current);
            var link = proposed != null && current == name ? proposed : entry?.LinkTarget;
            if (IsRetromindEntry(current.Split('/')[0]) || (entry == null && link == null))
                throw Unsafe(FullPath(name));
            if (proposed != null && current != name)
                Verify(current, entry);
            if (link != null)
            {
                if (++hops > 40 || Path.IsPathRooted(link))
                    throw Unsafe(FullPath(name));
                if (current != name)
                    dependencies.Add(current);
                foreach (var part in link.Split('/').Reverse())
                    pending.AddFirst(part);
                continue;
            }

            if (pending.Count != 0 && entry?.Identity.IsDirectory != true)
                throw Unsafe(FullPath(name));
            resolved.Add(component);
        }
        return dependencies;
    }

    private static IOException Unsafe(string path) => new($"The GOG installation contains an unsafe or changed entry: '{path}'.");
}
