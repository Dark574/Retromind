using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

public sealed partial class GogQueuedDownloadService
{
    internal async Task<DownloadOutcome> RedownloadComponentAsync(DownloadExecution request,
        GogPreparedInstallPlan plan, GogPreparedInstallComponent component, CancellationToken ct)
    {
        try
        {
            var platform = component.Platform == "linux" ? GogInstallPlatform.Linux : GogInstallPlatform.Windows;
            var package = await installer.ResolveInstallerPackageAsync(component.Product, platform,
                component.Installer?.Language, ct).ConfigureAwait(false);
            if (package == null)
                return Result(DownloadReason.GogDlcInstallerUnavailable);
            if (GogInstallerArchive.GetRevision(package) != component.Revision ||
                component.Installer?.Group is { } group && group != package.GroupId)
                return Result(DownloadReason.GogOfferChanged);
            if (component.Parent is { } parent && package.BaseProductId == null &&
                (await installer.GetOwnedDlcCatalogAsync(parent, ct).ConfigureAwait(false)).Any(dlc => dlc.ProductId == component.Product))
                package = package with { BaseProductId = parent };
            if (component.Parent != package.BaseProductId)
                return Result(DownloadReason.GogOfferChanged);

            var original = GogInstallerArchive.GetStagingDirectory(package);
            StoreDirectoryDeletionHelper.PrepareDirectory(Path.GetDirectoryName(original)!);
            var attempt = GogInterruptedStaging.CreateNextAttempt(original, request.Job.Id,
                GogInterruptedStaging.LatestAttempt(original, request.Job.Id, component.Staging?.Attempt ?? 0));
            var destination = GogInterruptedStaging.PathForAttempt(original, request.Job.Id, attempt);
            var space = GogInstallSpaceService.Assess(package, destination, destination);
            if (space.Status is GogInstallSpaceStatus.InsufficientForDownload or GogInstallSpaceStatus.FreeSpaceUnavailable)
                return Result(DownloadReason.DownloadSpace);

            var limiter = request.Settings.BytesPerSecond > 0
                ? new DownloadRateLimiter(request.Settings.BytesPerSecond, TimeProvider.System) : null;
            var downloaded = await installer.DownloadInstallerPackageAsync(package, destination,
                new TransferProgress(progress => request.Progress(progress with { GogComponent = component.Title })),
                limiter, null, ct, queueJobId: request.Job.Id).ConfigureAwait(false);
            var payload = downloaded.LocalPayload?.Revision ?? GogInstallerArchive.GetRevision(package);
            if (payload != component.Payload)
                return Result(DownloadReason.GogOfferChanged);
            if (GogPreparedInstallSource.CaptureStaging(package, downloaded, payload, attempt) is not { Staging: { } source } prepared)
                return Result(DownloadReason.GogPreparedSourceUnavailable);
            var replacement = component with { Archive = null, Staging = source, Installer = prepared.Installer,
                State = GogInstallComponentState.Ready, Problem = GogInstallProblem.None, Operation = null, Destination = null };
            if (request.CheckpointGogPlan?.Invoke(plan.WithComponent(replacement)) != true)
                return Result(DownloadReason.GogPreparationCapacity);
            return Result(DownloadReason.GogRecoveredSourceReady);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Result(DownloadReason.None);
        }
        catch (GogArchiveRateLimit)
        {
            return Result(DownloadReason.GogRateLimited);
        }
        catch (Exception ex) when (GogInstallService.IsLikelyAuthenticationIssue(ex))
        {
            return Result(DownloadReason.SignIn);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException)
        {
            return Result(DownloadReason.NetworkFailure);
        }
        catch (GogInstallerChecksumException ex)
        {
            return Result(ex.IsInvalid ? DownloadReason.GogChecksumInvalid : DownloadReason.GogChecksumUnavailable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result(GogArchivePublication.StorageFailure(ex) ?? DownloadReason.ArchiveTransferFailed);
        }

        static DownloadOutcome Result(DownloadReason reason) => new(DownloadState.RepairRequired, reason, PayloadReady: true);
    }
}
