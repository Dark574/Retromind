using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog.Auth;

namespace Retromind.Services.Stores.Gog;

public sealed partial class GogQueuedDownloadService(GogInstallService installer)
{
    internal Task WithInstallerTransferAsync(Action action) => installer.WithInstallerTransferAsync(action);

    internal Action<GogStagingReceiptWrite>? StagingReceiptReplacing
    {
        set => installer.StagingReceiptReplacing = value;
    }

    internal Func<string, GogStagingArchiveProof, DownloadSettings, bool?>? StagingArchiveConfirmed
    {
        set => installer.StagingArchiveConfirmed = value;
    }

    internal event Action<GogArchiveDestination>? ArchivePublished
    {
        add => installer.ArchivePublished += value;
        remove => installer.ArchivePublished -= value;
    }

    internal async Task<DownloadOutcome> DownloadAsync(DownloadExecution request, string gameId,
        GogInstallPlatform platform, string? installPath, string? installedRevision, CancellationToken ct,
        string? gameTitle = null, bool hasInstalledDlcs = false, GogInstallerPackage? resolvedPackage = null)
    {
        if (request.Settings.GameArchiveDisabled && request.Job.Kind == DownloadKind.OfflineInstaller && !request.Job.InstallRequested)
            return new(DownloadState.Paused, DownloadReason.GameArchiveDisabled);
        string? revision = null;
        try
        {
            if ((request.Job.Kind == DownloadKind.OfflineInstaller || request.Settings.EffectiveKeepGogInstallers) &&
                request.Job.ArchiveTarget is { } target && target != GogArchiveTarget.Capture(request.Settings))
                return new(DownloadState.Failed, DownloadReason.ArchiveTargetChanged);
            GogAuthService.CatalogSession? archiveSession = null;
            GogArchiveDestination? pinnedDestination = null;
            GogInstallerPackage? package;
            if (request.Job.ArchiveDownload is { } plan)
            {
                var volume = GogArchiveVolume.Validate(request.Settings);
                var store = new GogArchiveManifestStore();
                pinnedDestination = await store.ResolveDestinationAsync(request.Settings, volume,
                    plan.Product, plan.BaseProduct, ct).ConfigureAwait(false);
                if (pinnedDestination.RelativePath != plan.RelativeDirectory)
                    throw new GogArchivePublicationDeferred(DownloadReason.ArchiveAssignmentRequired);
                store.ValidateOrder(pinnedDestination, plan, ct);
                (package, archiveSession) = await installer.ResolveArchiveDownloadAsync(plan, ct).ConfigureAwait(false);
            }
            else
                package = resolvedPackage ?? await installer.ResolveInstallerPackageAsync(gameId, platform, ct).ConfigureAwait(false);
            if (package == null)
                return new(DownloadState.Failed, DownloadReason.InstallerUnavailable, PayloadUnavailable: true);

            revision = GogInstallerArchive.GetRevision(package);
            if (request.Job.Kind == DownloadKind.Update && revision == installedRevision &&
                GogInstallerFingerprint.HasProviderIdentity(package))
                return new(DownloadState.Completed, ResolvedRevision: revision, PayloadUnavailable: true);

            var originalStage = GogInstallerArchive.GetStagingDirectory(package);
            var attempt = GogInterruptedStaging.LatestAttempt(originalStage, request.Job.Id,
                request.Job.Revision == revision ? request.Job.GogRecoveryAttempt : 0);
            var outcome = await installer.UseQueuedStagingAsync(package,
                () => DownloadPackageAsync(request, package, revision, installPath, gameTitle, archiveSession, pinnedDestination, ct,
                    attempt, next => attempt = next, hasInstalledDlcs)).ConfigureAwait(false);
            return outcome with { GogRecoveryAttempt = attempt };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(DownloadState.Queued, ResolvedRevision: revision);
        }
        catch (GogArchiveVolumeException ex)
        {
            return new(DownloadState.Failed, ex.Reason);
        }
        catch (GogArchivePublicationDeferred ex)
        {
            return new(DownloadState.Failed, ex.Reason, ResolvedRevision: revision);
        }
        catch (GogArchiveOfferChanged)
        {
            return Unavailable(DownloadReason.GogOfferChanged);
        }
        catch (GogArchiveRateLimit ex)
        {
            return new(DownloadState.Failed, DownloadReason.GogRateLimited, RetryAt: ex.RetryAt);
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
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is System.Net.Http.HttpRequestException or
            System.Net.Sockets.SocketException or OperationCanceledException)
        {
            return Unavailable(DownloadReason.NetworkFailure);
        }

        DownloadOutcome Unavailable(DownloadReason reason) =>
            new(DownloadState.Failed, reason, ResolvedRevision: revision, PayloadUnavailable: true);
    }

