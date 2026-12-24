using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog.Auth;

namespace Retromind.Services.Stores.Gog;

internal sealed class GogArchiveOfferChanged() : IOException("The selected GOG installer offer has changed.");
internal sealed class GogArchivePublicationDeferred(DownloadReason reason) : IOException(GogArchiveVolume.Message(reason))
{
    internal DownloadReason Reason { get; } = reason;
}

public sealed partial class GogInstallService
{
    internal string? ArchiveAccount(object generation) =>
        _authService.GetCatalogAccountId(generation) is { Length: > 0 } id ? GogArchiveImportCheckpoint.Hash(id) : null;

    internal async Task<GogArchiveDestination> ResolveArchiveDestinationAsync(DownloadSettings settings,
        GogArchiveVolume volume, GogInstallerPackage package, string? baseGameId, CancellationToken ct,
        string? installPath = null, bool allowProviderLookup = true)
    {
        var parent = package.BaseProductId ?? (baseGameId != package.GameId ? baseGameId : null);
        var product = new GogArchiveProduct(package.GameId, package.ProductTitle ?? package.InstallerName, parent);
        var store = new GogArchiveManifestStore();
        var plan = await store.PlanDirectoryAsync(settings, product, ct: ct, implicitDestination: true).ConfigureAwait(false);
        GogArchiveProduct? baseProduct = null;
        if (allowProviderLookup && plan.Kind == GogArchiveDirectoryPlanKind.BaseProductNeeded && parent != null &&
            await _authService.GetValidAccessTokenAsync(ct).ConfigureAwait(false) is { Length: > 0 } token &&
            await ReadArchiveProductAsync(parent, token, ct, metadataOnly: true).ConfigureAwait(false) is
                { Title.Length: > 0, BaseProductId: null } metadata)
        {
            baseProduct = new(parent, metadata.Title, null);
            plan = await store.PlanDirectoryAsync(settings, product, baseProduct, ct, implicitDestination: true).ConfigureAwait(false);
        }
        if (plan.RelativePath is { } existing)
        {
            volume.VerifyPath(volume.Root);
            return new(settings, volume, product, baseProduct, existing, Implicit: true, InstallPath: installPath);
        }

        if (plan.Kind == GogArchiveDirectoryPlanKind.Collision)
            throw new GogArchivePublicationDeferred(DownloadReason.GogArchiveFolderConflict);
        if (plan.Kind is GogArchiveDirectoryPlanKind.AssignmentRequired or GogArchiveDirectoryPlanKind.BaseProductNeeded)
            throw new GogArchivePublicationDeferred(DownloadReason.ArchiveAssignmentRequired);
        throw new IOException("The GOG archive destination needs an explicit assignment.");
    }

    internal async Task<(GogInstallerPackage Package, GogAuthService.CatalogSession Session)> ResolveArchiveDownloadAsync(
        GogArchiveDownload plan, CancellationToken ct)
    {
        var session = await _authService.GetCatalogSessionAsync(ct).ConfigureAwait(false);
        if (session == null || ArchiveAccount(session.Generation) != plan.Account)
            throw new HttpRequestException("The selected GOG account is unavailable.", null, HttpStatusCode.Unauthorized);

        var token = session.AccessToken;
        var id = plan.Product.Id;
        var owned = await ReadOwnedProductIdsAsync(token, ct, requireOwnedList: true, metadataOnly: true).ConfigureAwait(false);
        if (!owned.Contains(id))
            throw new HttpRequestException("The installer is unavailable for this GOG account.", null, HttpStatusCode.Forbidden);

        EnsureCurrent();
        var data = await ReadArchiveProductAsync(id, token, ct, metadataOnly: true).ConfigureAwait(false);
        var parent = plan.Product.BaseProductId;
        if (data.BaseProductId != parent &&
            (data.BaseProductId != null || parent == null ||
             !(await ReadArchiveProductAsync(parent, token, ct, metadataOnly: true).ConfigureAwait(false)).DlcIds.Contains(id)))
            throw new GogArchiveOfferChanged();

        var exact = data.Groups.Where(item => item.Platform == plan.Platform && item.Language == plan.Language &&
            item.Id == plan.GroupId && item.HasConsistentFileList).Take(2).ToArray();
        if (exact.Length != 1)
            throw new GogArchiveOfferChanged();

        var group = exact[0];
        var files = new List<GogInstallerDownloadFile>(group.Parts.Length);
        var restricted = plan.Reason == GogArchiveDownloadReason.RestrictedArchiveOffer;
        var checksums = new Dictionary<string, GogArchiveChecksumResult>(StringComparer.Ordinal);
        foreach (var part in group.Parts)
        {
            EnsureCurrent();
            var (metadata, link) = await ResolveArchivePartAsync(part, token, checksums, () => { }, () => { }, ct)
                .ConfigureAwait(false);
            if (link == null || metadata.Name is not { } name)
                throw new GogInstallerChecksumException("GOG could not verify all parts of the chosen installer.", false);
            if (restricted && metadata.Md5 == null && metadata.Problem?.AllowsRestrictedDownload == true && (metadata.Size ?? part.Size) is > 0)
            {
                // The user explicitly accepted local integrity evidence. Never retry a rejected checksum
                // through the less restrictive regular installer metadata path.
                files.Add(new(link.DownloadUrl, name, metadata.Size ?? part.Size));
                continue;
            }
            if (metadata is not { Size: > 0, Md5.Length: 32 } || !metadata.Md5.All(Uri.IsHexDigit))
                throw new GogInstallerChecksumException("GOG could not verify all parts of the chosen installer.", false);
            files.Add(new(link.DownloadUrl, name, metadata.Size, link.ChecksumUrl)
            {
                Checksum = new GogDownloadChecksum(metadata.Size, metadata.Md5.ToUpperInvariant())
            });
        }

        EnsureCurrent();
        var package = new GogInstallerPackage(id, group.Platform, data.Title, group.Version, files)
        {
            ProductTitle = data.Title, BaseProductId = parent, GroupId = group.Id, Language = group.Language
        };
        _ = GogInstallerArchive.GetSafeFileNames(package);
        if (restricted == GogInstallerFingerprint.HasProviderIdentity(package) || GogInstallerArchive.GetRevision(package) != plan.ProviderRevision)
            throw new GogArchiveOfferChanged();
        return (package, session);

        void EnsureCurrent()
        {
            if (!_authService.IsSameCatalogAccount(session))
                throw new HttpRequestException("The GOG account changed.", null, HttpStatusCode.Unauthorized);
        }
    }

    internal bool IsArchiveAccountCurrent(GogAuthService.CatalogSession session) => _authService.IsSameCatalogAccount(session);
}
