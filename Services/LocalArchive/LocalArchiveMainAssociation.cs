using System;
using System.Linq;

namespace Retromind.Services.LocalArchive;

internal sealed record LocalArchiveMainTarget(Guid Archive, Guid? Group, bool RemoveSource, bool Conflict = false);

internal sealed record LocalArchiveMainChoice(Guid? PreferredGroup, bool NewGroup, LocalArchiveMainTarget Preview)
{
    internal static LocalArchiveMainTarget Resolve(LocalArchiveManifest manifest, LocalArchiveGameLink? association,
        Guid? preferred, bool newGroup, LocalArchiveProduct? source = null, Guid? package = null)
    {
        var key = association?.Key;
        var sourceId = source?.Id;
        var selected = manifest.Products.FirstOrDefault(product => product.Id == preferred);
        var group = sourceId;
        if (newGroup)
            group = null;
        else if (key is { Kind: LocalArchiveGameKind.Library })
        {
            var matches = manifest.Products.Where(product => HasMainLink(product, key.Value, package)).Take(2).ToArray();
            if (selected != null && CanLinkMain(selected, key.Value, package) &&
                (matches.Length == 0 || HasMainLink(selected, key.Value)))
                group = selected.Id;
            else if (preferred.HasValue || matches.Length > 1 || matches.Length == 1 && !CanLinkMain(matches[0], key.Value, package))
                return Conflict();
            else if (matches.Length == 1)
                group = matches[0].Id;
            else if (source != null && !CanLinkMain(source, key.Value, package))
                group = null;
        }
        else if (preferred.HasValue)
        {
            if (selected == null) return Conflict();
            group = selected.Id;
        }

        if (source == null || group == sourceId)
            return new(manifest.Archive, group, false);
        if (package is not { } moved || !CanLeaveGroup(manifest, source, moved))
            return Conflict();
        return new(manifest.Archive, group, source.Packages.Length == 1);

        LocalArchiveMainTarget Conflict() => new(manifest.Archive, null, false, Conflict: true);
    }

    internal static bool HasMainLink(LocalArchiveProduct product, LocalArchiveGameKey key, Guid? except = null) =>
        product.Packages.Any(package => package.Id != except && package.Type == LocalArchivePackageType.MainGame && package.GameLink?.Key == key);

    internal static bool CanLinkMain(LocalArchiveProduct product, LocalArchiveGameKey key, Guid? except = null) =>
        product.Packages.All(package => package.Id == except || package.Type != LocalArchivePackageType.MainGame ||
            package.GameLink == null || package.GameLink.Key == key);

    internal static bool CanLeaveGroup(LocalArchiveManifest manifest, LocalArchiveProduct source, Guid moved)
    {
        var remaining = source.Packages.Where(member => member.Id != moved).ToArray();
        if (remaining.Any(member => member.Type == LocalArchivePackageType.MainGame)) return true;
        if (source.Packages.Any(member => member.Type == LocalArchivePackageType.MainGame) &&
            remaining.Any(member => member.GameLink == null))
            return false;
        if (remaining.Length != 0 && source.Packages.All(member => member.Type != LocalArchivePackageType.MainGame))
            return true;
        var key = new LocalArchiveGameKey(LocalArchiveGameKind.Local, manifest.Archive, source.Id.ToString("N"));
        return !manifest.Products.SelectMany(product => product.Packages)
            .Any(member => member.Id != moved && member.GameLink?.Key == key);
    }
}
