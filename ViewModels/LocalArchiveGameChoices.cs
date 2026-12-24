using System;
using System.Collections.Generic;
using System.Linq;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Resources;
using Retromind.Services.Downloads;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;

namespace Retromind.ViewModels;

public sealed class LocalArchiveGameChoice
{
    internal LocalArchiveGameChoice(LocalArchiveGameLink link, string title, string details, GameArchiveProductKey? archiveProduct = null, Guid? localProduct = null)
    {
        Link = link;
        Title = title;
        Details = details;
        ArchiveProduct = archiveProduct;
        LocalProduct = localProduct;
    }

    internal LocalArchiveGameLink Link { get; }
    internal GameArchiveProductKey? ArchiveProduct { get; }
    internal Guid? LocalProduct { get; }
    public string Title { get; }
    public string Details { get; }
    public string Label => Title + " · " + Details;
}

internal static class LocalArchiveGameChoices
{
    internal static string Source(LocalArchiveGameKind kind) => kind switch
    {
        LocalArchiveGameKind.Gog => "GOG",
        LocalArchiveGameKind.Itch => "itch.io",
        LocalArchiveGameKind.Local => GameArchiveStrings.Get("Local", "Local"),
        LocalArchiveGameKind.Library => LocalArchiveStrings.Get("LinkLibrary"),
        _ => LocalArchiveStrings.Get("LinkInvalid")
    };

    internal static LocalArchiveGameChoice? Create(LocalArchiveGameKind kind, Guid? archive, string id, string title, string detail,
        GameArchiveProductKey? archiveProduct = null, Guid? localProduct = null)
    {
        var hint = title.Length > 256 ? title[..256] : title;
        var link = LocalArchiveGameLink.TryCreate(kind, archive, id, LocalArchiveManifest.IsLabel(hint, 256) ? hint : null);
        return link == null ? null : new(link, title, string.IsNullOrWhiteSpace(detail) ? Source(kind) : Source(kind) + " · " + detail, archiveProduct, localProduct);
    }

    internal static IEnumerable<LocalArchiveGameChoice> Local(LocalArchiveManifest? manifest) =>
        manifest == null ? [] : manifest.Products.Where(product => product.Packages.Length != 0)
            .Select(product => Create(LocalArchiveGameKind.Local, manifest.Archive, product.Id.ToString("N"), product.Title,
                (product.Packages.FirstOrDefault(package => package.Type == LocalArchivePackageType.MainGame) ?? product.Packages[0]).Entry)).OfType<LocalArchiveGameChoice>();

    internal static LocalArchiveGameChoice[] Library(IEnumerable<MediaNode> roots, AppSettings settings)
    {
        var protectedView = ParentalControlHelper.IsFilterActive(settings);
        var candidates = new List<LocalArchiveGameChoice>();
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var root in roots) Visit(root, "");
        return candidates.Where(choice => ids[choice.Link.Key.Id] == 1).ToArray();

        void Visit(MediaNode node, string parent)
        {
            var category = string.IsNullOrEmpty(parent) ? node.Name : parent + " / " + node.Name;
            foreach (var item in node.Items)
            {
                if (!LocalArchiveManifest.IsLabel(item.Id, 256)) continue;
                ids[item.Id] = ids.GetValueOrDefault(item.Id) + 1;
                if (protectedView && item.IsProtected) continue;
                var provider = StoreProviderBadgeHelper.GetBadgeText(item);
                var path = item.GetPrimaryFile()?.Path;
                var detail = string.Join(" · ", new[] { provider, category, path }.Where(value => !string.IsNullOrWhiteSpace(value)));
                var storedProduct = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveProduct);
                Guid? localProduct = storedProduct is { Length: 38 } && storedProduct.StartsWith("local:", StringComparison.Ordinal) &&
                    Guid.TryParseExact(storedProduct.AsSpan(6), "N", out var local) ? local : null;
                if (Create(LocalArchiveGameKind.Library, null, item.Id, item.Title, detail, StoreArchiveProduct(item), localProduct) is { } choice)
                    candidates.Add(choice);
            }
            foreach (var child in node.Children) Visit(child, category);
        }
    }

    private static GameArchiveProductKey? StoreArchiveProduct(MediaItem item)
    {
        if (DesktopItchWorkflow.ProductKey(item) is { } itch && ItchArchiveMetadata.IsProductKey(itch))
            return new(GameArchiveSource.Itch, itch);
        if (StoreGameIdentityHelper.TryGetIdentity(item, out var provider, out var product) &&
            string.Equals(provider, StoreProviderIds.Gog, StringComparison.OrdinalIgnoreCase) && GogInstallService.IsArchiveProductId(product))
            return new(GameArchiveSource.Gog, product);
        return null;
    }

    internal static string Describe(LocalArchiveGameLink? link, IReadOnlyDictionary<LocalArchiveGameKey, LocalArchiveGameChoice>? choices)
    {
        if (link == null) return LocalArchiveStrings.Get("LinkNone");
        if (!link.IsValid) return LocalArchiveStrings.Get("LinkInvalid");
        if (choices != null && choices.TryGetValue(link.Key, out var current)) return current.Label;
        return string.Join(" · ", new[] { link.TitleHint, Source(link.Key.Kind),
            LocalArchiveStrings.Get("LinkUnavailable") }.Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    // Preference only; the E7c.2c installation flow still confirms the concrete
    // item, target, platform, runner and prefix using its own safeguards.
    internal static HashSet<LocalArchiveGameKey> InstallationKeys(MediaItem item, DownloadSettings settings, Guid localArchive)
    {
        var keys = new HashSet<LocalArchiveGameKey>();
        Add(LocalArchiveGameKind.Library, null, item.Id);
        if (StoreArchiveProduct(item) is { } product)
        {
            if (product.Source == GameArchiveSource.Gog &&
                GogArchiveVolume.TryReadConfirmedIdentity(settings, out var token, out _) && Guid.TryParseExact(token, "N", out var archive))
                Add(LocalArchiveGameKind.Gog, archive, product.Id);
            if (product.Source == GameArchiveSource.Itch)
                Add(LocalArchiveGameKind.Itch, settings.ItchArchiveIdentity, product.Id);
        }
        else if (!StoreGameIdentityHelper.TryGetIdentity(item, out _, out _) &&
            StoreInstallationReceipt.ReadLocalArchive(item) is { Store: DownloadStore.Gog } installed &&
            GogArchiveVolume.TryReadConfirmedIdentity(settings, out var token, out _) && Guid.TryParseExact(token, "N", out var archive))
            Add(LocalArchiveGameKind.Gog, archive, installed.StoreGameId);
        if (item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveProduct) is { } local &&
            local.StartsWith("local:", StringComparison.Ordinal))
            Add(LocalArchiveGameKind.Local, localArchive, local[6..]);
        return keys;

        void Add(LocalArchiveGameKind kind, Guid? archive, string? id)
        {
            if (LocalArchiveGameLink.TryCreate(kind, archive, id) is { } link) keys.Add(link.Key);
        }
    }
}
