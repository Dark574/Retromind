using System;
using System.Collections.Generic;
using System.Linq;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.ArchiveRemoval;

// Paths and objects are separate axes. Equal contents are never a reference.
// The old automatic policy also protects historical paths and partially retired objects.
internal sealed class ArchiveFileReferences
{
    private sealed record Claim(string Owner, string Path, EntryIdentity? Identity, bool Active);
    private readonly Dictionary<string, List<Claim>> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<EntryIdentity, List<Claim>> _objects = [];

    internal void Add(string owner, string path, EntryIdentity? identity, bool active, bool retired)
    {
        var claim = new Claim(owner, path, identity is { } recorded ? recorded with { MountId = 0 } : null, active);
        if (!_paths.TryGetValue(path, out var paths))
            _paths.Add(path, paths = []);
        paths.Add(claim);
        if (retired || claim.Identity is not { } entry) return;
        if (!_objects.TryGetValue(entry, out var objects))
            _objects.Add(entry, objects = []);
        objects.Add(claim);
    }

    internal bool SharedForCleanup(string path, EntryIdentity identity) =>
        _paths[path].Count > 1 || _objects.GetValueOrDefault(identity with { MountId = 0 })?.Count > 1;

    internal bool OutsidePair(string path, EntryIdentity identity, string previous, string replacement)
    {
        bool Other(Claim claim) => claim.Owner != previous && claim.Owner != replacement;
        return _paths[path].Any(Other) ||
            _objects.GetValueOrDefault(identity with { MountId = 0 })?.Any(Other) == true;
    }

    internal bool ClaimedByAnother(string? owner, string path, EntryIdentity identity) =>
        _paths.GetValueOrDefault(path)?.Any(claim => claim.Owner != owner) == true ||
        _objects.GetValueOrDefault(identity with { MountId = 0 })?.Any(claim => claim.Owner != owner) == true;

    // A durably removed object may have had its inode reused. Retirement of its
    // metadata only needs to preserve the names still owned by active sets.
    internal bool ActivePathClaimedByAnother(string owner, string path) =>
        _paths.GetValueOrDefault(path)?.Any(claim => claim.Active && claim.Owner != owner) == true;

    // Only the exact same path AND object can safely be retained on another owner's behalf.
    internal int? OtherOwners(string owner, string path, EntryIdentity identity)
    {
        var id = identity with { MountId = 0 };
        if (!_paths.TryGetValue(path, out var paths) ||
            paths.Count(c => c.Owner == owner && c.Active) != 1 ||
            paths.Any(c => c.Active && (c.Path != path || c.Identity != null && c.Identity != id)) ||
            paths.Any(c => c.Owner == owner && c.Active && c.Identity != null) && !_objects.ContainsKey(id) ||
            _objects.GetValueOrDefault(id)?.Any(c => c.Active && c.Path != path) == true)
            return null;
        return paths.Count(c => c.Active && c.Owner != owner);
    }
}
