using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services;

internal sealed record FolderImportPlan(List<MediaItem> NewItems, List<FolderImportPlan.DiscAddition> DiscAdditions)
{
    internal sealed record DiscAddition(MediaItem Item, List<MediaFileRef> Files);
    private sealed record Disc(string Directory, string Title, int Slot);

    internal static FolderImportPlan Create(IEnumerable<MediaItem> imported, IEnumerable<MediaItem> existing)
    {
        var owners = new Dictionary<string, HashSet<MediaItem>>(FileSystemPathIdentity.Comparer);
        foreach (var item in existing)
        {
            foreach (var file in item.Files)
            {
                if (ResolvePath(file) is not { } path)
                    continue;
                if (!owners.TryGetValue(path, out var matches))
                    owners[path] = matches = [];
                matches.Add(item);
            }
        }

        var result = new FolderImportPlan([], []);
        var additions = new List<DiscAddition>();
        foreach (var item in imported)
        {
            var paths = item.Files.Select(ResolvePath).Where(path => path != null).OfType<string>().ToList();
            if (paths.Count == 0)
                continue;
            var matches = paths.SelectMany(path => owners.TryGetValue(path, out var items) ? items : []).Distinct().ToList();
            if (matches.Count == 0)
                result.NewItems.Add(item);
            else if (matches.Count == 1 && TryFindAdditionalDiscs(matches[0], item) is { Count: > 0 } discs)
                additions.Add(new DiscAddition(matches[0], discs));
        }

        // An existing set must have one clear incoming counterpart.
        foreach (var target in additions.GroupBy(addition => addition.Item))
        {
            if (target.Count() == 1)
                result.DiscAdditions.Add(target.Single());
        }
        return result;
    }

    private static List<MediaFileRef>? TryFindAdditionalDiscs(MediaItem existing, MediaItem incoming)
    {
        var existingPaths = new HashSet<string>(FileSystemPathIdentity.Comparer);
        var slots = new Dictionary<int, string>();
        Disc? identity = null;
        var portable = existing.Files.Any(file => file?.Kind == MediaFileKind.LibraryRelative);

        foreach (var file in existing.Files)
        {
            if (ResolvePath(file) is not { } path ||
                DescribeDisc(file, path) is not { Slot: { } slot } disc ||
                !BelongsToSet(disc) || !existingPaths.Add(path) || !slots.TryAdd(slot, path))
                return null;
        }

        var added = new List<MediaFileRef>();
        foreach (var file in incoming.Files)
        {
            if (ResolvePath(file) is not { } path ||
                DescribeDisc(file, path) is not { Slot: { } slot } disc || !BelongsToSet(disc))
                return null;
            if (existingPaths.Contains(path))
                continue;
            if (!slots.TryAdd(slot, path))
                return null;

            var reference = new MediaFileRef { Kind = file.Kind, Path = file.Path, Index = file.Index, Label = file.Label };
            if (portable && PortablePathHelper.TryMakeDataRelativeIfInsideDataRoot(path, out var relative))
            {
                reference.Kind = MediaFileKind.LibraryRelative;
                reference.Path = relative;
            }
            added.Add(reference);
        }
        return added;

        bool BelongsToSet(Disc disc)
        {
            identity ??= disc;
            return FileSystemPathIdentity.Equals(identity.Directory, disc.Directory) &&
                string.Equals(identity.Title, disc.Title, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static Disc? DescribeDisc(MediaFileRef file, string path)
    {
        var (title, slot, label) = MultiDiscFileNameHelper.Parse(Path.GetFileNameWithoutExtension(path));
        if (file.Index != slot ||
            slot == null && !string.Equals(label, "Scen", StringComparison.OrdinalIgnoreCase))
            return null;
        // The supported "Scen" marker lacks a number and sits after numbered files.
        return new Disc(Path.GetDirectoryName(path)!, MultiDiscFileNameHelper.GetGroupingKey(title), slot ?? 0);
    }

    private static string? ResolvePath(MediaFileRef? file)
    {
        if (file == null || string.IsNullOrWhiteSpace(file.Path))
            return null;

        var path = file.Kind switch
        {
            MediaFileKind.Absolute => file.Path,
            MediaFileKind.LibraryRelative => AppPaths.ResolveDataPathInsideRootOrEmpty(file.Path),
            _ => null
        };
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
            return null;
        try { return Path.GetFullPath(path); }
        catch (ArgumentException) { return null; }
    }
}
