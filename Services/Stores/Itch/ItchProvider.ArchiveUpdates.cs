using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchProvider
{
    private string? _archiveRetryContext;
    private DateTimeOffset? _archiveRetryAt;

    internal void DeferArchiveChecksUntil(string? context, DateTimeOffset retryAt)
    {
        if (context == null || context != ArchiveAccountContext) return;
        lock (_downloadsGate)
        {
            if (_archiveRetryContext != context || _archiveRetryAt == null || _archiveRetryAt < retryAt)
            {
                _archiveRetryContext = context;
                _archiveRetryAt = retryAt;
            }
        }
    }

    private void ClearArchiveRetry()
    {
        lock (_downloadsGate)
        {
            _archiveRetryContext = null;
            _archiveRetryAt = null;
        }
    }

    private sealed record ArchiveVariantScope(ItchArchiveVariant Variant, ItchArchiveStore.Entry[] Entries, string[] Basis);

    internal async Task CheckArchivedUploadsAsync(IReadOnlyCollection<ItchArchiveStore.Entry> entries,
        Action<string?, ItchArchiveCheck[], int, int> report, CancellationToken ct, Action<long, Guid>? account = null, bool prepareDownload = false)
    {
        var variants = entries.GroupBy(ItchArchiveVariant.From).Where(group => group.Key.CanCheck)
            .Select(group => new ArchiveVariantScope(group.Key, group.ToArray(), ItchArchiveUpdate.Basis(group))).ToArray();
        var games = variants.GroupBy(group => group.Variant.Game!.Value).ToArray();
        if (games.Length == 0) return;
        var started = DateTimeOffset.UtcNow;
        var completed = 0;
        var delivered = new HashSet<ItchArchiveVariant>();
        var context = ArchiveAccountContext;
        try
        {
            await RunAsync(async (workspace, token) =>
            {
                if (!workspace.HasSession()) throw new ItchException(ItchFailure.SignedOut);
                lock (_downloadsGate)
                    if (_archiveRetryContext == context && _archiveRetryAt > DateTimeOffset.UtcNow)
                        throw new ItchException(ItchFailure.RateLimited, _archiveRetryAt);
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
                connect.CancelAfter(TimeSpan.FromSeconds(20));
                await using var butler = await StartAsync(workspace, connect.Token).ConfigureAwait(false);
                var accountId = await RequireOnlineAccountAsync(butler, connect.Token).ConfigureAwait(false);
                context = ItchHostState.ArchiveAccountContext(workspace.DownloadSession());
                account?.Invoke(accountId, workspace.DownloadSession());
                connect.CancelAfter(Timeout.InfiniteTimeSpan);
                string? credential = null;
                int consecutiveFailures = 0;
                ItchFailure? previousFailure = null;
                foreach (var group in games)
                {
                    token.ThrowIfCancellationRequested();
                    lock (_downloadsGate)
                        if (_signingOut != 0) throw new ItchException(ItchFailure.AccountChanged);
                    using var game = CancellationTokenSource.CreateLinkedTokenSource(token);
                    game.CancelAfter(TimeSpan.FromSeconds(30));
                    var results = new List<ItchArchiveCheck>();
                    try
                    {
                        await CheckArchivedGameAsync(butler, accountId, group.Key, group, started, results,
                            () => credential ??= ItchDownloadCredential.Read(workspace.Database, accountId), game.Token, prepareDownload).ConfigureAwait(false);
                    }
                    catch (ItchException ex) when (IsGameFailure(ex.Failure))
                    {
                        var checkedVariants = results.Select(result => result.Variant).ToHashSet();
                        results.AddRange(group.Where(variant => !checkedVariants.Contains(variant.Variant))
                            .Select(variant => FailedArchiveCheck(variant, started, ex.Failure)));
                    }
                    catch
                    {
                        // A timeout or cancellation can interrupt a later variant of the
                        // same game. Keep earlier completed comparisons in that game.
                        if (results.Count != 0) Publish(results, completed);
                        throw;
                    }
                    Publish(results, ++completed);
                    var failure = results.FirstOrDefault()?.Failure;
                    if (failure is ItchFailure.Catalog or ItchFailure.Forbidden or ItchFailure.DownloadDenied &&
                        results.All(result => result.Failure == failure))
                    {
                        consecutiveFailures = failure == previousFailure ? consecutiveFailures + 1 : 1;
                        previousFailure = failure;
                        if (consecutiveFailures >= (failure == ItchFailure.Catalog ? 3 : 8))
                            throw new ItchException(failure.Value);
                    }
                    else consecutiveFailures = 0;
                }
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (ItchException ex)
        {
            if (ex.Failure == ItchFailure.AccountChanged) throw;
            if (ex.Failure == ItchFailure.RateLimited && ex.RetryAt is { } retry)
                DeferArchiveChecksUntil(context, retry);
            CompleteFailures(ex.Failure, ex.RetryAt);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            CompleteFailures(ItchFailure.Offline);
        }

        void Publish(List<ItchArchiveCheck> results, int done)
        {
            delivered.UnionWith(results.Select(result => result.Variant));
            report(context, results.ToArray(), done, games.Length);
        }

        void CompleteFailures(ItchFailure failure, DateTimeOffset? retryAt = null) => report(context,
            variants.Where(variant => !delivered.Contains(variant.Variant))
                .Select(variant => FailedArchiveCheck(variant, started, failure, retryAt)).ToArray(), games.Length, games.Length);
    }

    private async Task CheckArchivedGameAsync(IItchButler butler, long accountId, long gameId,
        IEnumerable<ArchiveVariantScope> variants, DateTimeOffset started, List<ItchArchiveCheck> results,
        Func<string> getCredential, CancellationToken ct, bool prepareDownload)
    {
        var reply = await butler.CallAsync(ItchRpcMethod.Uploads, new { gameId, fresh = true }, ct).ConfigureAwait(false);
        var uploads = ParseFreshUploads(reply, gameId, variants.Any(scope => scope.Variant.Platform == ItchPlatform.Browser));
        var byId = uploads.ToLookup(upload => upload.Id);
        PackageAccess? access = null;
        var probes = new Dictionary<long, ItchPackageTransfer.PartialIdentity?>();
        var historical = new Dictionary<(long Upload, long Build), long?>();
        var transfer = packageTransfer ?? ItchPackageTransfer.Shared;
        foreach (var scope in variants)
        {
            ct.ThrowIfCancellationRequested();
            try { results.Add(await Observe(scope).ConfigureAwait(false)); }
            catch (ItchException ex) when (IsGameFailure(ex.Failure))
            { results.Add(FailedArchiveCheck(scope, started, ex.Failure)); }
        }

        async Task<ItchArchiveCheck> Observe(ArchiveVariantScope scope)
        {
            var key = scope.Variant;
            var candidates = byId[key.Upload].ToArray();
            if (candidates.Length == 0)
            {
                // An accessible list can omit an upload. Without access
                // evidence we cannot distinguish permission from removal.
                await RequireAccess().ConfigureAwait(false);
                var alternatives = uploads.Where(candidate => candidate.MatchesPlatform(key.Platform) &&
                    candidate.Status is ItchUploadStatus.Ready or ItchUploadStatus.ProbeRequired or ItchUploadStatus.External)
                    .Select(candidate => candidate.Id).Distinct().Count();
                return Success(ItchArchiveUpdateReason.UploadMissing, alternatives: alternatives);
            }
            if (candidates.Length != 1) return Success(ItchArchiveUpdateReason.AmbiguousUpload);
            var upload = candidates[0];
            if (upload.Status == ItchUploadStatus.InconsistentBuild) return Success(ItchArchiveUpdateReason.ConflictingBuild);
            if (!MatchesArchiveVariant(key, upload)) return Success(ItchArchiveUpdateReason.VariantChanged);
            if (upload.Storage == "build" && (upload.Status != ItchUploadStatus.Ready || upload.BuildId == null))
                return Success(ItchArchiveUpdateReason.UnavailableBuild);

            ItchPackageTransfer.PartialIdentity? validator = null;
            if (key.Origin == ItchArchiveOrigin.Classic && scope.Entries.Any(entry =>
                entry.Available && (entry.Observation?.Evidence ?? entry.Receipt.Evidence).Validator != null))
            {
                await RequireAccess().ConfigureAwait(false);
                if (!probes.TryGetValue(key.Upload!.Value, out validator))
                {
                    validator = await transfer.ReadClassicValidatorAsync(key.Upload.Value, access!.Value.Key, getCredential(), ct)
                        .ConfigureAwait(false);
                    probes.Add(key.Upload.Value, validator);
                }
            }

            var numbers = key.Origin == ItchArchiveOrigin.Wharf && upload.BuildNumber > 0 &&
                !scope.Entries.Any(entry => entry.Available && (entry.Observation?.BuildId ?? entry.Receipt.BuildId) == upload.BuildId)
                ? await PriorBuildNumbers(scope, upload).ConfigureAwait(false) : null;
            var check = Success(ItchArchiveUpdateReason.Unchecked, new(upload.BuildId, ItchArchiveOffer.From(upload), validator, numbers));
            if (prepareDownload && ItchArchiveUpdate.Evaluate(key, scope.Entries, check).CanDownload)
            {
                if (!upload.CanTransfer) return Success(ItchArchiveUpdateReason.UnavailableBuild);
                await RequireAccess().ConfigureAwait(false);
            }
            return check;

            ItchArchiveCheck Success(ItchArchiveUpdateReason reason, ItchArchiveOnlineOffer? offer = null, int alternatives = 0) =>
                new(key, scope.Basis, started, DateTimeOffset.UtcNow, offer, reason, AlternativeUploads: alternatives);
        }

        async Task<Dictionary<long, long>?> PriorBuildNumbers(ArchiveVariantScope scope, ItchUpload upload)
        {
            var numbers = new Dictionary<long, long>();
            var uploadId = scope.Variant.Upload!.Value;
            var missing = scope.Entries.Where(entry => entry.Available &&
                (entry.Observation?.Evidence ?? entry.Receipt.Evidence).Offer.BuildNumber == null)
                .Select(entry => entry.Observation?.BuildId ?? entry.Receipt.BuildId)
                .OfType<long>().Distinct().Where(id => id != upload.BuildId && id != upload.ParentBuildId).Take(8);
            foreach (var prior in missing)
            {
                if (!historical.TryGetValue((uploadId, prior), out var number))
                {
                    if (historical.Count >= 8) break;
                    try
                    {
                        await RequireAccess().ConfigureAwait(false);
                        var builds = await transfer.ReadBuildsAsync(uploadId, prior, access!.Value.Key, getCredential(), ct)
                            .ConfigureAwait(false);
                        number = builds.Where(build => ItchJson.Number(build, "gameId") is 0 || ItchJson.Number(build, "gameId") == gameId)
                            .Select(upload.ForHistoricalBuild).OfType<ItchUpload>()
                            .SingleOrDefault(build => build.BuildId == prior)?.BuildNumber;
                    }
                    catch (ItchException ex) when (IsGameFailure(ex.Failure))
                    { number = null; }
                    historical.Add((uploadId, prior), number);
                }
                if (number > 0) numbers.Add(prior, number.Value);
            }
            return numbers.Count == 0 ? null : numbers;
        }

        async Task RequireAccess()
        {
            access ??= await ReadPackageAccessAsync(butler, gameId, accountId, ct, requireFresh: true).ConfigureAwait(false);
            if (!access.Value.Accessible) throw new ItchException(ItchFailure.DownloadDenied);
        }
    }

    private static ItchArchiveCheck FailedArchiveCheck(ArchiveVariantScope scope, DateTimeOffset started, ItchFailure failure, DateTimeOffset? retryAt = null) =>
        new(scope.Variant, scope.Basis, started, null, null, ItchArchiveUpdateReason.Failed, failure, DateTimeOffset.UtcNow, RetryAt: retryAt);

    private static bool IsGameFailure(ItchFailure failure) =>
        failure is ItchFailure.Catalog or ItchFailure.NotFound or ItchFailure.Forbidden or ItchFailure.DownloadDenied;

    // Shared fresh-list validation for installed and archived checks.
    private static ItchUpload[] ParseFreshUploads(JsonElement reply, long gameId, bool browserGame = false)
    {
        if (ItchJson.Field(reply, "stale").ValueKind == JsonValueKind.True)
            throw new ItchException(ItchFailure.Offline);
        if (ItchJson.Field(reply, "uploads").ValueKind is not (JsonValueKind.Array or JsonValueKind.Null) ||
            ItchJson.Field(reply, "hasMore").ValueKind == JsonValueKind.True ||
            ItchJson.Field(reply, "partial").ValueKind == JsonValueKind.True)
            throw new ItchException(ItchFailure.Catalog);
        var items = ItchJson.Items(reply, "uploads");
        if (items.Any(item => ItchJson.Number(item, "id") <= 0 ||
            ItchJson.Number(item, "gameId") is > 0 and var owner && owner != gameId ||
            ItchJson.Number(ItchJson.Field(item, "build"), "gameId") is > 0 and var buildGame && buildGame != gameId))
            throw new ItchException(ItchFailure.Catalog);
        return items.Select(item => ItchUpload.Parse(item, browserGame)).ToArray();
    }

    internal static bool MatchesArchiveVariant(ItchArchiveVariant variant, ItchUpload upload) =>
        upload.Id == variant.Upload && upload.MatchesPlatform(variant.Platform) &&
        (upload.ChannelName == null || ItchArchiveMetadata.Label(upload.ChannelName) != null) &&
        variant.Channel == ItchArchiveMetadata.Label(upload.ChannelName) &&
        upload.Status is not (ItchUploadStatus.Demo or ItchUploadStatus.Extra or ItchUploadStatus.Preorder or ItchUploadStatus.InconsistentBuild) &&
        (variant.Origin switch
        {
            ItchArchiveOrigin.Wharf => upload.Storage == "build",
            ItchArchiveOrigin.Classic => upload.Storage == "hosted" && upload.BuildId == null,
            ItchArchiveOrigin.External => upload.Storage == "external",
            _ => upload.Storage is "hosted" or "build" or "external"
        });
}
