using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

// A confirmed content observation is held by the archive manifest. This file's
// offer is only a comparison input, even when a check is repeated or restored.
internal enum ItchArchiveUpdateStatus { Unchecked, Current, UpdateAvailable, NotComparable, MetadataError }

internal enum ItchArchiveUpdateReason
{
    Unchecked, Unassigned, GameOnly, ManualContent, External, MissingPackage,
    SameBuild, NewBuild, NewBuildVersionConflict, OlderBuild, UnknownBuildOrder, ConflictingBuild,
    SameValidator, ChangedValidator, ChangedSize, SameMetadata, ChangedMetadata,
    InsufficientMetadata, UploadMissing, VariantChanged, AmbiguousUpload, UnavailableBuild,
    Failed, ChangedArchive
}

internal sealed record ItchArchiveVariant(string Product, long? Game, long? Upload, string Platform,
    string? Channel, ItchArchiveOrigin Origin)
{
    internal static ItchArchiveVariant From(ItchArchiveStore.Entry entry) =>
        new(entry.ProductKey, entry.Association.GameId, entry.Association.UploadId, entry.Receipt.Platform,
            entry.Association.Offer?.Channel, entry.Receipt.Origin);

    internal bool CanCheck => Game > 0 && Upload > 0;
    internal bool IsValid => ItchArchiveMetadata.IsProductKey(Product) && Game > 0 && Upload > 0 &&
        ItchPlatform.IsSupported(Platform) && ItchArchiveMetadata.ValidLabel(Channel) && Enum.IsDefined(Origin);
}

internal sealed record ItchArchiveOnlineOffer(long? Build, ItchArchiveOffer Metadata,
    ItchPackageTransfer.PartialIdentity? Validator, Dictionary<long, long>? PriorBuildNumbers = null)
{
    internal bool IsValid => Build is null or > 0 && Metadata?.IsValid == true &&
        (Validator == null || Validator.Length is > 0 and <= ItchPackageTransfer.MaxPackageBytes &&
            ItchPackageTransfer.IsValidHash(Validator.Validator) && ItchPackageTransfer.IsValidHash(Validator.Resource)) &&
        (PriorBuildNumbers == null || PriorBuildNumbers.Count <= 8 && PriorBuildNumbers.All(pair => pair.Key > 0 && pair.Value > 0));
}

internal sealed record ItchArchiveCheck(ItchArchiveVariant Variant, string[] Basis, DateTimeOffset StartedAt,
    DateTimeOffset? SucceededAt, ItchArchiveOnlineOffer? Offer, ItchArchiveUpdateReason Reason,
    ItchFailure? Failure = null, DateTimeOffset? FailedAt = null, int AlternativeUploads = 0, DateTimeOffset? RetryAt = null)
{
    internal bool IsValid => Variant?.IsValid == true && Basis is { Length: > 0 and <= ItchArchiveStore.MaxPackages } &&
        Basis.All(ItchPackageTransfer.IsValidHash) && StartedAt != default && AlternativeUploads >= 0 &&
        Enum.IsDefined(Reason) && (RetryAt == null || Failure == ItchFailure.RateLimited) && (Failure == null ? FailedAt == null : Enum.IsDefined(Failure.Value) && FailedAt != null) &&
        (SucceededAt == null ? Offer == null && Failure != null && Reason == ItchArchiveUpdateReason.Failed :
            Offer == null ? Reason is ItchArchiveUpdateReason.UploadMissing or ItchArchiveUpdateReason.VariantChanged or
                ItchArchiveUpdateReason.AmbiguousUpload or ItchArchiveUpdateReason.UnavailableBuild or ItchArchiveUpdateReason.ConflictingBuild :
                Offer.IsValid && Reason == ItchArchiveUpdateReason.Unchecked && Offer.Metadata.Channel == Variant.Channel &&
                (Variant.Origin == ItchArchiveOrigin.Manual || (Variant.Origin == ItchArchiveOrigin.Wharf) == (Offer.Build != null)));

}

