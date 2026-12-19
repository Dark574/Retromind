using System;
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
    internal async Task<GogArchiveRetryStatus> RetryCompletedArchiveAsync(DownloadJob job, DownloadSettings settings,
        StoreDirectoryDeletionHelper.DirectoryIdentity? ownedInstallation, Func<bool> current, CancellationToken ct,
        Func<Task<bool>>? stillOwned = null, Action<GogQueuedStagingRelease>? releaseStaging = null)
    {
        if (!job.CanRetryGogArchive || job.ArchiveTarget != GogArchiveTarget.Capture(settings) || !current())
            throw new GogArchiveVolumeException(DownloadReason.ArchiveTargetChanged);

        var archive = new GogArchiveManifestStore(checks: _installService.ArchiveChecks);
        var volume = GogArchiveVolume.Validate(settings);
        var existing = archive.FindCompletedInstallationArchive(settings, volume, job, ct);
        GogInstallerPackage? package = null;
        GogStagingArchiveProof? proof = null;
        if (existing?.Evidence == GogArchiveReceiptEvidence.Provider)
            (package, proof) = await archive.ConfirmCompletedInstallationArchiveAsync(settings, volume, existing, CurrentArchiveSelection, ct,
                _installService.ArchivePublicationCheckpoint).ConfigureAwait(false);

        if (ownedInstallation is not { } install)
            return HasConfirmedArchiveOrFail();

        if (job.GogPlan?.Base is { Staging: not null } prepared)
        {
            if (proof != null)
                return StatusWithRetainedQueueStaging();
            using var source = GogPreparedInstallSource.OpenStaging(prepared);
            install.Verify();
            GogInstallerArchive.EnsureSeparateFromInstallation(volume.Root, install.Path);
            if (stillOwned != null && !await stillOwned().ConfigureAwait(false))
                return GogArchiveRetryStatus.StagingProtected;
            var destination = await _installService.ResolveArchiveDestinationAsync(settings, volume, source.Package,
                job.StoreGameId!, ct, install.Path, allowProviderLookup: false).ConfigureAwait(false);
            await archive.PublishDownloadAsync(destination, source.Package, source.Files, null, CurrentArchiveSelection, ct,
                confirmed: confirmed => proof = confirmed, checkpoint: _installService.ArchivePublicationCheckpoint,
                stagingReceiptReplacing: _installService.StagingReceiptReplacing,
                publicationBased: job.PublicationBased, installAuthorization: job.PublicationBased ? job.ArchiveInstallAuthorization : null).ConfigureAwait(false);
            _installService.NotifyArchivePublished();
            source.Lease.Verify();
            install.Verify();
            if (proof == null)
                throw new IOException("The GOG installer archive was not confirmed.");
            return StatusWithRetainedQueueStaging(source.Package);
        }

        string? staged;
        try
        {
            install.Verify();
            GogInstallerArchive.EnsureSeparateFromInstallation(volume.Root, install.Path);
            var parent = Path.Combine(install.Path, ".retromind-gog-installers", job.StoreGameId!, job.Platform!);
            GogInstallerArchive.EnsureSafeDirectory(parent);
            var candidates = Directory.Exists(parent)
                ? Directory.EnumerateFileSystemEntries(parent, job.Revision + "*")
                    .Where(path => Path.GetFileName(path) == job.Revision ||
                        Path.GetFileName(path).StartsWith(job.Revision + ".pending-", StringComparison.Ordinal))
                    .Take(2).ToArray()
                : [];
            if (candidates.Length == 0 && proof != null)
                return StatusWithRetainedQueueStaging();
            staged = candidates is [var path] ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return HasConfirmedArchiveOrFail();
        }
        if (staged == null)
            return HasConfirmedArchiveOrFail();

        var use = GogInstallerStagingUse.Begin(staged);
        GogDownloadedInstallerPackage downloaded;
        LinuxFileSystemHelper.FileStamp evidenceStamp;
        try
        {
            var staging = StoreDirectoryDeletionHelper.CaptureDirectory(staged);
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(staging.Path, staging.Entry);
            if (directory.Identity.MountId != install.Entry.MountId ||
                GogStagingEvidence.Read(directory) is not { Evidence: { QueueJobId: null, ArchiveReservation: { } marker } evidence } ||
                directory.ObserveFile(GogInstallerPayload.ArchiveRetryName) != marker ||
                GogInstallerPayload.ReadArchiveRetryRevision(staged) != job.PayloadRevision ||
                evidence.PayloadRevision != job.PayloadRevision || evidence.PackageRevision != job.Revision)
                return HasConfirmedArchiveOrFail();

            var platform = job.Platform == "windows" ? GogInstallPlatform.Windows : GogInstallPlatform.Linux;
            package ??= await _installService.ResolveInstallerPackageAsync(job.StoreGameId!, platform, ct).ConfigureAwait(false)
                ?? throw new GogArchiveOfferChanged();
            if (GogInstallerArchive.GetRevision(package) != job.Revision ||
                GogStagingEvidence.ReadComplete(directory, package, job.PayloadRevision, queueJobId: null) is not { } owned ||
                owned.Evidence.Id != evidence.Id || owned.Evidence.ArchiveReservation != marker)
                return HasConfirmedArchiveOrFail();

            var payload = await GogInstallerPayload.CaptureAsync(package, staged, ct, directory).ConfigureAwait(false);
            if (!owned.Evidence.MatchesParts(directory) || directory.ObserveFile(GogStagingEvidence.Name) != owned.Stamp ||
                directory.ObserveFile(GogInstallerPayload.ArchiveRetryName) != marker ||
                (existing != null && payload.Revision != existing.PayloadRevision) ||
                (!GogInstallerFingerprint.HasProviderIdentity(package) && payload.Revision != job.PayloadRevision))
                return HasConfirmedArchiveOrFail();

            staging.Verify();
            var files = payload.Files.Select(part => Path.Combine(staged, part.Name)).ToArray();
            downloaded = new(staged, files[0], files) { LocalPayload = payload, StagingEvidenceId = evidence.Id };
            evidenceStamp = owned.Stamp;
        }
        catch (Exception ex) when (proof != null && ex is IOException or UnauthorizedAccessException)
        {
            return GogArchiveRetryStatus.StagingProtected;
        }

        if (proof == null)
        {
            var destination = await _installService.ResolveArchiveDestinationAsync(settings, volume, package, job.StoreGameId!, ct,
                install.Path).ConfigureAwait(false);
            await archive.PublishDownloadAsync(destination, package, downloaded, null, CurrentArchiveSelection, ct,
                confirmed: confirmed => proof = confirmed, checkpoint: _installService.ArchivePublicationCheckpoint,
                stagingReceiptReplacing: _installService.StagingReceiptReplacing,
                publicationBased: job.PublicationBased, installAuthorization: job.PublicationBased ? job.ArchiveInstallAuthorization : null).ConfigureAwait(false);
            _installService.NotifyArchivePublished();
        }
        if (proof == null)
            throw new IOException("The GOG installer archive was not confirmed.");
        if (stillOwned != null && !await stillOwned().ConfigureAwait(false))
            return GogArchiveRetryStatus.StagingProtected;

        var cleanup = GogArchiveRetryStatus.StagingProtected;
        use.Capture(downloaded, package, proof, evidenceStamp);
        await _installService.WithInstallerTransferAsync(() =>
        {
            if (!current() || ct.IsCancellationRequested)
                return;
            try { install.Verify(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            _installService.ArchivePublicationCheckpoint?.Invoke(GogArchivePublicationStep.ReleasingStaging, staged);
            if (_installService.StagingArchiveConfirmed?.Invoke(staged, proof, settings) is { } queued)
            {
                if (queued)
                {
                    use.TransferToQueue();
                    cleanup = StatusWithRetainedQueueStaging();
                }
                return;
            }
            if (use.Release().Status is GogStagingCleanupStatus.Removed or GogStagingCleanupStatus.Missing)
                cleanup = StatusWithRetainedQueueStaging();
        }).ConfigureAwait(false);
        return cleanup;

        bool CurrentArchiveSelection() => current() ? true : throw new GogArchiveVolumeException(DownloadReason.ArchiveTargetChanged);

        GogArchiveRetryStatus HasConfirmedArchiveOrFail() => proof != null
            ? TryCaptureQueuedRelease(package) ? GogArchiveRetryStatus.Confirmed : GogArchiveRetryStatus.StagingProtected
            : throw GogStagingEvidence.Protected();

        bool TryCaptureQueuedRelease(GogInstallerPackage? exact)
        {
            var binding = job.GogPlan?.Base.Staging;
            if (releaseStaging != null && proof != null && exact != null &&
                GogQueuedStagingRelease.Capture(exact, binding?.Owner ?? job.Id, binding?.Attempt ?? job.GogRecoveryAttempt,
                    binding?.Evidence, proof.PayloadRevision, proof, settings) is { } release)
            {
                releaseStaging(release);
                return true;
            }
            return false;
        }

        GogArchiveRetryStatus StatusWithRetainedQueueStaging(GogInstallerPackage? preparedPackage = null)
        {
            if (TryCaptureQueuedRelease(preparedPackage ?? package))
                return GogArchiveRetryStatus.Confirmed;
            if (GogInstallerArchive.GetKnownStagingDirectory(job) is not { } queued)
                return GogArchiveRetryStatus.StagingProtected;
            try
            {
                GogInstallerArchive.EnsureSafeDirectory(queued);
                return Directory.Exists(queued) && Directory.EnumerateFileSystemEntries(queued).Any()
                    ? GogArchiveRetryStatus.StagingProtected : GogArchiveRetryStatus.Confirmed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return GogArchiveRetryStatus.StagingProtected; }
        }
    }
}
