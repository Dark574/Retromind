using System;
using System.Linq;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveInstallCompletion(GogArchiveTarget Target, Guid Consent, Guid Operation,
    string ProductId, string Platform, string Revision, string Generation)
{
    internal bool IsValid => Target is { IsValid: true, IsConfirmed: true } && Consent != Guid.Empty &&
        Operation != Guid.Empty && GogInstallService.IsArchiveProductId(ProductId) && Platform is "windows" or "linux" &&
        IsDigest(Revision) && IsDigest(Generation);

    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal static GogArchiveInstallCompletion? From(GogArchivePackageReceipt receipt, GogArchiveInstallAuthorization? authorization) =>
        authorization != null && receipt.InstallCleanup?.Operation == authorization.Operation &&
        receipt.CleanupConsent == authorization.Consent
            ? new(authorization.Target, authorization.Consent, authorization.Operation, receipt.Assignment.ProductId,
                GogInstallerArchive.GetPlatformName(receipt.Platform), receipt.PackageRevision, receipt.GenerationId)
            : null;

    internal bool Matches(GogArchivePackageReceipt receipt) => receipt.InstallCleanup?.Operation == Operation &&
        receipt.CleanupConsent == Consent && receipt.Assignment.ProductId == ProductId &&
        GogInstallerArchive.GetPlatformName(receipt.Platform) == Platform &&
        receipt.PackageRevision == Revision && receipt.GenerationId == Generation;
}

internal sealed record GogArchiveLibraryCompletion(GogArchiveInstallCompletion Archive, string ItemId,
    StoreInstallationReceipt Installation, bool IsDlc, bool Published = false)
{
    internal bool IsValid => Archive?.IsValid == true && Installation?.IsValid == true &&
        Archive.Revision == Installation.Revision && DownloadQueueStore.IsIdentifier(ItemId);

    internal bool Matches(InstalledGameVersion installed) => ItemId == installed.ItemId &&
        installed.Store == DownloadStore.Gog && Archive.ProductId == installed.StoreGameId &&
        Archive.Platform == installed.Platform && Installation == installed.Receipt;
}
