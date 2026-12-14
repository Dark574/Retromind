using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

internal enum ItchConflictResolution { KeepExisting, UsePackage }

internal sealed record ItchReplacementConflict(string Incoming, IReadOnlyList<string> Existing);
internal sealed record ItchRetiredEntry(string Path, LinuxFileSystemHelper.FileStamp Stamp);

internal sealed class ItchReplacementTree
{
    private sealed record Entry(string Path, LinuxFileSystemHelper.FileStamp Stamp, bool Original, List<Entry> Children,
        string? LinkTarget = null)
    {
        internal string Name => System.IO.Path.GetFileName(Path);
        internal bool Directory => Stamp.Identity.IsDirectory;
        internal bool Pristine => Original && Children.All(child => child.Pristine);
    }

    private sealed record Conflict(ItchOriginalEntry Incoming, Entry[] Existing);
    private readonly StoreDirectoryDeletionHelper.DirectoryIdentity _old;
    private readonly ItchExtractedTree _candidate;
    private readonly List<Entry> _copies = [];
    private readonly List<Entry> _directories = [];
    private readonly List<Conflict> _conflicts = [];

    internal string PreviousTreeHash { get; }
    internal IReadOnlyList<ItchReplacementConflict> Conflicts => _conflicts.Select(conflict =>
        new ItchReplacementConflict(conflict.Incoming.Path, conflict.Existing.Select(entry => entry.Path).ToArray())).ToArray();

