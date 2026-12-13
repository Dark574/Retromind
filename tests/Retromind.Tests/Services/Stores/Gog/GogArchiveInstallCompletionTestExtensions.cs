using Retromind.Models;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

internal static class GogArchiveInstallCompletionTestExtensions
{
    internal static async Task<bool> CompleteInstallCleanupAsync(this GogArchiveManifestStore store, DownloadSettings settings,
        GogArchiveInstallAuthorization authorization, string productId, string revision)
    {
        var overview = await store.LoadOverviewAsync(settings);
        var matches = overview.Receipts.Where(receipt => receipt.Assignment.ProductId == productId &&
            receipt.PackageRevision == revision && GogArchiveInstallCompletion.From(receipt, authorization) != null).ToArray();
        if (matches is not [var match])
            return false;
        var proof = new GogArchiveLibraryCompletion(GogArchiveInstallCompletion.From(match, authorization)!, "game",
            new(Guid.NewGuid().ToString("N"), revision, new string('A', 64)),
            IsDlc: match.Assignment.BaseProductId != null, Published: true);
        var result = await store.RunCompletionCleanupAsync(settings, [], [proof], () => true, transferOnly: true);
        return result.Installations.Contains(proof);
    }
}
