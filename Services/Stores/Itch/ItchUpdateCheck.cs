using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal enum ItchUpdateState
{
    Current, Available, DifferentBuild, MetadataChanged, Unverified, ManualPackage, ExternalPackage,
    UploadUnavailable, ReceiptUnavailable, Disabled, Offline, SignInRequired, AccessDenied, RateLimited, Failed, ArchivedAvailable
}

internal sealed record ItchInstalledUpload(string? Channel, string? FilenameHash, long CatalogLength,
    DateTimeOffset? UpdatedAt, ItchPackageTransfer.PartialIdentity? Artifact,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchArchiveOffer? Evidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ObservedBuild = null)
{
    internal static ItchInstalledUpload Capture(ItchUpload upload, long length, ItchPackageTransfer.PartialIdentity? identity) =>
        new(upload.ChannelName, upload.Filename.Length > 0 ? StoreInstallationReceipt.Hash(upload.Filename) : null,
            upload.Size, upload.UpdatedAt,
            upload.BuildId == null && identity?.Length == length ? identity : null, ItchArchiveOffer.From(upload));

    internal static ItchInstalledUpload FromArchive(ItchArchiveEvidence evidence, long? build = null) =>
        new(evidence.Offer.Channel, evidence.Offer.Filename == null ? null : StoreInstallationReceipt.Hash(evidence.Offer.Filename),
            evidence.Offer.CatalogLength ?? 0, evidence.Offer.UpdatedAt, evidence.Validator, evidence.Offer, build);

    internal ItchArchiveEvidence Confirmed => new(Evidence ?? new(null, null, Channel, null, UpdatedAt, CatalogLength > 0 ? CatalogLength : null), Artifact);
}

internal sealed record ItchUpdateTarget(InstalledGameVersion Installation, string StoredPath, long? GameId)
{
    internal static ItchUpdateTarget? Capture(MediaItem item) =>
        StoreInstallationReceipt.Read(item) is { Store: DownloadStore.Itch } installed && ItchArchiveMetadata.IsProductKey(installed.StoreGameId)
            ? new(installed, item.CustomFields[CustomFieldKeyHelper.StoreInstallPath], ItchArchiveMetadata.ProviderId(installed.StoreGameId)) : null;

    internal ItchInstallReceipt? ReadReceipt(string dataRoot)
    {
        try
        {
            if (!StoreInstallPathHelper.TryResolveStoredPath(StoredPath, out var path, dataRoot))
                return null;
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(path);
            var receipt = ItchInstallation.ReadReceipt(directory);
            return MatchesReceipt(receipt) ? receipt : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ItchException)
        {
            return null;
        }
    }

    internal bool MatchesReceipt(ItchInstallReceipt? receipt) =>
        receipt != null && receipt.Job.ToString("N") == Installation.Receipt?.Token &&
        receipt.Item == Installation.ItemId && receipt.ProductKey == Installation.StoreGameId &&
        receipt.Platform == Installation.Platform && receipt.Sha256 == Installation.Revision &&
        (receipt.Upload > 0 || receipt.Upload == null && receipt.PackageOrigin == ItchPackageOrigin.ManualFile) &&
        (receipt.Build == null || receipt.Build > 0 && receipt.Upload > 0) &&
        (receipt.Product == null || ItchArchiveMetadata.IsLocalProduct(receipt.Product) && receipt.PackageOrigin == ItchPackageOrigin.ManualFile) &&
        Enum.IsDefined(receipt.PackageOrigin);
}

internal sealed record ItchUpdateResult(ItchUpdateState State, long? InstalledBuild = null, long? AvailableBuild = null)
{
    internal bool IsIncomplete => State is ItchUpdateState.Offline or ItchUpdateState.SignInRequired or
        ItchUpdateState.AccessDenied or ItchUpdateState.RateLimited or ItchUpdateState.Failed;

