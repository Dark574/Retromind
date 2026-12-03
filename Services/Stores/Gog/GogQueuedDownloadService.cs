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
        try
        {
            var package = await installer.ResolveInstallerPackageAsync(gameId, platform, ct).ConfigureAwait(false);
            if (package == null)
                return new(DownloadState.Failed, DownloadReason.InstallerUnavailable);

            var revision = GogInstallerArchive.GetRevision(package);
            if (request.Job.Kind == DownloadKind.Update && revision == installedRevision &&
                GogInstallerFingerprint.HasProviderIdentity(package))
                return new(DownloadState.Completed, ResolvedRevision: revision);

            return await installer.UseQueuedStagingAsync(package,
                () => DownloadPackageAsync(request, package, revision, installPath, gameTitle, ct)).ConfigureAwait(false);
        }
        catch (GogInstallerLinkRejectedException)
        {
            return new(DownloadState.Failed, DownloadReason.GogInstallerLinkRejected);
        }
        catch (GogInstallerInactivityException)
        {
            return new(DownloadState.Failed, DownloadReason.GogNetworkInactivity);
        }
        catch (GogInstallerChecksumException ex)
        {
            return new(DownloadState.Failed, ex.IsInvalid
                ? DownloadReason.GogChecksumInvalid : DownloadReason.GogChecksumUnavailable);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && GogInstallService.IsLikelyAuthenticationIssue(ex))
        {
            return new(DownloadState.Failed, DownloadReason.SignIn);
        }
    }

    private async Task<DownloadOutcome> DownloadPackageAsync(DownloadExecution request, GogInstallerPackage package,
        string revision, string? installPath, string? gameTitle, CancellationToken ct)
    {
        var offlineOnly = request.Job.Kind == DownloadKind.OfflineInstaller;
        var staging = GogInstallerArchive.GetStagingDirectory(package);
        string? archive = null;
        string? legacyArchive = null;
        try
        {
            if (offlineOnly || request.Settings.KeepGogInstallers)
            {
                archive = GogInstallerArchive.GetPackageDirectory(request.Settings, package, gameTitle: gameTitle);
                legacyArchive = GogInstallerArchive.GetLegacyPackageDirectory(request.Settings, package);
                GogInstallerArchive.EnsureSeparateFromInstallation(archive, installPath);
                GogInstallerArchive.EnsureSeparateFromInstallation(legacyArchive, installPath);
                if (await installer.FindArchivedPackageAsync(package, archive, legacyArchive, ct).ConfigureAwait(false) != null)
                    return Ready(offlineOnly, revision, revision);
            }
        }
        catch (IOException)
        {
            return new(DownloadState.Failed, DownloadReason.ArchiveUnavailable);
        }

        var space = GogInstallSpaceService.Assess(package, staging, staging);
        if (space.Status is GogInstallSpaceStatus.InsufficientForDownload or GogInstallSpaceStatus.FreeSpaceUnavailable)
            return new(DownloadState.WaitingForSpace, DownloadReason.DownloadSpace);
        if (archive != null && space.InstallerBytes is > 0 &&
            !GogInstallSpaceService.CanFitAdditionalCopy(staging, archive, space))
            return new(DownloadState.WaitingForSpace, DownloadReason.DownloadSpace);

        if (!offlineOnly && installPath != null && space.InstallerBytes is > 0 &&
            !GogInstallSpaceService.CanFitAdditionalCopy(staging, installPath, space))
            return new(DownloadState.WaitingForSpace, DownloadReason.InstallationSpace);

        var limit = request.Settings.BytesPerSecond;
        var limiter = limit > 0 ? new DownloadRateLimiter(limit, TimeProvider.System) : null;
        try
        {
            var downloaded = await installer.DownloadInstallerPackageAsync(package,
                staging, new TransferProgress(request.Progress), limiter, null, ct,
                archiveDirectory: archive, legacyArchiveDirectory: legacyArchive).ConfigureAwait(false);
            if (archive != null)
            {
                try
                {
                    await installer.ArchivePackageAsync(package, archive, downloaded, ct, releaseQueueStaging: true)
                        .ConfigureAwait(false);
                }
                catch (IOException ex) when (ex is not GogInsufficientDiskSpaceException)
                {
                    return new(DownloadState.Failed, DownloadReason.ArchiveUnavailable);
                }
            }

            // The offline installer can require licenses, installer UI, Wine or DLC reapplication.
            return Ready(offlineOnly, revision, downloaded.LocalPayload?.Revision ?? revision);
        }
        catch (GogInsufficientDiskSpaceException)
        {
            return new(DownloadState.WaitingForSpace, DownloadReason.DownloadSpace);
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
