using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchProvider
{
    private readonly object _downloadsGate = new();
    private CancellationTokenSource? _activeDownload;
    private int _signingOut;
    private readonly record struct PackageAccess(bool Accessible, bool Bundle, long? Key, Uri? Page, bool Browser);

    internal Task<ItchPackageList> GetPackagesAsync(long gameId, CancellationToken ct, ItchInstallReceipt? replacement = null) =>
        RunAsync(async (workspace, token) =>
        {
            if (!workspace.HasSession())
                throw new ItchException(ItchFailure.SignedOut);
            long accountId;
            PackageAccess access;
            ItchUpload[] uploads;
            await using (var butler = await StartAsync(workspace, token).ConfigureAwait(false))
            {
                accountId = await RequireOnlineAccountAsync(butler, token).ConfigureAwait(false);
                access = await ReadPackageAccessAsync(butler, gameId, accountId, token).ConfigureAwait(false);
                uploads = access.Accessible ? await ReadUploadsAsync(butler, gameId, access.Browser, token).ConfigureAwait(false) : [];
            }

            var historyUnavailable = false;
            if (replacement != null)
            {
                uploads = uploads.Where(upload => upload.MatchesPlatform(replacement.Platform) &&
                    (replacement.Build == null ? upload.BuildId == null && upload.Storage is "hosted" or "external" :
                        upload.Id == replacement.Upload && upload.Storage == "build" &&
                        (replacement.InstalledUpload?.Channel == null || replacement.InstalledUpload.Channel == upload.ChannelName)))
                    .ToArray();
                if (replacement.Build != null && uploads.SingleOrDefault() is { } channel &&
                    channel.Status is ItchUploadStatus.Ready or ItchUploadStatus.BuildUnavailable)
                {
                    try
                    {
                        workspace.PrepareSession();
                        var credential = ItchDownloadCredential.Read(workspace.Database, accountId);
                        var builds = await (packageTransfer ?? ItchPackageTransfer.Shared)
                            .ReadBuildsAsync(channel.Id ?? throw new ItchException(ItchFailure.DownloadDenied), null, access.Key, credential, token).ConfigureAwait(false);
                        uploads = uploads.Concat(builds.Select(channel.ForHistoricalBuild).OfType<ItchUpload>())
                            .DistinctBy(upload => upload.BuildId).ToArray();
                    }
                    catch (ItchException exception) when (exception.Failure is ItchFailure.DownloadDenied or ItchFailure.Offline or ItchFailure.Catalog)
                    {
                        historyUnavailable = true;
                    }
                }
            }

            if (uploads.Any(upload => upload.Status == ItchUploadStatus.ProbeRequired))
            {
                workspace.PrepareSession();
                var credential = ItchDownloadCredential.Read(workspace.Database, accountId);
                var transfer = packageTransfer ?? ItchPackageTransfer.Shared;
                var ambiguous = Enumerable.Range(0, uploads.Length)
                    .Where(index => uploads[index].Status == ItchUploadStatus.ProbeRequired).ToArray();
                await Parallel.ForEachAsync(ambiguous, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token },
                    async (index, probeToken) => uploads[index] = await transfer
                        .ProbeHostedArchiveAsync(uploads[index], access.Key, credential, probeToken).ConfigureAwait(false))
                    .ConfigureAwait(false);
            }
            return new ItchPackageList(accountId, workspace.DownloadSession(), access.Bundle, uploads, access.Page, historyUnavailable);
        }, ct);

    internal Task<bool> IsDownloadSessionCurrentAsync(ItchDownloadPlan plan, CancellationToken ct) =>
        RunAsync(async (workspace, token) =>
        {
            if (!workspace.HasSession() || workspace.DownloadSession() != plan.Session)
                return false;
            await using var butler = await StartAsync(workspace, token).ConfigureAwait(false);
            var profile = await ReadSavedProfileAsync(butler, token).ConfigureAwait(false);
            return profile is { } saved && ItchJson.Number(saved, "id") == plan.AccountId;
        }, ct);

    internal Task<T> WithDownloadCredentialAsync<T>(long gameId, ItchDownloadPlan plan, string platform,
        Func<string, long?, CancellationToken, Task<T>> transfer, CancellationToken ct) =>
        WithDownloadCredentialAsync(gameId, plan, platform, (key, downloadKey, _, token) => transfer(key, downloadKey, token), ct);

    internal Task<bool> ProbeExternalPackageAsync(long gameId, ItchDownloadPlan plan, string platform, CancellationToken ct) =>
        WithDownloadCredentialAsync(gameId, plan, platform, async (credential, key, token) =>
        {
            await (packageTransfer ?? ItchPackageTransfer.Shared).ProbeExternalArchiveAsync(plan, key, credential, token)
                .ConfigureAwait(false);
            return true;
        }, ct);

    internal Task<ItchPackageTransfer.PartialIdentity?> ReadDownloadValidatorAsync(long gameId, ItchDownloadPlan plan,
        string platform, CancellationToken ct) =>
        WithDownloadCredentialAsync(gameId, plan, platform, (credential, key, _, token) =>
            (packageTransfer ?? ItchPackageTransfer.Shared).ReadClassicValidatorAsync(plan.UploadId!.Value, key, credential, token), ct);

    internal Task<ItchLocalPackage> DownloadPackageAsync(long gameId, ItchDownloadPlan plan, string platform,
        StoreDirectoryDeletionHelper.DirectoryIdentity workspace, long bytesPerSecond, Action<DownloadProgress> progress,
        Action<string> reportRestart, CancellationToken ct) =>
        WithDownloadCredentialAsync(gameId, plan, platform, (credential, key, upload, token) =>
            (packageTransfer ?? ItchPackageTransfer.Shared).DownloadAsync(workspace, plan, key, credential,
                bytesPerSecond, progress, token, reportRestart, plan.ExternalDownload ? null : upload.LaunchTargets,
                providerUpload: upload), ct);

    internal Task<T> WithDownloadCredentialAsync<T>(long gameId, ItchDownloadPlan plan, string platform,
        Func<string, long?, ItchUpload, CancellationToken, Task<T>> transfer, CancellationToken ct)
    {
        return RunAsync(async (workspace, token) =>
        {
            using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(token);
            lock (_downloadsGate)
            {
                if (_signingOut != 0)
                    throw new ItchException(ItchFailure.AccountChanged);
                _activeDownload = interrupted;
            }

            try
            {
                var transferToken = interrupted.Token;
                if (!workspace.HasSession() || workspace.DownloadSession() != plan.Session)
                    throw new ItchException(ItchFailure.AccountChanged);

                long? downloadKey;
                ItchUpload selectedUpload;
                await using (var butler = await StartAsync(workspace, transferToken).ConfigureAwait(false))
                {
                    if (await RequireOnlineAccountAsync(butler, transferToken).ConfigureAwait(false) != plan.AccountId)
                        throw new ItchException(ItchFailure.AccountChanged);

                    var access = await ReadPackageAccessAsync(butler, gameId, plan.AccountId, transferToken).ConfigureAwait(false);
                    if (!access.Accessible)
                        throw new ItchException(ItchFailure.DownloadDenied);
                    downloadKey = access.Key;
                    var uploads = plan.Archive?.Update != null
                        ? ParseFreshUploads(await butler.CallAsync(ItchRpcMethod.Uploads, new { gameId, fresh = true }, transferToken).ConfigureAwait(false), gameId, access.Browser)
                        : await ReadUploadsAsync(butler, gameId, access.Browser, transferToken).ConfigureAwait(false);
                    selectedUpload = uploads.SingleOrDefault(upload => upload.Id == plan.UploadId &&
                        upload.MatchesPlatform(platform))
                        ?? throw new ItchException(ItchFailure.DownloadDenied);
                }

                if (plan.Archive?.Update is { } update)
                {
                    if (!MatchesArchiveVariant(update.Variant, selectedUpload) ||
                        selectedUpload.BuildId != update.Offer!.Build ||
                        !SameRevision(update.Offer.Metadata, ItchArchiveOffer.From(selectedUpload), update.Offer.Build, platform))
                        throw new ItchException(ItchFailure.ArchiveChanged);
                }
                else if (plan.Archive?.Validator != null && !SameRevision(plan.Archive.Offer,
                    ItchArchiveOffer.From(selectedUpload), plan.BuildId, platform))
                    throw new ItchException(ItchFailure.ArchiveChanged);
                workspace.PrepareSession();
                var credential = ItchDownloadCredential.Read(workspace.Database, plan.AccountId);
                if (plan.Replacement?.Channel is { } channel && selectedUpload.ChannelName != channel)
                    throw new ItchException(ItchFailure.DownloadDenied);
                if (selectedUpload.BuildId != plan.BuildId)
                {
                    if (plan.BuildId is not { } wanted || selectedUpload.Storage != "build" ||
                        selectedUpload.Status is not (ItchUploadStatus.Ready or ItchUploadStatus.BuildUnavailable))
                        throw new ItchException(ItchFailure.DownloadDenied);
                    var approvedReplacement = plan.Replacement is { Build: { } previous } replacement &&
                        replacement.Upload == selectedUpload.Id && (wanted >= previous || replacement.ConfirmedOlder || replacement.ConfirmedNewer);
                    var pinnedArchive = plan.Archive is { } archive && archive.Offer.Channel == ItchArchiveOffer.From(selectedUpload).Channel;
                    if (!approvedReplacement && !pinnedArchive)
                        throw new ItchException(ItchFailure.DownloadDenied);
                    var builds = await (packageTransfer ?? ItchPackageTransfer.Shared)
                        .ReadBuildsAsync(selectedUpload.Id ?? throw new ItchException(ItchFailure.DownloadDenied), wanted, downloadKey, credential, transferToken).ConfigureAwait(false);
                    selectedUpload = builds.Select(selectedUpload.ForHistoricalBuild).OfType<ItchUpload>()
                        .SingleOrDefault(upload => upload.BuildId == wanted) ?? throw new ItchException(ItchFailure.DownloadDenied);
                }
                if (!(plan.ExternalDownload ? selectedUpload.CanProbeExternal : selectedUpload.CanTransfer))
                    throw new ItchException(ItchFailure.DownloadDenied);
                if (!plan.ExternalDownload && !selectedUpload.Supported)
                {
                    var transport = packageTransfer ?? ItchPackageTransfer.Shared;
                    var checkedUpload = await transport.ProbeHostedArchiveAsync(selectedUpload, downloadKey, credential, transferToken)
                        .ConfigureAwait(false);
                    if (!checkedUpload.Supported)
                        throw new ItchException(checkedUpload.Status switch
                        {
                            ItchUploadStatus.Unavailable => ItchFailure.DownloadDenied,
                            ItchUploadStatus.FormatUnverified => ItchFailure.Offline,
                            _ => ItchFailure.InvalidPackage
                        });
                }
                transferToken.ThrowIfCancellationRequested();
                return await transfer(credential, downloadKey, selectedUpload, transferToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && interrupted.IsCancellationRequested)
            {
                throw new ItchException(ItchFailure.AccountChanged);
            }
            finally
            {
                lock (_downloadsGate)
                    _activeDownload = null;
            }
        }, ct);
    }

    internal static bool SameRevision(ItchArchiveOffer checkedOffer, ItchArchiveOffer current, long? build, string platform) =>
        checkedOffer.Channel == current.Channel && checkedOffer.MatchesArchitecture(current, platform) &&
        (build != null ? checkedOffer.BuildNumber == current.BuildNumber && checkedOffer.ParentBuildId == current.ParentBuildId &&
            checkedOffer.DeveloperVersion == current.DeveloperVersion :
            checkedOffer.CatalogLength == current.CatalogLength && checkedOffer.UpdatedAt == current.UpdatedAt &&
            checkedOffer.Filename == current.Filename);

    private static async Task<long> RequireOnlineAccountAsync(IItchButler butler, CancellationToken ct)
    {
        var account = await ReadAccountAsync(butler, ct).ConfigureAwait(false);
        if (account.Connection != ItchConnection.Online || account.Profile == null)
            throw new ItchException(account.Connection switch
            {
                ItchConnection.InvalidCredentials => ItchFailure.InvalidCredentials,
                ItchConnection.Offline => ItchFailure.Offline,
                _ => ItchFailure.SignedOut
            });
        return long.Parse(account.Profile.AccountId, CultureInfo.InvariantCulture);
    }

    private static async Task<PackageAccess> ReadPackageAccessAsync(
        IItchButler butler, long gameId, long profileId, CancellationToken ct, bool requireFresh = false)
    {
        var ownership = await butler.CallAsync(ItchRpcMethod.Ownership, new { gameId, profileId }, ct).ConfigureAwait(false);
        var key = ItchJson.Number(ownership, "downloadKeyId");
        var bundle = key <= 0 && (ItchJson.Number(ownership, "bundleId") > 0 || ItchJson.Text(ownership, "source") == "bundle");
        var reply = await butler.CallAsync(ItchRpcMethod.Game, new { gameId, fresh = true }, ct).ConfigureAwait(false);
        if (requireFresh && ItchJson.Field(reply, "stale").ValueKind == System.Text.Json.JsonValueKind.True)
            throw new ItchException(ItchFailure.Offline);
        var game = ItchJson.Field(reply, "game");
        var page = Uri.TryCreate(ItchJson.Text(game, "url"), UriKind.Absolute, out var url) && url.Scheme == "https" &&
                   (url.Host == "itch.io" || url.Host.EndsWith(".itch.io", StringComparison.OrdinalIgnoreCase)) &&
                   string.IsNullOrEmpty(url.UserInfo) ? url : null;
        var type = ItchJson.Text(game, "type");
        var supported = ItchJson.Number(game, "id") == gameId && type is "default" or "html";
        var free = ItchJson.Number(game, "minPrice") == 0 && ItchJson.Text(game, "publishedAt") != null;
        return new(!bundle && supported && (key > 0 || free), bundle, key > 0 ? key : null, page, type == "html");
    }

    private static async Task<ItchUpload[]> ReadUploadsAsync(IItchButler butler, long gameId, bool browser, CancellationToken ct) =>
        ItchJson.Items(await butler.CallAsync(ItchRpcMethod.Uploads, new { gameId, fresh = true }, ct).ConfigureAwait(false), "uploads")
            .Select(item => ItchUpload.Parse(item, browser)).Where(upload => upload.Id > 0).DistinctBy(upload => upload.Id).ToArray();
}