    internal static ItchUpdateResult FromFailure(ItchFailure failure) => new(failure switch
    {
        ItchFailure.Offline => ItchUpdateState.Offline,
        ItchFailure.SignedOut or ItchFailure.InvalidCredentials or ItchFailure.AccountChanged => ItchUpdateState.SignInRequired,
        ItchFailure.Forbidden or ItchFailure.DownloadDenied => ItchUpdateState.AccessDenied,
        ItchFailure.NotFound => ItchUpdateState.UploadUnavailable,
        ItchFailure.RateLimited => ItchUpdateState.RateLimited,
        _ => ItchUpdateState.Failed
    });

    internal static ItchUpdateResult Compare(ItchInstallReceipt receipt, ItchUpload? upload,
        ItchPackageTransfer.PartialIdentity? artifact = null, Dictionary<long, long>? priorBuildNumbers = null)
    {
        if (receipt.PackageOrigin == ItchPackageOrigin.ManualFile)
            return new(ItchUpdateState.ManualPackage);
        if (receipt.PackageOrigin == ItchPackageOrigin.ExternalDownload)
            return new(ItchUpdateState.ExternalPackage);
        var saved = receipt.InstalledUpload;
        if (upload == null || upload.Id != receipt.Upload ||
            !(receipt.Platform == "linux" ? upload.Linux : upload.Windows) ||
            saved != null && saved.Channel != upload.ChannelName ||
            upload.Status is ItchUploadStatus.Demo or ItchUploadStatus.Extra or ItchUploadStatus.Preorder)
            return new(ItchUpdateState.UploadUnavailable);

        if (receipt.Build is { } build)
        {
            if (upload.Storage != "build" || upload.Status != ItchUploadStatus.Ready || upload.BuildId is not { } latest)
                return new(ItchUpdateState.Unverified);
            var offered = new ItchArchiveOnlineOffer(latest, ItchArchiveOffer.From(upload), null, priorBuildNumbers);
            return CompareBuild(receipt, offered);
        }

        if (upload.Storage != "hosted" || upload.BuildId != null || saved == null)
            return new(ItchUpdateState.Unverified);
        if (saved.Artifact is { } prior && artifact != null && prior.Resource == artifact.Resource)
        {
            var decision = ItchArchiveUpdate.CompareConfirmed(ItchArchiveOrigin.Classic, prior.Length, saved.Confirmed,
                null, new(null, ItchArchiveOffer.From(upload), artifact));
            return new(decision.Reason == ItchArchiveUpdateReason.SameValidator ? ItchUpdateState.Current :
                decision.CanDownload ? ItchUpdateState.MetadataChanged : ItchUpdateState.Unverified);
        }

        var metadataChanged = saved.CatalogLength > 0 && upload.Size > 0 && saved.CatalogLength != upload.Size ||
                              upload.Filename.Length > 0 && saved.FilenameHash is { } filename &&
                              filename != StoreInstallationReceipt.Hash(upload.Filename) ||
                              saved.UpdatedAt is { } date && upload.UpdatedAt is { } updated && date != updated;
        return new(metadataChanged ? ItchUpdateState.MetadataChanged : ItchUpdateState.Unverified);
    }

    internal static ItchUpdateResult CompareBuild(ItchInstallReceipt receipt, ItchArchiveOnlineOffer offered)
    {
        if (receipt.Build == null || offered.Build == null) return new(ItchUpdateState.Unverified);
        var saved = receipt.InstalledUpload;
        var evidence = saved?.Confirmed ?? new ItchArchiveEvidence(new(null, null, null, null, null), null);
        if (!evidence.Offer.MatchesArchitecture(offered.Metadata, receipt.Platform))
            return new(ItchUpdateState.UploadUnavailable);
        var build = saved?.ObservedBuild ?? receipt.Build;
        var result = ItchArchiveUpdate.CompareConfirmed(ItchArchiveOrigin.Wharf, 0, evidence, build, offered);
        return new(result.Reason switch
        {
            ItchArchiveUpdateReason.SameBuild => ItchUpdateState.Current,
            ItchArchiveUpdateReason.NewBuild => ItchUpdateState.Available,
            ItchArchiveUpdateReason.OlderBuild or ItchArchiveUpdateReason.NewBuildVersionConflict => ItchUpdateState.DifferentBuild,
            _ => ItchUpdateState.Unverified
        }, build, offered.Build);
    }

