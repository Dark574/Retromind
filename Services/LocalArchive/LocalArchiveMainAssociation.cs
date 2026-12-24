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
            var matches = manifest.Products.Where(product => product.Packages.Any(member =>
                member.Id != package && member.Type == LocalArchivePackageType.MainGame && member.GameLink?.Key == key)).Take(2).ToArray();
            if (selected != null && !HasOtherAssociation(selected) &&
                (matches.Length == 0 || selected.Packages.Any(member => member.GameLink?.Key == key)))
                group = selected.Id;
            else if (preferred.HasValue || matches.Length > 1 || matches.Length == 1 && HasOtherAssociation(matches[0]))
                return Conflict();
            else if (matches.Length == 1)
                group = matches[0].Id;
            else if (source != null && HasOtherAssociation(source))
                group = null;
        }
        else if (preferred.HasValue)
        {
            if (selected == null) return Conflict();
            group = selected.Id;
        }

        if (source == null || group == sourceId)
            return new(manifest.Archive, group, false);
        var remaining = source.Packages.Where(member => member.Id != package).ToArray();
        if (!remaining.Any(member => member.Type == LocalArchivePackageType.MainGame))
        {
            var previousKey = new LocalArchiveGameKey(LocalArchiveGameKind.Local, manifest.Archive, source.Id.ToString("N"));
            if (remaining.Any(member => member.GameLink == null) ||
                manifest.Products.SelectMany(product => product.Packages)
                    .Any(member => member.Id != package && member.GameLink?.Key == previousKey))
                return Conflict();
        }
        return new(manifest.Archive, group, remaining.Length == 0);

        bool HasOtherAssociation(LocalArchiveProduct product) => product.Packages.Any(member =>
            member.Id != package && member.Type == LocalArchivePackageType.MainGame &&
            member.GameLink is { } link && link.Key != key);
        LocalArchiveMainTarget Conflict() => new(manifest.Archive, null, false, Conflict: true);
    }
}
