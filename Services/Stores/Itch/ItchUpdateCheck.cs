using System;
using System.Globalization;
using System.IO;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal enum ItchUpdateState
{
    Current, Available, DifferentBuild, MetadataChanged, Unverified, ManualPackage, ExternalPackage,
    UploadUnavailable, ReceiptUnavailable, Disabled, Offline, SignInRequired, AccessDenied, RateLimited, Failed
}

internal sealed record ItchInstalledUpload(string? Channel, string? FilenameHash, long CatalogLength,
    DateTimeOffset? UpdatedAt, ItchPackageTransfer.PartialIdentity? Artifact)
{
    internal static ItchInstalledUpload Capture(ItchUpload upload, long length, ItchPackageTransfer.PartialIdentity? identity) =>
        new(upload.ChannelName, upload.Filename.Length > 0 ? StoreInstallationReceipt.Hash(upload.Filename) : null,
            upload.Size, upload.UpdatedAt,
            upload.BuildId == null && identity?.Length == length ? identity : null);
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
        ItchPackageTransfer.PartialIdentity? artifact = null)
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
            return new(latest == build ? ItchUpdateState.Current : latest > build ? ItchUpdateState.Available :
                ItchUpdateState.DifferentBuild, build, latest);
        }

        if (upload.Storage != "hosted" || upload.BuildId != null || saved == null)
            return new(ItchUpdateState.Unverified);
        if (saved.Artifact is { } prior && artifact != null && prior.Resource == artifact.Resource)
            return new(prior.Validator == artifact.Validator && prior.Length == artifact.Length ?
                ItchUpdateState.Current : ItchUpdateState.Available);

        var metadataChanged = saved.CatalogLength > 0 && upload.Size > 0 && saved.CatalogLength != upload.Size ||
                              upload.Filename.Length > 0 && saved.FilenameHash is { } filename &&
                              filename != StoreInstallationReceipt.Hash(upload.Filename) ||
                              saved.UpdatedAt is { } date && upload.UpdatedAt is { } updated && date != updated;
        return new(metadataChanged ? ItchUpdateState.MetadataChanged : ItchUpdateState.Unverified);
    }

    internal static bool CanReadValidator(ItchInstallReceipt receipt, ItchUpload? upload, ItchUpdateResult comparison) =>
        receipt.Build == null && receipt.InstalledUpload?.Artifact != null &&
        upload is { Storage: "hosted", BuildId: null } &&
        comparison.State is ItchUpdateState.Unverified or ItchUpdateState.MetadataChanged;
}
