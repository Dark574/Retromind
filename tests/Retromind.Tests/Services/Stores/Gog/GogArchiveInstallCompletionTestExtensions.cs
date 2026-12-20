using Retromind.Models;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

internal static class GogArchiveInstallCompletionTestExtensions
{
    internal static GogArchiveInstallCompletion? HistoricalCompletion(GogArchivePackageReceipt receipt, GogArchiveInstallAuthorization? authorization) =>
        authorization != null && receipt.InstallCleanup?.Operation == authorization.Operation && receipt.CleanupConsent == authorization.Consent
            ? new(authorization.Target, authorization.Consent, authorization.Operation, receipt.Assignment.ProductId,
                GogInstallerArchive.GetPlatformName(receipt.Platform), receipt.PackageRevision, receipt.GenerationId)
            : null;

    internal static GogArchiveInstallCompletion HistoricalSeparateCompletion(GogArchivePackageReceipt receipt,
        GogArchiveInstallAuthorization authorization, DownloadSettings settings) =>
        new(GogArchiveTarget.Capture(settings), receipt.CleanupConsent!.Value, receipt.InstallCleanup!.Operation,
            receipt.Assignment.ProductId, GogInstallerArchive.GetPlatformName(receipt.Platform), receipt.PackageRevision,
            receipt.GenerationId, Supersedes: true);

    internal static async Task<bool> CompleteInstallCleanupAsync(this GogArchiveManifestStore store, DownloadSettings settings,
        GogArchiveInstallAuthorization authorization, string productId, string revision)
    {
        var overview = await store.LoadOverviewAsync(settings);
        var matches = overview.Receipts.Where(receipt => receipt.Assignment.ProductId == productId &&
            receipt.PackageRevision == revision && GogArchiveInstallCompletionTestExtensions.HistoricalCompletion(receipt, authorization) != null).ToArray();
        if (matches is not [var match])
            return false;
        var proof = new GogArchiveLibraryCompletion(GogArchiveInstallCompletionTestExtensions.HistoricalCompletion(match, authorization)!, "game",
            new(Guid.NewGuid().ToString("N"), revision, new string('A', 64)),
            IsDlc: match.Assignment.BaseProductId != null, Published: true);
        var result = await store.RunCompletionCleanupAsync(settings, [], [proof], () => true, transferOnly: true);
        return result.Installations.Contains(proof);
    }
}
