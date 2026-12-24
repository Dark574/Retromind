using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchProvider
{
    internal async Task<IReadOnlyDictionary<ItchUpdateTarget, ItchUpdateResult>> CheckInstalledUploadsAsync(
        string dataRoot, IReadOnlyCollection<ItchUpdateTarget> targets, CancellationToken ct,
        Action<int, int, ItchUpdateTarget?>? reportProgress = null)
    {
        var (results, pending) = await Task.Run(() => ReadUpdateTargets(dataRoot, targets, ct), ct).ConfigureAwait(false);
        var total = results.Count + pending.Count;
        reportProgress?.Invoke(results.Count, total, null);
        if (pending.Count == 0)
            return results;

        try
        {
            await RunAsync(async (workspace, token) =>
            {
                if (!workspace.HasSession())
                    throw new ItchException(ItchFailure.SignedOut);
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
                connect.CancelAfter(TimeSpan.FromSeconds(20));
                await using var butler = await StartAsync(workspace, connect.Token).ConfigureAwait(false);
                var accountId = await RequireOnlineAccountAsync(butler, connect.Token).ConfigureAwait(false);
                connect.CancelAfter(Timeout.InfiniteTimeSpan);
                foreach (var group in pending.GroupBy(entry => entry.Target.GameId!.Value))
                {
                    reportProgress?.Invoke(results.Count, total, group.First().Target);
                    using var game = CancellationTokenSource.CreateLinkedTokenSource(token);
                    game.CancelAfter(TimeSpan.FromSeconds(30));
                    try
                    {
                        await CheckGameUploadsAsync(workspace, butler, accountId, group.Key, group,
                            results, game.Token).ConfigureAwait(false);
                    }
                    catch (ItchException ex) when (ex.Failure is ItchFailure.Catalog or ItchFailure.NotFound or
                                                   ItchFailure.Forbidden or ItchFailure.DownloadDenied)
                    {
                        foreach (var entry in group)
                            results.TryAdd(entry.Target, ItchUpdateResult.FromFailure(ex.Failure));
                    }
                }
                reportProgress?.Invoke(results.Count, total, null);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (ItchException ex)
        {
            foreach (var entry in pending)
                results.TryAdd(entry.Target, ItchUpdateResult.FromFailure(ex.Failure));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            foreach (var entry in pending)
                results.TryAdd(entry.Target, new(ItchUpdateState.Offline));
        }
        return results;
    }

    private static (Dictionary<ItchUpdateTarget, ItchUpdateResult> Results,
        List<(ItchUpdateTarget Target, ItchInstallReceipt Receipt)> Pending) ReadUpdateTargets(
        string dataRoot, IEnumerable<ItchUpdateTarget> targets, CancellationToken ct)
    {
        var results = new Dictionary<ItchUpdateTarget, ItchUpdateResult>();
        var pending = new List<(ItchUpdateTarget, ItchInstallReceipt)>();
        foreach (var target in targets.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var receipt = target.ReadReceipt(dataRoot);
            if (receipt == null)
                results.Add(target, new(ItchUpdateState.ReceiptUnavailable));
            else if (receipt.PackageOrigin == ItchPackageOrigin.Provider && target.GameId > 0)
                pending.Add((target, receipt));
            else
                results.Add(target, ItchUpdateResult.Compare(receipt, null));
        }
        return (results, pending);
    }

    private async Task CheckGameUploadsAsync(ItchHostState.Workspace workspace, IItchButler butler, long accountId,
        long gameId, IEnumerable<(ItchUpdateTarget Target, ItchInstallReceipt Receipt)> entries,
        Dictionary<ItchUpdateTarget, ItchUpdateResult> results, CancellationToken ct)
    {
        var reply = await butler.CallAsync(ItchRpcMethod.Uploads, new { gameId, fresh = true }, ct).ConfigureAwait(false);
        var uploads = ParseFreshUploads(reply, gameId, entries.Any(entry => entry.Receipt.Platform == ItchPlatform.Browser)).ToLookup(upload => upload.Id);
        var probes = new Dictionary<long, (ItchPackageTransfer.PartialIdentity? Identity, ItchFailure? Failure)>();
        var historical = new Dictionary<(long Upload, long Build), long?>();
        PackageAccess? access = null;
        string? credential = null;
        foreach (var (target, receipt) in entries)
        {
            ct.ThrowIfCancellationRequested();
            var candidates = uploads[receipt.Upload!.Value];
            var upload = candidates.FirstOrDefault();
            var ambiguous = candidates.Skip(1).Any();
            ItchUpdateResult result = ambiguous ? new(ItchUpdateState.Unverified) : ItchUpdateResult.Compare(receipt, upload);
            if (!ambiguous && result.State == ItchUpdateState.Unverified && receipt.Build is { } original &&
                upload is { BuildId: not null, BuildNumber: > 0, Status: ItchUploadStatus.Ready } &&
                receipt.InstalledUpload?.Evidence?.BuildNumber == null)
            {
                var prior = receipt.InstalledUpload?.ObservedBuild ?? original;
                var key = (receipt.Upload!.Value, prior);
                if (!historical.TryGetValue(key, out var number) && historical.Count < 8)
                {
                    try
                    {
                        access ??= await ReadPackageAccessAsync(butler, gameId, accountId, ct, requireFresh: true).ConfigureAwait(false);
                        if (!access.Value.Accessible) throw new ItchException(ItchFailure.DownloadDenied);
                        credential ??= ItchDownloadCredential.Read(workspace.Database, accountId);
                        var builds = await (packageTransfer ?? ItchPackageTransfer.Shared)
                            .ReadBuildsAsync(key.Item1, prior, access.Value.Key, credential, ct).ConfigureAwait(false);
                        number = builds.Select(upload.ForHistoricalBuild).OfType<ItchUpload>()
                            .SingleOrDefault(build => build.BuildId == prior)?.BuildNumber;
                    }
                    catch (ItchException ex) when (IsGameFailure(ex.Failure)) { number = null; }
                    historical.Add(key, number);
                }
                if (number > 0)
                    result = ItchUpdateResult.Compare(receipt, upload, priorBuildNumbers: new() { [prior] = number.Value });
            }
            if (!ambiguous && ItchUpdateResult.CanReadValidator(receipt, upload, result))
            {
                if (!probes.TryGetValue(receipt.Upload!.Value, out var verdict))
                {
                    try
                    {
                        access ??= await ReadPackageAccessAsync(butler, gameId, accountId, ct).ConfigureAwait(false);
                        if (!access.Value.Accessible)
                            throw new ItchException(ItchFailure.DownloadDenied);
                        credential ??= ItchDownloadCredential.Read(workspace.Database, accountId);
                        var identity = await (packageTransfer ?? ItchPackageTransfer.Shared)
                            .ReadClassicValidatorAsync(receipt.Upload!.Value, access.Value.Key, credential, ct).ConfigureAwait(false);
                        verdict = (identity, null);
                    }
                    catch (ItchException ex) when (ex.Failure is ItchFailure.Forbidden or ItchFailure.DownloadDenied)
                    {
                        verdict = (null, ex.Failure);
                    }
                    probes.Add(receipt.Upload!.Value, verdict);
                }
                result = verdict.Failure is { } failure ? ItchUpdateResult.FromFailure(failure) :
                    ItchUpdateResult.Compare(receipt, upload, verdict.Identity);
            }
            if (result.State == ItchUpdateState.Available)
            {
                access ??= await ReadPackageAccessAsync(butler, gameId, accountId, ct, requireFresh: true).ConfigureAwait(false);
                if (!access.Value.Accessible) result = ItchUpdateResult.FromFailure(ItchFailure.DownloadDenied);
            }
            results.Add(target, result);
        }
    }
}
