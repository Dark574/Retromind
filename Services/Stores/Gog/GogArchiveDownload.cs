using System;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json.Serialization;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveTarget(string? Directory, string? Identity,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SharedPosition = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SharedMountDepth = 0)
{
    internal static GogArchiveTarget Capture(DownloadSettings settings) =>
        new(settings.EffectiveGogArchiveDirectory, settings.GogArchiveIdentity,
            settings.GameArchiveRoot != null ? settings.GameArchivePosition : null, settings.GameArchiveRoot != null ? settings.GameArchiveMountDepth : 0);

    internal bool MatchesLocalArchive(GogArchiveTarget? other) => other != null && Identity == other.Identity &&
        (SharedPosition == null && other.SharedPosition == null || this == other);

    internal DownloadSettings ToSelection() => new()
    {
        GogArchiveDirectory = SharedPosition == null ? Directory : null,
        GogArchiveIdentity = Identity,
        GameArchiveRoot = SharedPosition != null ? System.IO.Path.GetDirectoryName(Directory!) : null,
        GameArchivePosition = SharedPosition, GameArchiveMountDepth = SharedMountDepth
    };

    internal bool IsConfirmed => Identity is { } value && value.Split(':') is ["v1", var id, var depth] &&
        Guid.TryParseExact(id, "N", out _) && int.TryParse(depth, out var number) && number is >= -1 and <= 1024;

    internal bool IsValid => (Directory == null || Directory.Length <= 4096 && !Directory.Any(char.IsControl)) &&
        (Identity == null || IsConfirmed) &&
        (SharedPosition == null ? SharedMountDepth == 0 : SharedPosition is { Length: > 0 and <= 256 } &&
            Directory != null && System.IO.Path.GetFileName(Directory) == DownloadSettings.GogArchiveFolder &&
            System.IO.Path.GetDirectoryName(Directory) is { Length: > 0 } && IsConfirmed && SharedMountDepth is >= -1 and <= 1024);
}

internal enum GogArchiveDownloadReason { FirstArchive, AdditionalVariant, ArchiveOffer, UpdateVariant, ManualVariantUpdate }

internal sealed record GogArchiveDownload(GogArchiveTarget Target, string Account, GogArchiveProduct Product,
    GogArchiveProduct? BaseProduct, string RelativeDirectory, GogInstallPlatform Platform, string Language, string GroupId,
    string ProviderRevision, ImmutableArray<string> Generations, GogArchiveDownloadReason Reason, Guid? CleanupConsent = null,
    Guid? CleanupInstallation = null, GogOriginalScope? OriginalScope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ImportedCleanupConsent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PublicationBased = false)
{
    internal bool IsValid => Target is { IsConfirmed: true, IsValid: true } && IsDigest(Account) &&
        Product != null && GogInstallService.IsArchiveProductId(Product.Id) && ValidTitle(Product.Title) &&
        (Product.BaseProductId == null || GogInstallService.IsArchiveProductId(Product.BaseProductId) &&
            Product.BaseProductId != Product.Id) &&
        (BaseProduct == null || BaseProduct.Id == Product.BaseProductId && BaseProduct.BaseProductId == null && ValidTitle(BaseProduct.Title)) &&
        GogArchiveManifestStore.IsRelativeDirectory(RelativeDirectory) && Enum.IsDefined(Platform) &&
        Language is { Length: > 0 and <= 32 } && !Language.Any(char.IsControl) &&
        GroupId is { Length: > 0 and <= 128 } && !GroupId.Any(char.IsControl) &&
        IsDigest(ProviderRevision) && Enum.IsDefined(Reason) && !Generations.IsDefault &&
        Generations.Length <= 128 && Generations.All(IsDigest) &&
        CleanupConsent != Guid.Empty && (!PinsPredecessors || Generations.Length != 0) &&
        (CleanupConsent == null || Reason == GogArchiveDownloadReason.UpdateVariant || OriginalScope != null) &&
        (Reason != GogArchiveDownloadReason.ManualVariantUpdate ||
            CleanupInstallation == null && (OriginalScope == null || OriginalScope.OriginalsOnly)) &&
        (OriginalScope == null || OriginalScope.IsValid && CleanupConsent != null && OriginalScope.Claims.All(c =>
            c.ProductId == Product.Id && c.Variant.Allows(new(Platform, Language, GroupId)))) &&
        (CleanupInstallation == null || CleanupInstallation != Guid.Empty && CleanupConsent != null) &&
        (!PublicationBased || CleanupInstallation == null && OriginalScope == null) &&
        (ImportedCleanupConsent == null || ImportedCleanupConsent != Guid.Empty && CleanupConsent != null &&
            Reason == GogArchiveDownloadReason.UpdateVariant);

    internal bool PinsPredecessors => Reason is GogArchiveDownloadReason.UpdateVariant or GogArchiveDownloadReason.ManualVariantUpdate;

    internal bool SameVariant(GogArchiveDownload other) => Target == other.Target && Account == other.Account &&
        Product.Id == other.Product.Id && Platform == other.Platform && Language == other.Language && GroupId == other.GroupId;

    internal bool SamePackage(GogArchiveDownload other) => Target == other.Target && Account == other.Account &&
        Product.Id == other.Product.Id && Platform == other.Platform && Language == other.Language &&
        ProviderRevision == other.ProviderRevision;

    private static bool ValidTitle(string? title) => title is { Length: > 0 and <= 512 } && !title.Any(char.IsControl);
    private static bool IsDigest(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
}

internal sealed record GogArchiveInstallAuthorization(Guid Operation, GogArchiveTarget Target, Guid Consent,
    GogOriginalScope? OriginalScope = null, GogOriginalCompletion Completion = GogOriginalCompletion.DirectInstallation,
    Guid? ImportedCleanupConsent = null, bool PublicationBased = false) : IAsyncDisposable
{
    public System.Threading.Tasks.ValueTask DisposeAsync() => OriginalScope != null && Completion == GogOriginalCompletion.DirectInstallation
        ? new(new GogArchiveManifestStore().FinishDirectPlanAsync(this)) : default;

    internal static GogArchiveInstallAuthorization? Capture(DownloadSettings settings, Guid operation, bool publicationBased = false)
    {
        var target = GogArchiveTarget.Capture(settings);
        return target.IsConfirmed && settings.GogCleanupArchiveId is { } id &&
            settings.CleanupConsentFor(id) is { } consent
            ? new(operation, target, consent, ImportedCleanupConsent: settings.ConfirmedGogImportedCleanupConsent,
                PublicationBased: publicationBased) : null;
    }

    internal static async System.Threading.Tasks.Task<GogArchiveInstallAuthorization?> CaptureAsync(DownloadSettings settings,
        System.Collections.Generic.IReadOnlyCollection<string> products)
    {
        if (Capture(settings, Guid.NewGuid()) is not { } authorization) return null;
        var scope = await new GogArchiveManifestStore().RecordDirectPlanAsync(settings, authorization.Operation, products).ConfigureAwait(false);
        return authorization with { OriginalScope = scope };
    }

    internal bool Matches(DownloadSettings settings, string archiveId) =>
        Target == GogArchiveTarget.Capture(settings) && settings.CleanupConsentFor(archiveId) == Consent;
}