internal sealed record ItchArchiveUpdate(ItchArchiveUpdateStatus Status, ItchArchiveUpdateReason Reason,
    DateTimeOffset? CheckedAt = null, ItchFailure? Failure = null, DateTimeOffset? FailedAt = null,
    ItchArchiveOnlineOffer? Offer = null, int AlternativeUploads = 0, DateTimeOffset? RetryAt = null)
{
    internal static ItchArchiveUpdate Evaluate(ItchArchiveVariant variant, IReadOnlyList<ItchArchiveStore.Entry> entries,
        ItchArchiveCheck? check)
    {
        if (!variant.CanCheck)
            return new(ItchArchiveUpdateStatus.NotComparable, variant.Game == null ?
                ItchArchiveUpdateReason.Unassigned : ItchArchiveUpdateReason.GameOnly);
        if (check == null)
            return new(ItchArchiveUpdateStatus.Unchecked, ItchArchiveUpdateReason.Unchecked);

        var basisChanged = !Basis(entries).All(check.Basis.ToHashSet(StringComparer.Ordinal).Contains);
        if (check.SucceededAt == null)
            return basisChanged ? new(ItchArchiveUpdateStatus.Unchecked, ItchArchiveUpdateReason.ChangedArchive) :
                new(ItchArchiveUpdateStatus.MetadataError, ItchArchiveUpdateReason.Failed, Failure: check.Failure, FailedAt: check.FailedAt, RetryAt: check.RetryAt);

        ItchArchiveUpdate decision;
        if (check.Offer is not { } offered)
            decision = Unknown(check.Reason);
        else if (variant.Origin == ItchArchiveOrigin.Manual)
            decision = Unknown(ItchArchiveUpdateReason.ManualContent);
        else if (variant.Origin == ItchArchiveOrigin.External)
            decision = Unknown(ItchArchiveUpdateReason.External);
        else
        {
            var available = entries.Where(entry => entry.Available && !entry.RemovalPending).ToArray();
            var results = available.Where(entry => MatchesArchitecture(entry, offered))
                .Select(entry => Compare(entry, offered)).ToArray();
            // The currently offered package only needs one confirmed, usable generation.
            decision = results.FirstOrDefault(result => result.Status == ItchArchiveUpdateStatus.Current) ??
                (results.Length == 0 ? Unknown(available.Length == 0 ? ItchArchiveUpdateReason.MissingPackage : ItchArchiveUpdateReason.VariantChanged) :
                    results.All(result => result.Status == ItchArchiveUpdateStatus.UpdateAvailable) ?
                        results.FirstOrDefault(result => result.Reason == ItchArchiveUpdateReason.NewBuildVersionConflict) ?? results[0] :
                    results.First(result => result.Status != ItchArchiveUpdateStatus.UpdateAvailable));
        }

        // A later publication may prove coverage of the checked offer. If it
        // published something else, an earlier offer cannot assert a new update.
        if (basisChanged && decision.Status != ItchArchiveUpdateStatus.Current)
            return new(ItchArchiveUpdateStatus.Unchecked, ItchArchiveUpdateReason.ChangedArchive);
        return decision with { CheckedAt = check.SucceededAt, Failure = check.Failure, FailedAt = check.FailedAt, Offer = check.Offer, AlternativeUploads = check.AlternativeUploads, RetryAt = check.RetryAt };
    }

    internal bool CanDownload => Status == ItchArchiveUpdateStatus.UpdateAvailable && Failure == null &&
        Reason is ItchArchiveUpdateReason.NewBuild or ItchArchiveUpdateReason.ChangedSize or ItchArchiveUpdateReason.ChangedValidator;

    internal static string[] Basis(IEnumerable<ItchArchiveStore.Entry> entries) =>
        entries.Select(entry => StoreInstallationReceipt.Hash(JsonSerializer.Serialize(
            new { entry.Receipt.Generation, entry.Association, entry.Observation }))).ToArray();

    private static bool MatchesArchitecture(ItchArchiveStore.Entry entry, ItchArchiveOnlineOffer offered) =>
        (entry.Observation?.Evidence.Offer ?? entry.Receipt.Evidence.Offer).MatchesArchitecture(offered.Metadata, entry.Receipt.Platform);

    internal static ItchArchiveUpdate Compare(ItchArchiveStore.Entry entry, ItchArchiveOnlineOffer offered)
    {
        if (!MatchesArchitecture(entry, offered)) return Unknown(ItchArchiveUpdateReason.VariantChanged);
        var receipt = entry.Receipt;
        var observation = entry.Observation;
        var result = CompareConfirmed(receipt.Origin, receipt.Length, observation?.Evidence ?? receipt.Evidence, observation?.BuildId ?? receipt.BuildId, offered);
        if (observation == null || result.Status == ItchArchiveUpdateStatus.Current ||
            result.Reason == ItchArchiveUpdateReason.ConflictingBuild) return result;
        // The latest confirmed observation governs changed-offer decisions.
        // The immutable receipt can additionally prove exact coverage of a
        // previously archived identity if the provider returns to that offer.
        if (receipt.Origin == ItchArchiveOrigin.Wharf && receipt.BuildId == offered.Build ||
            receipt.Origin == ItchArchiveOrigin.Classic && receipt.Evidence.Validator is { } original && original == offered.Validator)
        {
            var originalResult = CompareConfirmed(receipt.Origin, receipt.Length, receipt.Evidence, receipt.BuildId, offered);
            if (originalResult.Status == ItchArchiveUpdateStatus.Current ||
                originalResult.Reason == ItchArchiveUpdateReason.ConflictingBuild)
                return originalResult;
        }
        return result;
    }

    internal static ItchArchiveUpdate CompareConfirmed(ItchArchiveOrigin origin, long length, ItchArchiveEvidence saved,
        long? build, ItchArchiveOnlineOffer offered)
    {
        if (origin == ItchArchiveOrigin.Wharf)
        {
            if (build is not { } prior || offered.Build is not { } latest)
                return Unknown(ItchArchiveUpdateReason.UnavailableBuild);
            var priorNumber = saved.Offer.BuildNumber ?? offered.PriorBuildNumbers?.GetValueOrDefault(prior);
            var nextNumber = offered.Metadata.BuildNumber;
            var order = priorNumber > 0 && nextNumber > 0 ? nextNumber.Value.CompareTo(priorNumber.Value) : (int?)null;
            var successor = offered.Metadata.ParentBuildId == prior;
            if (offered.Metadata.ParentBuildId == latest) return Unknown(ItchArchiveUpdateReason.ConflictingBuild);
            if (prior == latest)
                return order is not (null or 0) || successor ||
                    saved.Offer.ParentBuildId is { } savedParent && offered.Metadata.ParentBuildId is { } observedParent && savedParent != observedParent ? Unknown(ItchArchiveUpdateReason.ConflictingBuild) :
                    Current(ItchArchiveUpdateReason.SameBuild);
            var predecessor = saved.Offer.ParentBuildId == latest;
            if (order == 0 || successor && (order < 0 || predecessor) || predecessor && order > 0)
                return Unknown(ItchArchiveUpdateReason.ConflictingBuild);
            if (order > 0 || successor)
                return Update(Version.TryParse(saved.Offer.DeveloperVersion, out var previousVersion) &&
                    Version.TryParse(offered.Metadata.DeveloperVersion, out var currentVersion) && currentVersion < previousVersion
                    ? ItchArchiveUpdateReason.NewBuildVersionConflict : ItchArchiveUpdateReason.NewBuild);
            return Unknown(order < 0 || predecessor ? ItchArchiveUpdateReason.OlderBuild : ItchArchiveUpdateReason.UnknownBuildOrder);
        }

        var old = saved.Offer;
        var current = offered.Metadata;
        // Confirmed catalog sizes compare with catalog sizes. Old hosted
        // receipts without that field use the complete received file length.
        var oldLength = old.CatalogLength ?? length;
        var sizeChanged = oldLength > 0 && current.CatalogLength > 0 && oldLength != current.CatalogLength;
        if (saved.Validator is { } before && offered.Validator is { } after && before.Resource == after.Resource)
        {
            if (before.Validator == after.Validator && before.Length == after.Length)
                return sizeChanged ? Unknown(ItchArchiveUpdateReason.InsufficientMetadata) : Current(ItchArchiveUpdateReason.SameValidator);
            return Update(ItchArchiveUpdateReason.ChangedValidator);
        }
        if (sizeChanged) return Update(ItchArchiveUpdateReason.ChangedSize);
        if (old.Filename != null && current.Filename != null && old.Filename == current.Filename &&
            old.UpdatedAt != null && old.UpdatedAt == current.UpdatedAt && oldLength > 0 && oldLength == current.CatalogLength)
            return Current(ItchArchiveUpdateReason.SameMetadata);
        if (old.Filename != null && current.Filename != null && old.Filename != current.Filename ||
            old.UpdatedAt != null && current.UpdatedAt != null && old.UpdatedAt != current.UpdatedAt)
            return Unknown(ItchArchiveUpdateReason.ChangedMetadata);
        return Unknown(ItchArchiveUpdateReason.InsufficientMetadata);
    }

    private static ItchArchiveUpdate Current(ItchArchiveUpdateReason reason) => new(ItchArchiveUpdateStatus.Current, reason);
    private static ItchArchiveUpdate Update(ItchArchiveUpdateReason reason) => new(ItchArchiveUpdateStatus.UpdateAvailable, reason);
    private static ItchArchiveUpdate Unknown(ItchArchiveUpdateReason reason) => new(ItchArchiveUpdateStatus.NotComparable, reason);
}
