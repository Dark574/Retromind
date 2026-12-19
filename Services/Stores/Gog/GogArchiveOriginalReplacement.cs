using System;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

// Queue snapshots contain identities and variants only. File evidence stays in the archive.
internal sealed record GogOriginalClaim(Guid Revision, string ProductId, GogOriginalVariant Variant);
internal sealed record GogOriginalScope(Guid Operation, ImmutableArray<GogOriginalClaim> Claims,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OriginalsOnly = false)
{
    internal bool IsValid => Operation != Guid.Empty && !Claims.IsDefaultOrEmpty &&
        Claims.All(c => c != null && c.Revision != Guid.Empty && GogInstallService.IsArchiveProductId(c.ProductId) &&
            c.Variant?.IsValid == true) && Claims.DistinctBy(c => c.Revision).Count() == Claims.Length;

    internal bool CanShareVariant => Claims.Select(claim => claim.Variant.Platform).Distinct().Take(2).Count() == 1 &&
        Claims.Select(claim => claim.Variant.Language).OfType<string>().Distinct(StringComparer.Ordinal).Take(2).Count() <= 1 &&
        Claims.Select(claim => claim.Variant.Group).OfType<string>().Distinct(StringComparer.Ordinal).Take(2).Count() <= 1;

    internal GogOriginalScope? For(string product, GogOriginalVariant variant)
    {
        var matches = Claims.Where(c => c.ProductId == product && c.Variant.Allows(variant)).ToImmutableArray();
        return matches.IsEmpty ? null : this with { Claims = matches };
    }
}

internal sealed record GogOriginalReplacement(Guid Revision, GogArchiveInstallerReference Installer, string? Generation, int FileCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogArchiveCleanupProgress? Progress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogReviewedOriginalEvidence? Reviewed = null);
internal sealed record GogReviewedOriginalEvidence(string Fingerprint, LinuxFileSystemHelper.FileStamp ManifestStamp,
    Guid? DecisionRevision, ImmutableArray<GogOriginalPart> Parts);
internal enum GogOriginalCompletion { DirectInstallation, QueuedInstallation, ArchiveOrder, QueuedDownload, PreparedInstallation, ReappliedDlc, ReviewedRemoval }
internal sealed record GogOriginalPublication(Guid Operation, GogOriginalCompletion Completion,
    ImmutableArray<GogOriginalReplacement> Originals, bool QueueCompleted = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PreparedConsent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OriginalsOnly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CleanupAuthorityRetired = false)
{
    internal bool AuthorizesCleanup(GogArchivePackageReceipt receipt, Guid? consent) =>
        !CleanupAuthorityRetired && consent != null && (PreparedConsent ?? receipt.EffectiveCleanupConsent) == consent;
}

// A manual installation owns its own approval snapshot, independent of the earlier download.
internal sealed record GogPreparedOriginalInstall(Guid Consent, string? Generation, DateTimeOffset? VerifiedUtc, GogOriginalScope Scope,
    StoreInstallationReceipt? Applied = null)
{
    internal GogPreparedOriginalInstall? Confirm(InstalledGameVersion installed) =>
        installed.PreparedOriginalOperation == Scope.Operation && installed.CanMatchUpdateRevision &&
        installed.Receipt is { IsValid: true } proof && proof.Revision == installed.Revision
            ? this with { Applied = proof } : null;

    internal Guid? Match(GogInstallerPackage package) =>
        GogInstallerFingerprint.HasProviderIdentity(package) && Scope.Claims.Any(claim =>
            claim.ProductId == package.GameId && claim.Variant.Allows(new(package.Platform,
                GogInstallerFingerprint.NormalizeLanguage(package.Language), package.GroupId)))
            ? Scope.Operation : null;
}


// The queue captures these claims before starting the prepared base installer. Each DLC
// publishes and confirms its own replacement using the regular installation receipt path.
internal sealed record GogPreparedDlcApprovals(Guid Consent, GogOriginalScope Scope)
{
    internal GogArchiveInstallAuthorization? Authorize(GogInstallerPackage package, string baseProduct,
        DownloadSettings settings, GogArchiveInstallAuthorization? originalAuthorization)
    {
        if (package.GameId == baseProduct || package.BaseProductId != null && package.BaseProductId != baseProduct ||
            !GogInstallerFingerprint.HasProviderIdentity(package) ||
            Scope.For(package.GameId, new(package.Platform, GogInstallerFingerprint.NormalizeLanguage(package.Language),
                package.GroupId ?? string.Empty)) is not { } allowed)
            return null;

        return new(Scope.Operation, GogArchiveTarget.Capture(settings), Consent,
            allowed with { OriginalsOnly = originalAuthorization?.Consent != Consent ||
                originalAuthorization.OriginalScope?.OriginalsOnly == true },
            GogOriginalCompletion.ReappliedDlc,
            originalAuthorization?.Consent == Consent ? originalAuthorization.ImportedCleanupConsent : null);
    }
}