    internal ItchReplacementTree(StoreDirectoryDeletionHelper.DirectoryIdentity old, ItchInstallReceipt previous,
        ItchExtractedTree candidate, CancellationToken ct, bool retainedFiles = false)
    {
        _old = old;
        _candidate = candidate;
        var originals = retainedFiles ? null : ItchOriginalFiles.Read(old, previous);
        using var root = new LinuxFileSystemHelper.DirectoryHandle(old.Path, old.Entry);
        var rootStamp = root.ObserveDirectory();
        PreviousRootMode = rootStamp.Mode;
        var (tree, hash) = Scan(root, originals, ct);
        PreviousTreeHash = hash;
        PreviousEntries = Flatten(tree).Select(entry => new ItchRetiredEntry(entry.Path, entry.Stamp)).ToArray();
        var managedSidecar = previous.Version == ItchOriginalFiles.Version;
        if (!managedSidecar && tree.Any(entry => entry.Name.Equals(ItchOriginalFiles.Name, StringComparison.OrdinalIgnoreCase)))
            throw new ItchException(ItchFailure.ItchTreeUnsupported);
        var incomingByParent = candidate.Originals.Values.ToLookup(entry => Parent(entry.Path), StringComparer.Ordinal);
        Compare(tree.Where(entry => entry.Name != ItchPackageExtractor.ReceiptName &&
            !(managedSidecar && entry.Name == ItchOriginalFiles.Name)), "");

        void Compare(IEnumerable<Entry> current, string parent)
        {
            var incoming = incomingByParent[parent].ToDictionary(entry => Path.GetFileName(entry.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var group in current.GroupBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                if (!incoming.TryGetValue(group.Key, out var replacement))
                {
                    foreach (var entry in group)
                        Carry(entry, includePristine: false);
                    continue;
                }
                var existing = group.ToArray();
                if (existing is [var oldEntry] && oldEntry.Directory && replacement.Directory && oldEntry.Path == replacement.Path)
                {
                    if (!oldEntry.Original)
                        _directories.Add(oldEntry);
                    Compare(oldEntry.Children, oldEntry.Path);
                }
                else if (existing.Any(entry => !entry.Pristine))
                    _conflicts.Add(new(replacement, existing));
            }
        }
    }

    internal UnixFileMode PreviousRootMode { get; }
    internal ItchRetiredEntry[] PreviousEntries { get; }

    internal void Merge(ItchConflictResolution resolution, CancellationToken ct)
    {
        using var source = new LinuxFileSystemHelper.DirectoryHandle(_old.Path, _old.Entry);
        using var destination = new LinuxFileSystemHelper.DirectoryHandle(_candidate.Directory.Path, _candidate.Directory.Entry);
        if (resolution == ItchConflictResolution.KeepExisting)
        {
            var removed = new HashSet<string>(_conflicts.Select(conflict => conflict.Incoming.Path), StringComparer.Ordinal);
            foreach (var conflict in _conflicts)
            {
                ct.ThrowIfCancellationRequested();
                var path = Path.Combine(_candidate.Directory.Path, conflict.Incoming.Path);
                StoreDirectoryDeletionHelper.DeleteDirectoryEntryWithoutFollowingLinks(path, destination.Identity, ct);
                foreach (var entry in conflict.Existing)
                    Carry(entry, includePristine: true);
            }
            foreach (var key in _candidate.Originals.Keys.Where(WasRemoved).ToArray())
                _candidate.Originals.Remove(key);

            bool WasRemoved(string path)
            {
                for (; path.Length != 0; path = Parent(path))
                    if (removed.Contains(path))
                        return true;
                return false;
            }
        }

        foreach (var directory in _directories.OrderBy(entry => entry.Path.Count(c => c == '/')))
        {
            ct.ThrowIfCancellationRequested();
            using var child = OpenDirectory(destination, directory.Path, create: true);
            _candidate.Originals.Remove(directory.Path);
        }
        var buffer = new byte[128 * 1024];
        foreach (var entry in _copies)
        {
            ct.ThrowIfCancellationRequested();
            using var from = OpenDirectory(source, Parent(entry.Path), create: false);
            using var to = OpenDirectory(destination, Parent(entry.Path), create: false);
            if (entry.LinkTarget is { } link)
            {
                if (from.ReadLink(entry.Name) != (entry.Stamp, link))
                    throw new ItchException(ItchFailure.ItchTreeChanged);
                to.CreateLink(entry.Name, link);
                to.Flush();
                continue;
            }
            using var oldFile = from.OpenRegularFile(entry.Name, FileMode.Open, FileAccess.Read, entry.Stamp.Identity, out _);
            if (from.ObserveOpenedFile(oldFile) != entry.Stamp)
                throw new ItchException(ItchFailure.ItchTreeChanged);
            using var newFile = to.OpenRegularFile(entry.Name, FileMode.CreateNew, FileAccess.Write, null, out _);
            if (!LinuxFileSystemHelper.DirectoryHandle.TryCloneFile(oldFile, newFile))
            {
                if (!StoreDiskSpaceHelper.TryGetAvailableBytes(_candidate.Directory.Path, out var free) ||
                    free - StoreDiskSpaceHelper.FreeSpaceReserveBytes < entry.Stamp.Size)
                    throw new ItchException(ItchFailure.InsufficientSpace);
                for (var remaining = entry.Stamp.Size; remaining > 0;)
                {
                    ct.ThrowIfCancellationRequested();
                    var count = (int)Math.Min(remaining, buffer.Length);
                    oldFile.ReadExactly(buffer.AsSpan(0, count));
                    newFile.Write(buffer.AsSpan(0, count));
                    remaining -= count;
                }
            }
            if (from.ObserveOpenedFile(oldFile) != entry.Stamp || from.ObserveFile(entry.Name) != entry.Stamp)
                throw new ItchException(ItchFailure.ItchTreeChanged);
            File.SetUnixFileMode(newFile.SafeFileHandle, entry.Stamp.Mode);
            File.SetLastWriteTimeUtc(newFile.SafeFileHandle,
                DateTimeOffset.FromUnixTimeSeconds(entry.Stamp.WriteSeconds).UtcDateTime.AddTicks(entry.Stamp.WriteNanoseconds / 100));
            newFile.Flush(flushToDisk: true);
            to.Flush();
        }
        foreach (var directory in _directories.OrderByDescending(entry => entry.Path.Count(c => c == '/')))
        {
            using var child = OpenDirectory(destination, directory.Path, create: false);
            child.SetMode(directory.Stamp.Mode);
            child.Flush();
        }
        destination.Flush();
    }

    internal static (string Hash, UnixFileMode Mode) ReadState(StoreDirectoryDeletionHelper.DirectoryIdentity directory,
        CancellationToken ct)
    {
        directory.Verify();
        using var root = new LinuxFileSystemHelper.DirectoryHandle(directory.Path, directory.Entry);
        var mode = root.ObserveDirectory().Mode;
        var (_, hash) = Scan(root, originals: null, ct);
        directory.Verify();
        return (hash, mode);
    }

    private void Carry(Entry entry, bool includePristine)
    {
        if (!includePristine && entry.Pristine)
            return;
        if (!entry.Directory)
        {
            _copies.Add(entry);
            return;
        }
        _directories.Add(entry);
        foreach (var child in entry.Children)
            Carry(child, includePristine);
    }

    private static IEnumerable<Entry> Flatten(IEnumerable<Entry> entries)
    {
        foreach (var entry in entries)
        {
            yield return entry;
            foreach (var child in Flatten(entry.Children))
                yield return child;
        }
    }

    private static (List<Entry> Tree, string Hash) Scan(LinuxFileSystemHelper.DirectoryHandle root,
        IReadOnlyDictionary<string, ItchOriginalEntry>? originals, CancellationToken ct)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var fileCount = 0;
        long pathLength = 0;
        var nodes = ReadDirectory(root, "", 0);
        return (nodes, Convert.ToHexString(digest.GetHashAndReset()));

        List<Entry> ReadDirectory(LinuxFileSystemHelper.DirectoryHandle directory, string parent, int depth)
        {
            var initial = directory.ObserveDirectory();
            if (depth > 32 || (initial.Mode & ~(UnixFileMode)0x1ff) != 0 ||
                (initial.Mode & ItchOriginalFiles.DirectoryMode) != ItchOriginalFiles.DirectoryMode)
                throw new ItchException(ItchFailure.ItchTreeUnsupported);
            var entries = new List<Entry>();
            foreach (var name in directory.EnumerateNames().Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var path = parent.Length == 0 ? name : $"{parent}/{name}";
                pathLength += path.Length;
                if (++fileCount > ItchOriginalFiles.MaxEntries || pathLength > 32L * 1024 * 1024 || name.Any(char.IsControl))
                    throw new ItchException(ItchFailure.ItchTreeUnsupported);
                var identity = directory.ReadEntry(name, out var links) ?? throw new ItchException(ItchFailure.ItchTreeChanged);
                if (identity.MountId != root.Identity.MountId ||
                    !identity.IsDirectory && (!(identity.IsRegularFile || identity.IsLink) || links != 1))
                    throw new ItchException(ItchFailure.ItchTreeUnsupported);
                var original = originals?.GetValueOrDefault(path);
                if (identity.IsDirectory)
                {
                    using var child = directory.OpenChildDirectory(name, identity);
                    var stamp = child.ObserveDirectory();
                    var children = ReadDirectory(child, path, depth + 1);
                    if (child.ObserveDirectory() != stamp)
                        throw new ItchException(ItchFailure.ItchTreeChanged);
                    entries.Add(new(path, stamp, original is { Directory: true } && original.Mode == stamp.Mode, children));
                }
                else if (identity.IsLink)
                {
                    var (stamp, target) = directory.ReadLink(name);
                    if (stamp.Identity != identity)
                        throw new ItchException(ItchFailure.ItchTreeChanged);
                    entries.Add(new(path, stamp, false, [], target));
                }
                else
                {
                    var stamp = directory.ObserveFile(name) ?? throw new ItchException(ItchFailure.ItchTreeChanged);
                    if ((stamp.Mode & ~(UnixFileMode)0x1ff) != 0)
                        throw new ItchException(ItchFailure.ItchTreeUnsupported);
                    var unchanged = false;
                    if (original is { Directory: false } && original.Size == stamp.Size && original.Mode == stamp.Mode)
                    {
                        using var file = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, identity, out _);
                        unchanged = HashFile(file, ct) == original.Sha256;
                        if (directory.ObserveOpenedFile(file) != stamp || directory.ObserveFile(name) != stamp)
                            throw new ItchException(ItchFailure.ItchTreeChanged);
                    }
                    entries.Add(new(path, stamp, unchanged, []));
                }
                var observed = entries[^1].Stamp;
                digest.AppendData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
                    $"{path}\0{identity.Inode}/{identity.FileType}/{observed.Size}/{observed.ChangeSeconds}/{observed.ChangeNanoseconds}/{observed.WriteSeconds}/{observed.WriteNanoseconds}/{(int)observed.Mode}\0")));
            }
            if (directory.ObserveDirectory() != initial)
                throw new ItchException(ItchFailure.ItchTreeChanged);
            return entries;
        }
    }

    private static string HashFile(FileStream file, CancellationToken ct) =>
        Convert.ToHexString(SHA256.HashDataAsync(file, ct).AsTask().GetAwaiter().GetResult());

    private static string Parent(string path) => Path.GetDirectoryName(path) ?? "";

    private static LinuxFileSystemHelper.DirectoryHandle OpenDirectory(LinuxFileSystemHelper.DirectoryHandle root,
        string path, bool create)
    {
        var current = root.Duplicate();
        try
        {
            foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var next = current.ReadEntry(part, out _) is { } known ? current.OpenChildDirectory(part, known) :
                    create ? current.CreateChildDirectory(part) : throw new ItchException(ItchFailure.ItchTreeChanged);
                using (current)
                    if (create)
                        current.Flush();
                current = next;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }
}
