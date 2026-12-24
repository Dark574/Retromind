using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;

namespace Retromind.Services.Downloads;

internal sealed record StoreInstallationReceipt(string Token, string Revision, string PathHash)
{
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal bool IsValid => Guid.TryParseExact(Token, "N", out _) &&
        IsHash(Revision) && IsHash(PathHash);

    private static bool IsHash(string? value) =>
        value is { Length: 64 } && System.Linq.Enumerable.All(value, Uri.IsHexDigit);

    internal static InstalledGameVersion? ReadLocalArchive(MediaItem item)
    {
        var fields = item.CustomFields;
        if (fields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveProduct) is not { } identity ||
            !(identity.StartsWith("gog:", StringComparison.Ordinal) && GogInstallService.IsArchiveProductId(identity[4..]) ||
                identity.StartsWith("local:", StringComparison.Ordinal) && Guid.TryParseExact(identity[6..], "N", out _)) ||
            fields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveInstallReceipt)?.Split(':') is not [var token, var revision, var platform] ||
            platform is not ("linux" or "windows") ||
            (fields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath) ??
                fields.GetValueOrDefault(CustomFieldKeyHelper.LocalInstallDirectory)) is not { } path)
            return null;
        var receipt = new StoreInstallationReceipt(token, revision, Hash(path));
        if (!receipt.IsValid)
            return null;
        if (identity.StartsWith("local:", StringComparison.Ordinal))
        {
            var package = fields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchivePackage);
            return Guid.TryParseExact(package, "N", out _) ? new(item.Id, DownloadStore.Local, identity[6..], revision,
                platform, CanMatchUpdateRevision: false, Receipt: receipt, ArchiveGeneration: package) : null;
        }
        return new(item.Id, DownloadStore.Gog, identity[4..], revision, platform, CanMatchUpdateRevision: false, Receipt: receipt);
    }

    internal static InstalledGameVersion? ReadLocalArchiveDlc(MediaItem item, GogDlcInstallationState dlc)
    {
        if (dlc.Incomplete || dlc.Platform is not ("linux" or "windows") ||
            dlc.InstallationReceipt == null || dlc.InstalledLocalRevision == null)
            return null;
        var path = dlc.LocalInstallPathHash;
        if (path == null && ReadLocalArchive(item) is { Store: DownloadStore.Gog, Receipt: { } main } installed && dlc.Platform == installed.Platform)
            path = main.PathHash;
        if (path == null)
            return null;
        var receipt = new StoreInstallationReceipt(dlc.InstallationReceipt, dlc.InstalledLocalRevision, path);
        return receipt.IsValid ? new(item.Id, DownloadStore.Gog, dlc.ProductId, dlc.InstalledLocalRevision, dlc.Platform,
            CanMatchUpdateRevision: false, Receipt: receipt) : null;
    }

    internal static InstalledGameVersion? ReadDlc(MediaItem item, GogDlcInstallationState dlc)
    {
        var path = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath);
        var providerVerified = GogInstallerFingerprint.IsProviderSignature(dlc.InstalledProviderSignature);
        if (dlc.Incomplete || !Guid.TryParseExact(dlc.InstallationReceipt, "N", out _) ||
            !providerVerified && !IsHash(dlc.InstalledLocalRevision) || string.IsNullOrWhiteSpace(path) ||
            GogMediaItemStateHelper.TryGetGameId(item) == null || dlc.Platform is not ("linux" or "windows") ||
            item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPlatform) != dlc.Platform)
            return null;
        var revision = providerVerified ? GogInstallerArchive.GetRevision(dlc.InstalledVersion, dlc.InstalledProviderSignature) :
            dlc.InstalledLocalRevision!;
        return new(item.Id, DownloadStore.Gog, dlc.ProductId, revision, dlc.Platform,
            CanMatchUpdateRevision: providerVerified, Receipt: new(dlc.InstallationReceipt!, revision, Hash(path)));
    }

    internal static InstalledGameVersion? Read(MediaItem item)
    {
        var fields = item.CustomFields;
        var manualProduct = fields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchArchiveProduct);
        var manual = StoreProviderBadgeHelper.GetProviderId(item) == StoreProviderBadgeHelper.ItchProviderId &&
            ItchArchiveMetadata.IsProductKey(manualProduct);
        var hasProviderIdentity = StoreGameIdentityHelper.TryGetIdentity(item, out var provider, out var gameId);
        if (!manual && (!StoreGameIdentityHelper.HasStoredIdentity(item) || !hasProviderIdentity))
            return null;
        if (manual) gameId = manualProduct!;
        var token = fields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallationReceipt);
        var path = fields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath);
        var version = fields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledVersion);
        if (!Guid.TryParseExact(token, "N", out _) || string.IsNullOrWhiteSpace(path))
            return null;

        if (provider == StoreProviderBadgeHelper.EpicProviderId && !string.IsNullOrWhiteSpace(version))
        {
            var revision = Hash(version);
            return new(item.Id, DownloadStore.Epic, gameId, revision, "windows",
                Receipt: new(token!, revision, Hash(path)));
        }

        var platform = fields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPlatform);
        if (provider == StoreProviderBadgeHelper.ItchProviderId && platform != null && ItchPlatform.IsSupported(platform) && IsHash(version))
        {
            return new(item.Id, DownloadStore.Itch, gameId, version!, platform,
                Receipt: new(token!, version!, Hash(path)));
        }
        if (provider == StoreProviderBadgeHelper.GogProviderId && platform is "linux" or "windows")
        {
            var signature = fields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledInstallerSignature);
            if (!string.IsNullOrWhiteSpace(version) || !string.IsNullOrWhiteSpace(signature))
            {
                var revision = GogInstallerArchive.GetRevision(version, signature);
                return new(item.Id, DownloadStore.Gog, gameId, revision, platform,
                    Receipt: new(token!, revision, Hash(path)));
            }
        }

        return null;
    }
}
