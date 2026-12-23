using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

public sealed partial class GogInstallerWorkflowService
{
    // The existing durable direct staging release is the source of authority. No
    // installation or download job is created, even when provider metadata is needed.
    internal async Task<GogQueuedStagingArchive> RetryDirectArchiveAsync(GogQueuedStagingRelease release,
        DownloadSettings settings, string title, string baseTitle, string? installedVersion, string? installedLanguage,
        Func<bool> current, Func<string, Task<bool>> confirmNewFolder, CancellationToken ct)
    {
        if (release.Direct is not { Published: true } direct || !release.IsValid ||
            release.AwaitingArchive != GogArchiveTarget.Capture(settings))
            throw GogStagingEvidence.Protected();
        var volume = GogArchiveVolume.Validate(settings);
        if (volume.ArchiveId == null)
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
        RequireCurrent();
        if (!StoreInstallPathHelper.TryResolveStoredPath(direct.Root, out var installRoot))
            throw GogStagingEvidence.Protected();
        GogInstallerArchive.EnsureSeparateFromInstallation(volume.Root, installRoot);

        // The archive may already have been published before a process or queue
        // save was interrupted. Verify and reuse its exact durable generation.
        GogArchivePackageReceipt? existingReceipt = null;
        if (release.ConfirmArchive(settings, receipt => existingReceipt = receipt)?.Archive is { } existing)
        {
            RequireCurrent();
            existing.Open(settings, release.Revision, release.PayloadRevision).Verify();
            var assignment = existingReceipt!.Assignment;
            _installService.NotifyArchivePublished(new(settings, volume,
                new(assignment.ProductId, assignment.ProductTitle ?? title, assignment.BaseProductId), null, assignment.RelativePath));
            return existing;
        }

        var path = StoreDirectoryDeletionHelper.CaptureDirectory(release.Path);
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(path.Path, path.Entry);
        var remounted = release.StagingFileSystem != null && directory.ReadExtFileSystemBinding() == release.StagingFileSystem;
        if (release.StagingFileSystem != null && !remounted ||
            GogStagingEvidence.Read(directory, remounted ? release.StagingFileSystem : null) is not { } stored ||
            !new GogArchiveRecordedFileStamp(release.EvidenceStamp, true).MatchesArchiveObservation(stored.Stamp, remounted) ||
            stored.Evidence is not { QueueJobId: null, ArchiveReservation: { } marker } evidence ||
            evidence.Id != release.EvidenceId || evidence.PackageRevision != release.Revision || evidence.PayloadRevision != release.PayloadRevision ||
            evidence.Transfers is { Count: > 0 } || evidence.Parts.Count == 0 || !evidence.MatchesParts(directory) ||
            directory.ObserveFile(GogInstallerPayload.ArchiveRetryName) != marker ||
            GogInstallerPayload.ReadArchiveRetryRevision(path.Path) != release.PayloadRevision)
            throw GogStagingEvidence.Protected();

        var store = new GogArchiveManifestStore(checks: _installService.ArchiveChecks);
        var product = new GogArchiveProduct(release.GameId, release.ProductTitle ?? title, direct.IsDlc ? direct.BaseProduct : null);
        var parent = direct.IsDlc ? new GogArchiveProduct(direct.BaseProduct, baseTitle, null) : null;
        var plan = await store.PlanDirectoryAsync(settings, product, parent, ct, implicitDestination: true).ConfigureAwait(false);
        var explicitTarget = false;
        if (plan.Kind is GogArchiveDirectoryPlanKind.Collision or GogArchiveDirectoryPlanKind.AssignmentRequired)
        {
            var alternative = await store.PlanDirectoryAsync(settings, product, parent, ct).ConfigureAwait(false);
            if (alternative is not { Kind: GogArchiveDirectoryPlanKind.New, RelativePath: { } name } ||
                !await confirmNewFolder(Path.Combine(volume.Root, name)).ConfigureAwait(false))
                throw new GogArchivePublicationDeferred(plan.Kind == GogArchiveDirectoryPlanKind.Collision
                    ? DownloadReason.GogArchiveFolderConflict : DownloadReason.ArchiveAssignmentRequired);
            plan = alternative;
            explicitTarget = true;
        }
        if (plan.RelativePath == null)
            throw new GogArchivePublicationDeferred(plan.Kind == GogArchiveDirectoryPlanKind.Unavailable
                ? DownloadReason.ArchiveVolumeUnverified : DownloadReason.ArchiveAssignmentRequired);
        var destination = new GogArchiveDestination(settings, volume, product, parent, plan.RelativePath,
            Implicit: !explicitTarget, InstallPath: installRoot);
        VerifySource();

        // Read each retained file once for the SHA-256 publication evidence and
        // provider MD5. Historical direct releases did not record the offer; the
        // saved installed revision can authenticate these exact digests instead.
        var digests = new Dictionary<string, (GogInstallerPayload.FileDigest File, string Md5)>(StringComparer.Ordinal);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            foreach (var (name, stamp) in evidence.Parts)
            {
                using var input = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
                if (directory.ObserveOpenedFile(input) != stamp ||
                    await GogArchiveManifestStore.ReadFileDigestsAsync(input, stamp.Size, buffer, _ => { }, ct, includeMd5: true)
                        .ConfigureAwait(false) is not { } digest || directory.ObserveOpenedFile(input) != stamp ||
                    directory.ObserveFile(name) != stamp)
                    throw GogStagingEvidence.Protected();
                digests.Add(name, (new(name, stamp.Size, digest.Sha256), digest.Md5!));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        var platform = release.Platform == "windows" ? GogInstallPlatform.Windows : GogInstallPlatform.Linux;
        var package = release.Installer == null ? null : release.CreatePackage(release.Installer);
        if (package == null && release.PayloadRevision == release.Revision && installedVersion != null &&
            !string.IsNullOrWhiteSpace(installedLanguage))
        {
            var historical = new GogInstallerPackage(release.GameId, platform, product.Title, installedVersion,
                digests.Values.Select(part => new GogInstallerDownloadFile("", part.File.Name, part.File.Size)
                    { Checksum = new(part.File.Size, part.Md5) }).ToArray())
                { Language = installedLanguage, ProductTitle = product.Title, BaseProductId = product.BaseProductId };
            if (GogInstallerArchive.GetRevision(historical) == release.Revision)
                package = historical;
        }
        if (package == null)
        {
            try
            {
                package = await _installService.ResolveInstallerPackageAsync(release.GameId, platform, installedLanguage, ct)
                    .ConfigureAwait(false) ?? throw new GogArchiveOfferChanged();
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException)
            {
                throw new GogArchivePublicationDeferred(DownloadReason.ProviderCheckFailed);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new GogArchivePublicationDeferred(DownloadReason.NetworkFailure);
            }
            catch (System.Net.Http.HttpRequestException ex)
            {
                throw new GogArchivePublicationDeferred(ex is GogArchiveRateLimit ? DownloadReason.GogRateLimited :
                    GogInstallService.IsLikelyAuthenticationIssue(ex) ? DownloadReason.SignIn :
                    ex.StatusCode == System.Net.HttpStatusCode.NotFound ? DownloadReason.GogOfferChanged : DownloadReason.NetworkFailure);
            }
        }
        if (GogInstallerArchive.GetRevision(package) != release.Revision || package.GameId != release.GameId ||
            package.Platform != platform || !evidence.MatchesPackage(package) || package.Files.Count != digests.Count)
            throw new GogArchiveOfferChanged();

        var names = GogInstallerArchive.GetSafeFileNames(package);
        var payload = new GogInstallerPayload(1, release.Revision, names.Select(name => digests[name].File).ToArray());
        if (GogInstallerFingerprint.HasProviderIdentity(package))
        {
            if (release.PayloadRevision != release.Revision || package.Files.Any(part =>
                !digests.TryGetValue(GogInstallerStagingPathHelper.SanitizeFileName(part.FileName), out var digest) ||
                part.ExpectedSize is { } size && size != digest.File.Size || part.Checksum!.Md5 != digest.Md5))
                throw GogStagingEvidence.Protected();
        }
        else
        {
            var receiptName = Path.GetFileName(GogInstallerPayload.ReceiptPath(path.Path, release.Revision));
            if (payload.Revision != release.PayloadRevision || evidence.PayloadReceipt is not { } receiptStamp ||
                directory.ObserveFile(receiptName) != receiptStamp)
                throw GogStagingEvidence.Protected();
            using var input = directory.OpenRegularFile(receiptName, FileMode.Open, FileAccess.Read, receiptStamp.Identity, out _);
            if ((await GogInstallerPayload.ReadAsync(input, ct).ConfigureAwait(false))?.Revision != payload.Revision ||
                directory.ObserveOpenedFile(input) != receiptStamp || directory.ObserveFile(receiptName) != receiptStamp)
                throw GogStagingEvidence.Protected();
        }

        VerifySource();
        var files = names.Select(name => Path.Combine(path.Path, name)).ToArray();
        GogStagingArchiveProof? proof = null;
        await store.PublishDownloadAsync(destination, package,
            new(path.Path, GogInstallService.SelectPrimaryInstallerFile(files, platform), files)
            { LocalPayload = payload, StagingEvidenceId = evidence.Id }, null,
            () => { VerifySource(); return true; }, ct, confirmed: confirmed => proof = confirmed,
            checkpoint: _installService.ArchivePublicationCheckpoint,
            stagingReceiptReplacing: _installService.StagingReceiptReplacing).ConfigureAwait(false);
        VerifySource();
        if (proof == null || GogQueuedStagingArchive.Capture(proof, settings) is not { } confirmedArchive)
            throw GogStagingEvidence.Protected();
        _installService.NotifyArchivePublished(destination);
        return confirmedArchive;

        void RequireCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (!current() || !direct.Verify())
                throw GogStagingEvidence.Protected();
        }

        void VerifySource()
        {
            RequireCurrent();
            path.Verify();
            if (directory.ObserveFile(GogStagingEvidence.Name) != stored.Stamp || !evidence.MatchesParts(directory) ||
                directory.ObserveFile(GogInstallerPayload.ArchiveRetryName) != marker ||
                evidence.PayloadReceipt is { } receipt && directory.ObserveFile(
                    Path.GetFileName(GogInstallerPayload.ReceiptPath(path.Path, release.Revision))) != receipt)
                throw GogStagingEvidence.Protected();
        }
    }
}
