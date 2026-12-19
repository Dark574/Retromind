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

    // Manual retirement keeps every exact path claimed by another active package.
    // Historical stamps can disagree after an external replacement at that path.
    // Case aliases and another active path to the observed object remain ambiguous.
    internal int? OtherOwners(string owner, string path, EntryIdentity? identity, bool unregistered = false)
    {
        var paths = _paths.GetValueOrDefault(path) ?? [];
        if ((!unregistered && paths.Count(c => c.Owner == owner && c.Active) != 1) ||
            paths.Any(c => c.Active && c.Path != path) ||
            identity is { } current && _objects.GetValueOrDefault(current with { MountId = 0 })?.Any(c => c.Active && c.Path != path) == true)
            return null;
        return paths.Count(c => c.Active && c.Owner != owner);
    }
}
