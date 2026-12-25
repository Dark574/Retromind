using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.Services.Stores.Gog;

// Only durable provider identity is shared with the two update projections.
// Signed download links remain in the installation/download workflow.
internal sealed record GogObservedOffer(object Account, GogArchiveProduct Product, GogArchiveOffer Offer, DateTimeOffset CheckedAt, bool FromArchive = false,
    bool UnambiguousLanguageOffer = false, bool OnlyPlatformOffer = false, string? FileList = null)
{
    internal GogInstallerPackage ToPackage() => new(Product.Id, Offer.Platform, Product.Title, Offer.VersionLabel,
        Offer.Files.Select(part => new GogInstallerDownloadFile("", part.Name, part.Size)
        {
            Checksum = new GogDownloadChecksum(part.Size, part.Md5)
        }).ToArray())
    {
        Language = Offer.Language, GroupId = Offer.GroupId, ProductTitle = Product.Title,
        BaseProductId = Product.BaseProductId, OfferCheckedAt = CheckedAt,
        UnambiguousLanguageOffer = UnambiguousLanguageOffer, OnlyPlatformOffer = OnlyPlatformOffer
    };
}

public sealed partial class GogInstallService
{
    private readonly object _offerLock = new();
    private readonly Dictionary<(string Product, GogInstallPlatform Platform), Dictionary<string, GogObservedOffer>> _updateOffers = [];
    private object? _offerAccount;
    // Coalesce overlapping checks, while explicit later checks can obtain a fresh offer.
    private static readonly TimeSpan SharedUpdateWindow = TimeSpan.FromSeconds(15);
    internal SemaphoreSlim UpdateOfferGate { get; } = new(1, 1);
    internal event Action<GogObservedOffer>? OfferObserved;

    internal GogObservedOffer? FindUpdateOffer(string product, GogInstallPlatform platform, string? language,
        string? group = null, string? version = null, bool recent = false, bool? fromArchive = null)
    {
        lock (_offerLock)
        {
            if (!ReferenceEquals(_offerAccount, _authService.CatalogAccountGeneration)) return null;
            if (!_updateOffers.TryGetValue((product, platform), out var offers)) return null;
            var matches = offers.Values.Where(item =>
                (fromArchive == null || item.FromArchive == fromArchive) && (language == null || item.Offer.Language == language) && (group == null || item.Offer.GroupId == group) &&
                (version == null || item.Offer.VersionLabel == version) && (!recent || DateTimeOffset.UtcNow - item.CheckedAt <= SharedUpdateWindow))
                .Take(2).ToArray();
            return matches is [var match] ? match : null;
        }
    }

    internal void PublishUpdateOffer(GogObservedOffer observed)
    {
        lock (_offerLock)
        {
            if (!ReferenceEquals(observed.Account, _authService.CatalogAccountGeneration)) return;
            if (!ReferenceEquals(_offerAccount, observed.Account))
            {
                _updateOffers.Clear();
                _offerAccount = observed.Account;
            }
            var offer = observed.Offer;
            var key = (observed.Product.Id, offer.Platform);
            if (!_updateOffers.TryGetValue(key, out var variants))
            {
                if (_updateOffers.Count >= 32768) _updateOffers.Remove(_updateOffers.Keys.First());
                _updateOffers[key] = variants = new(StringComparer.Ordinal);
            }
            if (variants.TryGetValue(offer.Language, out var previous) &&
                (previous.CheckedAt > observed.CheckedAt || previous.CheckedAt == observed.CheckedAt &&
                 (previous.Product.BaseProductId != null || observed.Product.BaseProductId == null))) return;
            variants[offer.Language] = observed;
        }
        OfferObserved?.Invoke(observed);
    }

    internal static string? UpdateFileListKey(IReadOnlyCollection<ArchivePart> parts) =>
        parts.Count > 0 && parts.All(part => part is { Id.Length: > 0, Size: > 0, Downlink.Length: > 0, Metadata.Length: > 0 }) &&
        parts.Select(part => part.Id).Distinct(StringComparer.Ordinal).Count() == parts.Count
            ? GogArchiveManifestStore.CheckKey(parts.OrderBy(part => part.Id, StringComparer.Ordinal).Select(part => part.Metadata).ToArray())
            : null;

    private GogInstallerPackage ObserveResolvedOffer(GogInstallerPackage package, object generation, bool unambiguous, string? fileList)
    {
        if (!unambiguous || !IsArchiveProductId(package.GameId) || string.IsNullOrEmpty(package.GroupId) ||
            GogInstallerFingerprint.NormalizeLanguage(package.Language) is not { Length: > 0 } language ||
            package.Files.Count == 0 || package.Files.Any(part => part.FileName == null || part.Checksum is not { TotalSize: > 0, Md5.Length: 32 } checksum || !checksum.Md5.All(Uri.IsHexDigit)))
            return package;
        var checkedAt = DateTimeOffset.UtcNow;
        var offer = new GogArchiveOffer(package.Platform, language, package.GroupId,
            GogInstallerFingerprint.NormalizeVersion(package.Version), package.Files.Select(part =>
                new GogArchiveOfferPart(part.FileName!, part.Checksum!.TotalSize!.Value, part.Checksum.Md5!.ToUpperInvariant()))
                .OrderBy(part => part.Name, StringComparer.Ordinal).ToImmutableArray());
        PublishUpdateOffer(new(generation, new(package.GameId, package.ProductTitle ?? package.InstallerName, package.BaseProductId), offer, checkedAt,
            UnambiguousLanguageOffer: package.UnambiguousLanguageOffer, OnlyPlatformOffer: package.OnlyPlatformOffer, FileList: fileList));
        return package with { OfferCheckedAt = checkedAt };
    }

    internal async Task<GogInstallerPackage?> ResolveConfirmedDlcUpdatePackageAsync(string product, string parent,
        GogInstallPlatform platform, string? language, CancellationToken ct)
    {
        var package = await ResolveUpdatePackageAsync(product, platform, language, ct).ConfigureAwait(false);
        if (package == null || package.BaseProductId != null && package.BaseProductId != parent) return null;
        // The caller has just resolved the parent's owned DLC catalogue.
        // Confirm that relationship in the URL-free observation as well.
        if (FindUpdateOffer(product, platform, GogInstallerFingerprint.NormalizeLanguage(package.Language)) is { } known &&
            known.CheckedAt == package.OfferCheckedAt && known.Product.BaseProductId == null)
            PublishUpdateOffer(known with { Product = known.Product with { BaseProductId = parent } });
        return package with { BaseProductId = parent };
    }

    internal async Task<GogInstallerPackage?> ResolveUpdatePackageAsync(string product, GogInstallPlatform platform,
        string? language, CancellationToken ct)
    {
        language = GogInstallerFingerprint.NormalizeOptionalLanguage(language);
        await UpdateOfferGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ResolveInstallerPackageAsync(product, platform, language, ct, reuseCheckedOffer: true).ConfigureAwait(false);
        }
        finally { UpdateOfferGate.Release(); }
    }
}