    private async Task<DownloadOutcome> DownloadPackageAsync(DownloadExecution request, GogInstallerPackage package,
        string revision, string? installPath, string? gameTitle, GogAuthService.CatalogSession? archiveSession,
        GogArchiveDestination? registeredArchive, CancellationToken ct, int attempt,
        Action<int> recordAttempt, bool hasInstalledDlcs)
    {
        var archiveJob = request.Job.Kind == DownloadKind.OfflineInstaller;
        var offlineOnly = archiveJob && !request.Job.InstallRequested;
        var needsPlan = !offlineOnly && request.QueueManagesGogStaging && !hasInstalledDlcs;
        var originalStage = GogInstallerArchive.GetStagingDirectory(package);
        var staging = GogInterruptedStaging.PathForAttempt(originalStage, request.Job.Id, attempt);
        var pendingPayload = request.Job.Revision == revision ? request.Job.PayloadRevision : null;
        string? archive = null;
        string? readOnlyArchive = null;
        string? legacyArchive = null;
        GogArchiveVolume? archiveVolume = null;
        var order = request.Job.ArchiveDownload;
        string? publishedGeneration = null;
        GogArchivePackageReceipt? publishedReceipt = null;
        GogStagingCleanup? stagingCleanup = null;
        GogQueuedStagingRelease? stagingRelease = null;
        GogDownloadedInstallerPackage? downloaded = null;
        var publishing = false;
        DownloadReason? deferredArchive = null;
        var limit = request.Settings.BytesPerSecond;
        var limiter = limit > 0 ? new DownloadRateLimiter(limit, TimeProvider.System) : null;
        try
        {
            if (archiveJob || request.Settings.EffectiveKeepGogInstallers)
            {
                try
                {
                    if (await PrepareArchiveAsync().ConfigureAwait(false) is { } existing)
                        return existing;
                }
                catch (GogArchivePublicationDeferred ex) when (!offlineOnly)
                {
                    DeferArchive(ex);
                }
            }
            else if (!request.Settings.GameArchiveDisabled && GogArchiveTarget.Capture(request.Settings).IsConfirmed)
            {
                try
                {
                    archiveVolume = GogArchiveVolume.Validate(request.Settings);
                    registeredArchive = await installer.ResolveArchiveDestinationAsync(request.Settings, archiveVolume,
                        package, null, ct, installPath).ConfigureAwait(false);
                    GogInstallerArchive.EnsureSeparateFromInstallation(registeredArchive.FullPath, installPath);
                    readOnlyArchive = registeredArchive.FullPath;
                    if (TryPrepareRegisteredArchive() is { } existing)
                        return existing;
                }
                catch (GogArchivePublicationDeferred ex)
                {
                    DeferArchive(ex);
                    deferredArchive = null;
                }
                catch (Exception ex) when (ex is not GogQueueCapacityException && ex is IOException or UnauthorizedAccessException)
                {
                    archiveVolume = null;
                    registeredArchive = null;
                }
            }

            if (offlineOnly && order != null && archive != null && registeredArchive != null &&
                request.SharedArchiveStaging is { Staging: not null } shared)
            {
                GogPreparedInstallSource? source = null;
                try { source = GogPreparedInstallSource.OpenStaging(shared); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // The other queue entry may have released or invalidated its source.
                }
                using (source)
                {
                    if (source != null && GogInstallerFingerprint.HasProviderIdentity(source.Package) &&
                        GogInstallerArchive.GetRevision(source.Package) == revision && source.Package.GroupId == package.GroupId &&
                        source.Package.BaseProductId == package.BaseProductId)
                    {
                        // Publish using the existing source evidence. Its owning plan
                        // retains staging and controls its eventual release.
                        publishing = true;
                        await installer.ArchivePackageAsync(package, archive, source.Files, ct,
                            archiveVolume: archiveVolume, registeredArchive: registeredArchive, order: order,
                            accountCurrent: archiveSession == null ? null : () => installer.IsArchiveAccountCurrent(archiveSession),
                            publishedReceipt: RecordReceipt).ConfigureAwait(false);
                        return Ready(true, revision, shared.Payload, publishedGeneration);
                    }
                }
            }

            if (needsPlan && pendingPayload != null && FindPreparedStaging(pendingPayload) is { } retained)
                return WithPreparedPlan(Ready(false, revision, pendingPayload, null, deferredArchive), retained);
            if (needsPlan && GogInstallerFingerprint.HasProviderIdentity(package) && pendingPayload != revision &&
                FindPreparedStaging(revision) is { } existingStage)
                return WithPreparedPlan(Ready(false, revision, revision, null, deferredArchive), existingStage);

            if (GogInterruptedStaging.RequiresFreshAttempt(package, staging, request.Job.Id))
            {
                attempt = GogInterruptedStaging.CreateNextAttempt(originalStage, request.Job.Id, attempt);
                staging = GogInterruptedStaging.PathForAttempt(originalStage, request.Job.Id, attempt);
                recordAttempt(attempt);
            }

            var space = GogInstallSpaceService.Assess(package, staging, staging);
            if (space.Status is GogInstallSpaceStatus.InsufficientForDownload or GogInstallSpaceStatus.FreeSpaceUnavailable)
                return await RetainedPayloadAsync(DownloadState.WaitingForSpace, DownloadReason.DownloadSpace).ConfigureAwait(false);
            if (registeredArchive != null && archive != null && space.InstallerBytes is > 0 &&
                !GogInstallSpaceService.CanFitAdditionalCopy(staging, archive, space, archiveVolume))
                return await RetainedPayloadAsync(DownloadState.WaitingForSpace, DownloadReason.ArchiveSpace).ConfigureAwait(false);

            if (!offlineOnly && installPath != null && space.InstallerBytes is > 0 &&
                !GogInstallSpaceService.CanFitAdditionalCopy(staging, installPath, space))
                return await RetainedPayloadAsync(DownloadState.WaitingForSpace, DownloadReason.InstallationSpace).ConfigureAwait(false);

            try { downloaded = await PrepareDownloadAsync().ConfigureAwait(false); }
            catch (IOException ex) when (!offlineOnly && (ex is GogArchivePublicationDeferred ||
                !request.Settings.EffectiveKeepGogInstallers && ex is GogArchiveVolumeException))
            {
                DeferArchive(ex as GogArchivePublicationDeferred ??
                    new GogArchivePublicationDeferred(DownloadReason.ArchiveBusy));
                if (!request.Settings.EffectiveKeepGogInstallers)
                    deferredArchive = null;
                downloaded = await PrepareDownloadAsync().ConfigureAwait(false);
            }
            if (archive != null)
            {
                publishing = true;
                CheckpointPublication(downloaded.LocalPayload?.Revision ?? revision, downloaded.StagingEvidenceId);
                await installer.ArchivePackageAsync(package, archive, downloaded, ct, releaseQueueStaging: !request.QueueManagesGogStaging,
                    archiveVolume: archiveVolume, registeredArchive: registeredArchive, order: order,
                    accountCurrent: archiveSession == null ? null : () => installer.IsArchiveAccountCurrent(archiveSession),
                    publishedReceipt: RecordReceipt,
                    installAuthorization: request.Job.ArchiveInstallAuthorization,
                    stagingCleanup: cleanup => stagingCleanup = cleanup, queueJobId: request.Job.Id,
                    recoveryAttempt: attempt, confirmedStaging: request.QueueManagesGogStaging
                        ? proof => PrepareRelease(proof, downloaded.StagingEvidenceId ?? Guid.Empty)
                        : null).ConfigureAwait(false);
            }

            return WithPreparedPlan(Ready(offlineOnly, revision, downloaded.LocalPayload?.Revision ?? revision,
                offlineOnly && order != null ? publishedGeneration : null, deferredArchive,
                KeptStaging(stagingCleanup)) with { GogStagingRelease = stagingRelease }, CapturePlan(downloaded.LocalPayload?.Revision ?? revision));
        }
        catch (GogQueueCapacityException)
        {
            return await RetainedPayloadAsync(DownloadState.Failed, DownloadReason.GogPreparationCapacity).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && downloaded != null)
        {
            // The queue keeps its pause/cancel state and persists the payload it can verify on retry.
            return new(DownloadState.Failed, PayloadReady: true,
                PayloadRevision: downloaded.LocalPayload?.Revision ?? revision, ResolvedRevision: revision);
        }
        catch (GogArchivePublicationDeferred ex)
        {
            if (!offlineOnly && downloaded != null)
                return WithPreparedPlan(Ready(false, revision, downloaded.LocalPayload?.Revision ?? revision, null, ex.Reason),
                    CapturePlan(downloaded.LocalPayload?.Revision ?? revision));
            return await RetainedPayloadAsync(DownloadState.Failed, ex.Reason).ConfigureAwait(false);
        }
        catch (GogArchiveOfferChanged)
        {
            return await RetainedPayloadAsync(DownloadState.Failed, DownloadReason.GogOfferChanged).ConfigureAwait(false);
        }
        catch (Exception ex) when (downloaded != null && GogInstallService.IsLikelyAuthenticationIssue(ex))
        {
            return await RetainedPayloadAsync(DownloadState.Failed, DownloadReason.SignIn).ConfigureAwait(false);
        }
        catch (GogArchiveVolumeException ex)
        {
            return await RetainedPayloadAsync(DownloadState.Failed, ex.Reason).ConfigureAwait(false);
        }
        catch (GogArchiveDurabilityException ex)
        {
            return await RetainedPayloadAsync(DownloadState.Failed,
                GogArchivePublication.StorageFailure(ex) ?? DownloadReason.GogArchiveDurabilityUnconfirmed).ConfigureAwait(false);
        }
        catch (GogInsufficientDiskSpaceException)
        {
            return publishing
                ? await RetainedPayloadAsync(DownloadState.Failed, DownloadReason.ArchiveSpace).ConfigureAwait(false)
                : await RetainedPayloadAsync(DownloadState.WaitingForSpace, DownloadReason.DownloadSpace).ConfigureAwait(false);
        }
        catch (Exception ex) when (publishing && ex is IOException or UnauthorizedAccessException)
        {
            return await RetainedPayloadAsync(DownloadState.Failed,
                GogArchivePublication.StorageFailure(ex) ?? DownloadReason.ArchiveTransferFailed).ConfigureAwait(false);
        }
        catch (IOException ex) when (archiveVolume != null && archive == null)
        {
            return await RetainedPayloadAsync(DownloadState.Failed,
                GogArchivePublication.StorageFailure(ex) ?? DownloadReason.ArchiveVolumeUnverified).ConfigureAwait(false);
        }

        async Task<DownloadOutcome?> PrepareArchiveAsync()
        {
            archiveVolume = registeredArchive?.Volume ?? GogArchiveVolume.Validate(request.Settings);
            if (archiveVolume.ArchiveId != null && registeredArchive == null)
                registeredArchive = await installer.ResolveArchiveDestinationAsync(request.Settings, archiveVolume,
                    package, null, ct, installPath).ConfigureAwait(false);
            archive = registeredArchive?.FullPath ?? GogInstallerArchive.GetPackageDirectory(request.Settings, package, gameTitle: gameTitle);
            legacyArchive = order == null ? GogInstallerArchive.GetLegacyPackageDirectory(request.Settings, package) : null;
            GogInstallerArchive.EnsureSeparateFromInstallation(archive, installPath);
            if (legacyArchive != null)
                GogInstallerArchive.EnsureSeparateFromInstallation(legacyArchive, installPath);
            archiveVolume.VerifyPath(archive);
            if (registeredArchive != null && TryPrepareRegisteredArchive() is { } prepared)
                return prepared;
            publishing = true;
            var retainedPayload = pendingPayload ?? GogInstallerPayload.ReadArchiveRetryRevision(staging);
            GogStagingArchiveProof? confirmed = null;
            var existing = await installer.FindVerifiedArchiveAsync(package, archive, legacyArchive, ct,
                retainedPayload, archiveVolume, registeredArchive, confirmDurability: registeredArchive == null,
                confirmed: proof => confirmed = proof).ConfigureAwait(false);
            if (existing == null && registeredArchive != null && order == null)
            {
                var previous = GogInstallerArchive.GetPackageDirectory(request.Settings, package, gameTitle: gameTitle);
                GogInstallerArchive.EnsureSeparateFromInstallation(previous, installPath);
                if (previous != archive)
                    existing = await installer.FindVerifiedArchiveAsync(package, previous, null, ct,
                        retainedPayload, archiveVolume).ConfigureAwait(false);
            }
            if (existing is { } verified)
            {
                CheckpointPublication(verified.PayloadRevision);
                if (registeredArchive != null)
                {
                    publishing = true;
                    var files = GogInstallerArchive.GetSafeFileNames(package)
                        .Select(name => Path.Combine(verified.Directory, name)).ToArray();
                    // Confirm the receipt under the archive lease, including after an interrupted sync.
                    await installer.ArchivePackageAsync(package, archive,
                        new(verified.Directory, files[0], files), ct, archiveVolume: archiveVolume,
                        registeredArchive: registeredArchive, order: order,
                        accountCurrent: archiveSession == null ? null : () => installer.IsArchiveAccountCurrent(archiveSession),
                        publishedReceipt: RecordReceipt,
                        installAuthorization: request.Job.ArchiveInstallAuthorization, confirmedStaging: proof => confirmed = proof)
                        .ConfigureAwait(false);
                }
                if (confirmed != null)
                {
                    if (request.QueueManagesGogStaging)
                        PrepareRelease(confirmed);
                    else
                        stagingCleanup = await installer.ReleaseConfirmedQueuedArchiveAsync(package, confirmed, request.Job.Id, attempt).ConfigureAwait(false);
                }
                var plan = CapturePlan(verified.PayloadRevision);
                if (needsPlan && plan == null)
                {
                    // Legacy copies without a durable archive binding can still supply verified queue staging.
                    readOnlyArchive = archive;
                    archive = null;
                    publishing = false;
                    stagingRelease = null;
                    return null;
                }
                return WithPreparedPlan(Ready(offlineOnly, revision, verified.PayloadRevision,
                    offlineOnly && order != null ? publishedGeneration : null,
                    stagingProtected: KeptStaging(stagingCleanup)) with { GogStagingRelease = stagingRelease }, plan);
            }
            if (order != null && registeredArchive != null)
                new GogArchiveManifestStore().RepairDirectories(registeredArchive, package, ct);
            publishing = false;
            return null;
        }

        void PrepareRelease(GogStagingArchiveProof proof, Guid? evidence = null)
        {
            stagingRelease = GogQueuedStagingRelease.Capture(package, request.Job.Id, attempt, evidence,
                proof.PayloadRevision, proof, request.Settings);
            if (stagingRelease == null && Directory.Exists(staging))
                stagingCleanup = new(staging, GogStagingCleanupStatus.Protected);
            if (stagingRelease != null && request.CheckpointGogStaging?.Invoke(stagingRelease) == false)
                throw new GogQueueCapacityException();
        }

        void CheckpointPublication(string payload, Guid? evidence = null)
        {
            if (request.CheckpointGogStaging == null)
                return;
            var pending = GogQueuedStagingRelease.Capture(package, request.Job.Id, attempt, evidence,
                payload, settings: request.Settings, awaitingArchive: true);
            if (pending != null && !request.CheckpointGogStaging(pending))
                throw new GogQueueCapacityException();
        }

        Task<GogDownloadedInstallerPackage> PrepareDownloadAsync() => installer.DownloadInstallerPackageAsync(package,
            staging, new TransferProgress(request.Progress), limiter, null, ct, archiveDirectory: archive ?? readOnlyArchive,
            legacyArchiveDirectory: legacyArchive, preparedPayloadRevision: pendingPayload, archiveVolume: archiveVolume,
            registeredArchive: registeredArchive, protectArchiveStaging: offlineOnly || request.Settings.EffectiveKeepGogInstallers,
            queueJobId: request.Job.Id, repairArchivedParts: order != null);

        void RecordReceipt(GogArchivePackageReceipt receipt)
        {
            publishedGeneration = receipt.GenerationId;
            publishedReceipt = receipt;
        }

        GogPreparedInstallPlan? CapturePlan(string payload)
        {
            if (!needsPlan)
                return null;
            if (publishedReceipt is { } receipt &&
                GogArchiveManifestStore.CapturePreparedArchive(receipt, payload, package) is { IsValid: true } archived)
                return new(1, archived);
            return downloaded != null &&
                GogPreparedInstallSource.CaptureStaging(package, downloaded, payload, attempt) is { IsValid: true } staged
                ? new(1, staged) : null;
        }

        GogPreparedInstallPlan? FindPreparedStaging(string payload)
        {
            if (!Directory.Exists(staging))
                return null;
            try
            {
                var files = GogInstallerArchive.GetSafeFileNames(package).Select(name => Path.Combine(staging, name)).ToArray();
                var downloadedPackage = new GogDownloadedInstallerPackage(staging,
                    GogInstallService.SelectPrimaryInstallerFile(files, package.Platform), files);
                return GogPreparedInstallSource.CaptureStaging(package, downloadedPackage, payload, attempt) is { IsValid: true } part
                    ? new(1, part) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        DownloadOutcome WithPreparedPlan(DownloadOutcome outcome, GogPreparedInstallPlan? plan)
        {
            if (plan != null)
                return outcome with { GogPlan = plan, GogProduct = plan.Base.Product, GogPlatform = plan.Base.Platform };
            return needsPlan ? outcome with { State = DownloadState.Failed, Reason = DownloadReason.GogPreparationRequired,
                GogStagingRelease = null } : outcome;
        }

        DownloadOutcome? TryPrepareRegisteredArchive()
        {
            if (!needsPlan)
                return null;
            var payload = GogInstallerFingerprint.HasProviderIdentity(package) ? revision : pendingPayload;
            if (payload == null)
                return null;
            var platform = GogInstallerArchive.GetPlatformName(package.Platform);
            var store = new GogArchiveManifestStore(checks: installer.ArchiveChecks);
            var plan = store.ReconstructPreparedInstall(request.Settings, request.Job with
            {
                StoreGameId = package.GameId, Platform = platform, Revision = revision, PayloadRevision = payload
            }, package.Platform, ct);
            if (plan == null)
                return null;
            try
            {
                using var source = store.OpenPreparedArchive(request.Settings, plan.Base, ct);
                if (package.GroupId != source.Package.GroupId || package.BaseProductId != source.Package.BaseProductId)
                    return null;
                // A restart may rediscover the publication before the original queue result was
                // saved. Recover the exact staging release from the already confirmed receipt.
                if (archiveVolume != null && Directory.Exists(staging))
                    PrepareRelease(GogArchiveManifestStore.CapturePreparedStagingProof(source, archiveVolume, payload, ct));
                return WithPreparedPlan(Ready(false, revision, payload, null, stagingProtected: KeptStaging(stagingCleanup))
                    with { GogStagingRelease = stagingRelease }, plan);
            }
            catch (Exception ex) when (ex is not GogQueueCapacityException && ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        void DeferArchive(GogArchivePublicationDeferred ex)
        {
            deferredArchive = ex.Reason;
            publishing = false;
            var volume = archiveVolume;
            archive = null;
            readOnlyArchive = null;
            legacyArchive = null;
            archiveVolume = null;
            registeredArchive = null;
            if (ex.Reason is not (DownloadReason.ArchiveAssignmentRequired or DownloadReason.GogArchiveFolderConflict) || volume == null)
                return;
            // Legacy layouts can still supply an exact verified payload for installation.
            try
            {
                var previous = GogInstallerArchive.GetPackageDirectory(request.Settings, package, gameTitle: gameTitle);
                var legacy = GogInstallerArchive.GetLegacyPackageDirectory(request.Settings, package);
                GogInstallerArchive.EnsureSeparateFromInstallation(previous, installPath);
                GogInstallerArchive.EnsureSeparateFromInstallation(legacy, installPath);
                readOnlyArchive = previous;
                legacyArchive = legacy;
                archiveVolume = volume;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        async Task<DownloadOutcome> RetainedPayloadAsync(DownloadState state, DownloadReason reason)
        {
            var payload = GogInstallerFingerprint.HasProviderIdentity(package) ? revision
                : downloaded?.LocalPayload?.Revision ?? pendingPayload ?? GogInstallerPayload.ReadArchiveRetryRevision(staging);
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

    private static DownloadOutcome Ready(bool offlineOnly, string revision, string payloadRevision, string? generation,
        DownloadReason? deferredArchive = null, bool stagingProtected = false) =>
        new(offlineOnly ? DownloadState.Completed : DownloadState.InstallationPending,
            offlineOnly ? DownloadReason.None : deferredArchive ?? DownloadReason.ManualGogInstallation,
            PayloadReady: true, PayloadRevision: payloadRevision, ResolvedRevision: revision, PublishedArchiveGeneration: generation,
            GogStagingCleanupProtected: stagingProtected);

    private static bool KeptStaging(GogStagingCleanup? cleanup) =>
        cleanup?.Status is GogStagingCleanupStatus.Protected or GogStagingCleanupStatus.Incomplete;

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
