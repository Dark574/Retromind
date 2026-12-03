using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

public sealed class GogQueuedDownloadService(GogInstallService installer)
{
    internal async Task<DownloadOutcome> DownloadAsync(DownloadExecution request, string gameId,
        GogInstallPlatform platform, string? installPath, string? installedRevision, CancellationToken ct,
        string? gameTitle = null)
    {
        string? revision = null;
        try
        {
            var package = await installer.ResolveInstallerPackageAsync(gameId, platform, ct).ConfigureAwait(false);
            if (package == null)
                return new(DownloadState.Failed, DownloadReason.InstallerUnavailable, PayloadUnavailable: true);

            revision = GogInstallerArchive.GetRevision(package);
            if (request.Job.Kind == DownloadKind.Update && revision == installedRevision &&
                GogInstallerFingerprint.HasProviderIdentity(package))
                return new(DownloadState.Completed, ResolvedRevision: revision, PayloadUnavailable: true);

            return await installer.UseQueuedStagingAsync(package,
                () => DownloadPackageAsync(request, package, revision, installPath, gameTitle, ct)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(DownloadState.Queued, ResolvedRevision: revision);
        }
        catch (GogInstallerLinkRejectedException)
        {
            return Unavailable(DownloadReason.GogInstallerLinkRejected);
        }
        catch (GogInstallerInactivityException)
        {
            return Unavailable(DownloadReason.GogNetworkInactivity);
        }
        catch (GogInstallerChecksumException ex)
        {
            return Unavailable(ex.IsInvalid ? DownloadReason.GogChecksumInvalid : DownloadReason.GogChecksumUnavailable);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && GogInstallService.IsLikelyAuthenticationIssue(ex))
        {
            return Unavailable(DownloadReason.SignIn);
        }

        DownloadOutcome Unavailable(DownloadReason reason) =>
            new(DownloadState.Failed, reason, ResolvedRevision: revision, PayloadUnavailable: true);
    }

    private async Task<DownloadOutcome> DownloadPackageAsync(DownloadExecution request, GogInstallerPackage package,
        string revision, string? installPath, string? gameTitle, CancellationToken ct)
    {
        var offlineOnly = request.Job.Kind == DownloadKind.OfflineInstaller;
        var staging = GogInstallerArchive.GetStagingDirectory(package);
        var pendingPayload = request.Job.Revision == revision ? request.Job.PayloadRevision : null;
        string? archive = null;
        string? legacyArchive = null;
        GogArchiveVolume? archiveVolume = null;
        GogDownloadedInstallerPackage? downloaded = null;
        try
        {
            if (offlineOnly || request.Settings.KeepGogInstallers)
            {
                archiveVolume = GogArchiveVolume.Validate(request.Settings);
                archive = GogInstallerArchive.GetPackageDirectory(request.Settings, package, gameTitle: gameTitle);
                legacyArchive = GogInstallerArchive.GetLegacyPackageDirectory(request.Settings, package);
                GogInstallerArchive.EnsureSeparateFromInstallation(archive, installPath);
                GogInstallerArchive.EnsureSeparateFromInstallation(legacyArchive, installPath);
                archiveVolume.VerifyPath(archive);
                if (await installer.FindVerifiedArchiveAsync(package, archive, legacyArchive, ct,
                        pendingPayload, archiveVolume).ConfigureAwait(false) is { } existing)
                    return Ready(offlineOnly, revision, existing.PayloadRevision);
            }

            var space = GogInstallSpaceService.Assess(package, staging, staging);
            if (space.Status is GogInstallSpaceStatus.InsufficientForDownload or GogInstallSpaceStatus.FreeSpaceUnavailable)
                return await RetainedPayloadAsync(DownloadState.WaitingForSpace, DownloadReason.DownloadSpace).ConfigureAwait(false);
            if (archive != null && space.InstallerBytes is > 0 &&
                !GogInstallSpaceService.CanFitAdditionalCopy(staging, archive, space, archiveVolume))
                return await RetainedPayloadAsync(DownloadState.WaitingForSpace, DownloadReason.ArchiveSpace).ConfigureAwait(false);

            if (!offlineOnly && installPath != null && space.InstallerBytes is > 0 &&
                !GogInstallSpaceService.CanFitAdditionalCopy(staging, installPath, space))
                return await RetainedPayloadAsync(DownloadState.WaitingForSpace, DownloadReason.InstallationSpace).ConfigureAwait(false);

            var limit = request.Settings.BytesPerSecond;
            var limiter = limit > 0 ? new DownloadRateLimiter(limit, TimeProvider.System) : null;
            downloaded = await installer.DownloadInstallerPackageAsync(package,
                staging, new TransferProgress(request.Progress), limiter, null, ct,
                archiveDirectory: archive, legacyArchiveDirectory: legacyArchive,
                preparedPayloadRevision: pendingPayload, archiveVolume: archiveVolume).ConfigureAwait(false);
            if (archive != null)
                await installer.ArchivePackageAsync(package, archive, downloaded, ct, releaseQueueStaging: true,
                    archiveVolume: archiveVolume).ConfigureAwait(false);

            return Ready(offlineOnly, revision, downloaded.LocalPayload?.Revision ?? revision);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && downloaded != null)
        {
            // The queue keeps its pause/cancel state and persists the payload it can verify on retry.
            return new(DownloadState.Failed, PayloadReady: true,
                PayloadRevision: downloaded.LocalPayload?.Revision ?? revision, ResolvedRevision: revision);
        }
        catch (GogArchiveVolumeException ex)
        {
            return await RetainedPayloadAsync(DownloadState.Failed, ex.Reason).ConfigureAwait(false);
        }
        catch (GogInsufficientDiskSpaceException)
        {
            return downloaded != null
                ? await RetainedPayloadAsync(DownloadState.Failed, DownloadReason.ArchiveSpace).ConfigureAwait(false)
                : await RetainedPayloadAsync(DownloadState.WaitingForSpace, DownloadReason.DownloadSpace).ConfigureAwait(false);
        }
        catch (Exception ex) when (archive != null && downloaded != null && ex is IOException or UnauthorizedAccessException)
        {
            return await RetainedPayloadAsync(DownloadState.Failed, DownloadReason.ArchiveTransferFailed).ConfigureAwait(false);
        }
        catch (IOException) when (archiveVolume != null && archive == null)
        {
            return await RetainedPayloadAsync(DownloadState.Failed, DownloadReason.ArchiveVolumeUnverified).ConfigureAwait(false);
        }

        async Task<DownloadOutcome> RetainedPayloadAsync(DownloadState state, DownloadReason reason)
        {
            var payload = GogInstallerFingerprint.HasProviderIdentity(package) ? revision
                : downloaded?.LocalPayload?.Revision ?? pendingPayload;
            var available = false;
            try
            {
                if (payload != null)
                    available = await installer.VerifyStagedPackageAsync(package, staging, payload, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Cancellation leaves the local reference intact, but does not confirm availability.
            }
            return new(state, reason, PayloadReady: available,
                PayloadRevision: available ? payload : null, ResolvedRevision: revision,
                RedownloadRequired: request.Job.Revision != revision && !available &&
                    (request.Job.PayloadRevision != null || request.Job.PayloadReady),
                PayloadUnavailable: !available);
        }
    }

    private static DownloadOutcome Ready(bool offlineOnly, string revision, string payloadRevision) =>
        new(offlineOnly ? DownloadState.Completed : DownloadState.InstallationPending,
            offlineOnly ? DownloadReason.None : DownloadReason.ManualGogInstallation,
            PayloadReady: true, PayloadRevision: payloadRevision, ResolvedRevision: revision);

    private sealed class TransferProgress(Action<DownloadProgress> publish) : IProgress<GogInstallerDownloadProgress>
    {
        private long _bytes;
        private long _timestamp = TimeProvider.System.GetTimestamp();
        private double? _rate;

        public void Report(GogInstallerDownloadProgress value)
        {
            var elapsed = TimeProvider.System.GetElapsedTime(_timestamp).TotalSeconds;
            if (elapsed >= 1)
            {
                _rate = Math.Max(0, value.NetworkBytesOverall - _bytes) / elapsed;
                _timestamp = TimeProvider.System.GetTimestamp();
                _bytes = value.NetworkBytesOverall;
            }
            publish(new DownloadProgress(value.BytesDownloadedOverall, value.BytesTotalOverall, _rate));
        }
    }
}
