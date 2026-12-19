using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogQueuedInstallScope(string Identity, string Target, IReadOnlyList<GogQueuedDlc> Dlcs);

internal sealed record GogQueuedDlc(string Product, string Title, string Previous);

public sealed partial class GogQueuedDownloadService
{
    internal async Task<DownloadOutcome> PrepareFamilyAsync(DownloadExecution request, string product,
        GogInstallPlatform platform, string installPath, string title, GogQueuedInstallScope scope, CancellationToken ct)
    {
        var archive = new GogArchiveManifestStore(checks: installer.ArchiveChecks);
        var job = request.Job;
        var plan = job.GogPlan;
        var durablePlan = plan is { Version: 2 } ? plan : null;
        var baseRevision = plan?.Base.Revision;
        var basePayload = plan?.Base.Payload;
        try
        {
            var boundBase = plan == null ? null : ReadPreparedPackage(plan.Base);
            var offeredBase = boundBase == null ? null :
                await installer.ResolveInstallerPackageAsync(product, platform, boundBase.Language, ct).ConfigureAwait(false);
            if (boundBase != null && offeredBase == null)
                return Result(DownloadState.Failed, DownloadReason.InstallerUnavailable);
            var language = boundBase?.Language;
            if (boundBase == null || offeredBase != null && (!GogInstallerFingerprint.HasProviderIdentity(offeredBase) ||
                    GogInstallerArchive.GetRevision(offeredBase) != plan!.Base.Revision || offeredBase.GroupId != boundBase.GroupId))
            {
                var result = await DownloadAsync(request, product, platform, installPath, null, ct, title,
                    resolvedPackage: offeredBase).ConfigureAwait(false);
                if (result.GogPlan == null)
                    return result;
                plan = result.GogPlan with { Dlcs = plan?.Dlcs };
                baseRevision = plan.Base.Revision;
                basePayload = plan.Base.Payload;
                language = ReadPreparedPackage(plan.Base)?.Language;
            }
            var current = plan!;
            var pending = scope.Dlcs.Select(dlc =>
                (current.Dlcs?.FirstOrDefault(component => component.Product == dlc.Product)
                 ?? new GogPreparedInstallComponent(dlc.Product, current.Base.Platform, "", "",
                     State: GogInstallComponentState.Pending, Parent: product))
                with { Title = dlc.Title, Previous = dlc.Previous }).ToArray();
            if (pending.Length is 0 or > 256 || string.IsNullOrWhiteSpace(language))
                return Result(DownloadState.Failed, DownloadReason.GogDlcInstallerUnavailable);

            plan = new GogPreparedInstallPlan(2, current.Base, pending, scope.Identity, scope.Target);
            if (!Checkpoint(plan))
                return Result(DownloadState.Failed, DownloadReason.GogPreparationCapacity);

            IReadOnlyList<GogDlcCatalogItem>? catalog = null;
            foreach (var component in pending)
            {
                ct.ThrowIfCancellationRequested();
                request.Progress(new(0, null, GogComponent: component.Title ?? component.Product));
                var bound = component.State == GogInstallComponentState.Ready ? ReadPreparedPackage(component) : null;
                var package = await installer.ResolveInstallerPackageAsync(component.Product, platform, language, ct).ConfigureAwait(false);
                if (package == null || string.IsNullOrWhiteSpace(package.GroupId))
                    return Result(DownloadState.Failed, DownloadReason.GogDlcInstallerUnavailable);
                if (package.BaseProductId == null)
                {
                    catalog ??= await installer.GetOwnedDlcCatalogAsync(product, ct).ConfigureAwait(false);
                    if (!catalog.Any(dlc => dlc.ProductId == component.Product))
                        return Result(DownloadState.Failed, DownloadReason.GogDlcInstallerUnavailable);
                    package = package with { BaseProductId = product };
                }
                if (package.BaseProductId != product)
                    return Result(DownloadState.Failed, DownloadReason.GogDlcInstallerUnavailable);

                if (bound != null && GogInstallerFingerprint.HasProviderIdentity(package) &&
                    component.Revision == GogInstallerArchive.GetRevision(package) && bound.GroupId == package.GroupId)
                    continue;

                // Product, revision, owner and attempt already address this component's staging.
                // A DLC preparation uses the parent's queue identity and never creates another entry.
                var variant = job with { StoreGameId = component.Product, Platform = component.Platform,
                    Revision = component.Revision, PayloadRevision = component.Payload, GogPlan = null,
                    GogRecoveryAttempt = component.Staging?.Attempt ?? 0, ArchiveInstallConsent = job.PublicationBased ? job.ArchiveInstallConsent : null,
                    OriginalScope = null, PreparedOriginals = null, PreparedDlcs = null, ArchiveImportedCleanupConsent = job.PublicationBased ? job.ArchiveImportedCleanupConsent : null };
                var result = await DownloadAsync(request with
                {
                    Job = variant,
                    Settings = job.PublicationBased ? request.Settings : request.Settings with { KeepGogInstallers = false },
                    Progress = progress => request.Progress(progress with { GogComponent = component.Title ?? component.Product })
                }, component.Product, platform, installPath, null, ct, title, resolvedPackage: package).ConfigureAwait(false);
                if (result.GogPlan?.Base is not { } prepared)
                    return Result(result.State, result.Reason, result.RetryAt);

                var next = plan.WithComponent(prepared with { Parent = product, Title = component.Title, Previous = component.Previous });
                if (!Checkpoint(next))
                    return Result(DownloadState.Failed, DownloadReason.GogPreparationCapacity);
                plan = next;
            }
            return Result(DownloadState.InstallationPending, DownloadReason.ManualGogInstallation);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Result(DownloadState.Queued, DownloadReason.None);
        }
        catch (GogArchiveRateLimit ex)
        {
            return Result(DownloadState.Failed, DownloadReason.GogRateLimited, ex.RetryAt);
        }
        catch (Exception ex) when (GogInstallService.IsLikelyAuthenticationIssue(ex))
        {
            return Result(DownloadState.Failed, DownloadReason.SignIn);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return Result(DownloadState.Failed, DownloadReason.NetworkFailure);
        }

        bool Checkpoint(GogPreparedInstallPlan value)
        {
            if (request.CheckpointGogPlan?.Invoke(value) == false)
                return false;
            durablePlan = value;
            return true;
        }

        DownloadOutcome Result(DownloadState state, DownloadReason reason, DateTimeOffset? retry = null) =>
            new(state, reason, PayloadReady: durablePlan != null || basePayload != null,
                PayloadRevision: durablePlan?.Base.Payload ?? basePayload, ResolvedRevision: durablePlan?.Base.Revision ?? baseRevision,
                RetryAt: retry, GogPlan: durablePlan, GogProduct: product,
                GogPlatform: GogInstallerArchive.GetPlatformName(platform));

        GogInstallerPackage? ReadPreparedPackage(GogPreparedInstallComponent component)
        {
            try
            {
                using var source = component.Archive == null ? GogPreparedInstallSource.OpenStaging(component) :
                    archive.OpenPreparedArchive(request.Settings, component, ct);
                return source.Package;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return null;
            }
        }
    }
}