    internal static ItchInstallReceipt WithArchivedEvidence(ItchInstallReceipt receipt, IEnumerable<ItchArchiveStore.Entry> entries)
    {
        if (receipt.PackageOrigin != ItchPackageOrigin.Provider || receipt.Build == null)
            return receipt;
        var source = entries.FirstOrDefault(entry => entry.Available && !entry.RemovalPending &&
            entry.Receipt.Origin == ItchArchiveOrigin.Wharf && entry.Receipt.ProductKey == receipt.ProductKey &&
            entry.Receipt.UploadId == receipt.Upload && entry.Receipt.Platform == receipt.Platform &&
            entry.Receipt.Sha256 == receipt.Sha256 && entry.Receipt.BuildId == receipt.Build &&
            (receipt.InstalledUpload?.Channel == null || receipt.InstalledUpload.Channel == entry.Receipt.Evidence.Offer.Channel));
        if (source == null) return receipt;
        var observed = source.Observation;
        if (observed != null)
            return receipt with { InstalledUpload = ItchInstalledUpload.FromArchive(observed.Evidence, observed.BuildId) };
        if (receipt.InstalledUpload?.Evidence?.BuildNumber != null) return receipt;
        return receipt with { InstalledUpload = ItchInstalledUpload.FromArchive(source.Receipt.Evidence) };
    }

    internal static ItchArchiveStore.Entry? PreferredArchivedUpdate(ItchInstallReceipt receipt, IEnumerable<ItchArchiveStore.Entry> entries)
    {
        receipt = WithArchivedEvidence(receipt, entries);
        ItchArchiveStore.Entry? preferred = null;
        foreach (var entry in entries)
        {
            if (!IsArchivedUpdate(receipt, entry)) continue;
            if (preferred != null)
            {
                var old = preferred.Observation?.Evidence ?? preferred.Receipt.Evidence;
                var next = entry.Observation?.Evidence ?? entry.Receipt.Evidence;
                var comparison = ItchArchiveUpdate.CompareConfirmed(ItchArchiveOrigin.Wharf, preferred.Receipt.Length,
                    old, preferred.Observation?.BuildId ?? preferred.Receipt.BuildId,
                    new(entry.Observation?.BuildId ?? entry.Receipt.BuildId, next.Offer, null));
                if (comparison.Reason != ItchArchiveUpdateReason.NewBuild) continue;
            }
            preferred = entry;
        }
        return preferred;
    }

    internal static bool IsArchivedUpdate(ItchInstallReceipt receipt, ItchArchiveStore.Entry entry)
    {
        var archived = entry.Receipt;
        var evidence = entry.Observation?.Evidence ?? archived.Evidence;
        return entry.Available && !entry.RemovalPending && receipt.PackageOrigin == ItchPackageOrigin.Provider &&
            archived.Origin == ItchArchiveOrigin.Wharf && archived.ProductKey == receipt.ProductKey &&
            archived.Platform == receipt.Platform && archived.UploadId == receipt.Upload &&
            evidence.Offer.Channel == receipt.InstalledUpload?.Channel && archived.Sha256 != receipt.Sha256 &&
            CompareBuild(receipt, new(entry.Observation?.BuildId ?? archived.BuildId, evidence.Offer, null)).State == ItchUpdateState.Available;
    }

    internal static bool CanReadValidator(ItchInstallReceipt receipt, ItchUpload? upload, ItchUpdateResult comparison) =>
        receipt.Build == null && receipt.InstalledUpload?.Artifact != null &&
        upload is { Storage: "hosted", BuildId: null } &&
        comparison.State is ItchUpdateState.Unverified or ItchUpdateState.MetadataChanged;
}
