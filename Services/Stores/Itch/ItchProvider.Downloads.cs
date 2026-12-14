using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchProvider
{
    private readonly object _downloadsGate = new();
    private CancellationTokenSource? _activeDownload;
    private int _signingOut;

    internal Task<ItchPackageList> GetPackagesAsync(long gameId, CancellationToken ct) =>
        RunAsync(async (workspace, token) =>
        {
            if (!workspace.HasSession())
                throw new ItchException(ItchFailure.SignedOut);
            await using var butler = await StartAsync(workspace, token).ConfigureAwait(false);
            var accountId = await RequireOnlineAccountAsync(butler, token).ConfigureAwait(false);
            var access = await ReadPackageAccessAsync(butler, gameId, accountId, token).ConfigureAwait(false);
            var uploads = access.Accessible ? await ReadUploadsAsync(butler, gameId, token).ConfigureAwait(false) : [];
            return new ItchPackageList(accountId, workspace.DownloadSession(), access.Bundle, uploads, access.Page);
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
        Func<string, long?, CancellationToken, Task<T>> transfer, CancellationToken ct)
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
                await using (var butler = await StartAsync(workspace, transferToken).ConfigureAwait(false))
                {
                    if (await RequireOnlineAccountAsync(butler, transferToken).ConfigureAwait(false) != plan.AccountId)
                        throw new ItchException(ItchFailure.AccountChanged);

                    var access = await ReadPackageAccessAsync(butler, gameId, plan.AccountId, transferToken).ConfigureAwait(false);
                    if (!access.Accessible)
                        throw new ItchException(ItchFailure.DownloadDenied);
                    downloadKey = access.Key;
                    var uploads = await ReadUploadsAsync(butler, gameId, transferToken).ConfigureAwait(false);
                    if (!uploads.Any(upload => upload.Id == plan.UploadId && upload.BuildId == plan.BuildId && upload.Supported &&
                                               (platform == "linux" ? upload.Linux : upload.Windows)))
                        throw new ItchException(ItchFailure.DownloadDenied);
                }

                workspace.PrepareSession();
                var credential = ItchDownloadCredential.Read(workspace.Database, plan.AccountId);
                transferToken.ThrowIfCancellationRequested();
                return await transfer(credential, downloadKey, transferToken).ConfigureAwait(false);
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

    private static async Task<(bool Accessible, bool Bundle, long? Key, Uri? Page)> ReadPackageAccessAsync(
        IItchButler butler, long gameId, long profileId, CancellationToken ct)
    {
        var ownership = await butler.CallAsync(ItchRpcMethod.Ownership, new { gameId, profileId }, ct).ConfigureAwait(false);
        var key = ItchJson.Number(ownership, "downloadKeyId");
        var bundle = key <= 0 && (ItchJson.Number(ownership, "bundleId") > 0 || ItchJson.Text(ownership, "source") == "bundle");
        var game = ItchJson.Field(await butler.CallAsync(ItchRpcMethod.Game, new { gameId, fresh = true }, ct)
            .ConfigureAwait(false), "game");
        var page = Uri.TryCreate(ItchJson.Text(game, "url"), UriKind.Absolute, out var url) && url.Scheme == "https" &&
                   (url.Host == "itch.io" || url.Host.EndsWith(".itch.io", StringComparison.OrdinalIgnoreCase)) &&
                   string.IsNullOrEmpty(url.UserInfo) ? url : null;
        var supported = ItchJson.Number(game, "id") == gameId && ItchJson.Text(game, "type") == "default";
        var free = ItchJson.Number(game, "minPrice") == 0 && ItchJson.Text(game, "publishedAt") != null;
        return (!bundle && supported && (key > 0 || free), bundle, key > 0 ? key : null, page);
    }

    private static async Task<ItchUpload[]> ReadUploadsAsync(IItchButler butler, long gameId, CancellationToken ct) =>
        ItchJson.Items(await butler.CallAsync(ItchRpcMethod.Uploads, new { gameId, fresh = true }, ct).ConfigureAwait(false), "uploads")
            .Select(ItchUpload.Parse).Where(upload => upload.Id > 0).DistinctBy(upload => upload.Id).ToArray();
}
