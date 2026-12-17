using System;
using System.Linq;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveDlcStatus { Confirmed, Unknown, WrongProduct, WrongPlatform, WrongLanguage, Unavailable }

internal static class GogArchiveDlcChoice
{
    internal static GogArchiveDlcStatus Classify(GogArchivePackageReceipt main, GogArchivePackageReceipt addon,
        bool available, bool preparedTogether)
    {
        if (main.Assignment.BaseProductId != null || addon.Assignment.ProductId == main.Assignment.ProductId ||
            addon.ArchiveId != main.ArchiveId || addon.Assignment.BaseProductId != main.Assignment.ProductId)
            return GogArchiveDlcStatus.WrongProduct;
        if (addon.Platform != main.Platform)
            return GogArchiveDlcStatus.WrongPlatform;
        if (!MatchesLanguage(main.Language, addon))
            return GogArchiveDlcStatus.WrongLanguage;
        if (!available || GogArchiveManifestStore.LocalInstallEntry(addon) == null)
            return GogArchiveDlcStatus.Unavailable;
        return preparedTogether ? GogArchiveDlcStatus.Confirmed : GogArchiveDlcStatus.Unknown;
    }

    internal static bool MatchesLanguage(string? main, GogArchivePackageReceipt addon)
    {
        var language = GogInstallerFingerprint.NormalizeLanguage(addon.Language);
        return addon.Evidence == GogArchiveReceiptEvidence.Provider && language is "all" or "neutral" ||
            language.Length != 0 && language == GogInstallerFingerprint.NormalizeLanguage(main);
    }

    internal static bool AppliedBaseMatches(GogPreparedInstallPlan previous, GogArchivePackageReceipt main) =>
        previous is { Local: null, IsApplied: true } && Matches(previous.Base, main);

    internal static bool Matches(GogPreparedInstallComponent part, GogArchivePackageReceipt receipt) =>
        part.State == GogInstallComponentState.Applied && part.Product == receipt.Assignment.ProductId &&
        part.Revision == receipt.PackageRevision && part.Archive is { } source &&
        source.Archive == receipt.ArchiveId && source.Generation == receipt.GenerationId &&
        source.Binding == GogArchiveManifestStore.CheckReceiptKey(receipt);

    internal static string CompatibilityBinding(GogPreparedInstallComponent main, GogPreparedInstallComponent addon) =>
        GogArchiveManifestStore.CheckKey(new { Main = main.Archive, Addon = addon.Archive, main.Product, AddonId = addon.Product });

    internal static string StandaloneBinding(GogPreparedInstallComponent addon, string scope) =>
        GogArchiveManifestStore.CheckKey(new { scope, addon.Archive, addon.Parent, addon.Product, addon.Revision, addon.Requires });
}
