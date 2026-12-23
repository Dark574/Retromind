using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchArchiveStore
{
    internal const string UpdateFileName = ".retromind-itch-updates.json";
    private const int UpdateFileVersion = 1;
    private const string UpdateLockName = ".retromind-itch-updates.lock";

    private sealed record UpdateFile(int Version, Guid Archive, string? Context, ItchArchiveCheck[] Checks);
    internal sealed record UpdateBatch(ItchArchiveTarget Target, string? Context, ItchArchiveCheck[] Checks, int Completed, int Total, ItchArchiveVariant[]? Removed = null);

    internal Dictionary<ItchArchiveVariant, ItchArchiveCheck> ReadUpdateChecks(DownloadSettings settings, string? context)
    {
        var (root, target) = ReadTarget(settings);
        return ReadUpdateChecks(root, target.Id, context);
    }

    private static Dictionary<ItchArchiveVariant, ItchArchiveCheck> ReadUpdateChecks(
        StoreDirectoryDeletionHelper.DirectoryIdentity root, Guid archive, string? context)
    {
        try
        {
            var file = Read<UpdateFile>(root, UpdateFileName, MaxManifestBytes);
            if (file == null || file.Version != UpdateFileVersion || file.Archive != archive || file.Context != context ||
                file.Checks == null || file.Checks.Length > MaxPackages ||
                file.Checks.Any(check => check?.IsValid != true) ||
                file.Checks.Sum(check => (long)check.Basis.Length) > MaxPackages)
                return [];
            return file.Checks.ToDictionary(check => check.Variant);
        }
        catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The optional check file can always be reconstructed.
            return [];
        }
    }

    internal ItchDownloadPlan[] UpdatePlans(DownloadSettings settings, ItchArchiveTarget target, string context,
        long account, Guid session, string? product, IEnumerable<ItchArchiveCheck> checks, CancellationToken ct)
    {
        if (Current(settings) != target) throw new ItchException(ItchFailure.ArchiveChanged);
        var saved = ReadUpdateChecks(settings, context);
        var groups = ListProduct(settings, product, ct, includeAssociated: true).ToLookup(ItchArchiveVariant.From);
        var plans = new List<ItchDownloadPlan>();
        foreach (var check in checks.DistinctBy(check => check.Variant))
        {
            ct.ThrowIfCancellationRequested();
            if (check.Failure != null || check.Offer == null ||
                !saved.TryGetValue(check.Variant, out var latest) || latest.StartedAt != check.StartedAt ||
                latest.Failure != null || latest.SucceededAt != check.SucceededAt)
                continue;
            var entries = groups[check.Variant].ToArray();
            if (!ItchArchiveUpdate.Evaluate(check.Variant, entries, latest).CanDownload) continue;
            plans.Add(new(account, session, latest.Variant.Upload, latest.Offer!.Build, Guid.Empty, 0, 0, 0, null,
                SharedStagingOnly: true, Archive: new(target, entries[0].Receipt.Title, latest.Offer.Metadata, Only: true,
                    Update: latest, Cleanup: AuthorizeCleanup(settings, entries, latest.Offer, latest))));
        }
        return plans.ToArray();
    }

    internal Entry[] FindSourceCandidates(DownloadSettings settings, string product, string platform, ItchDownloadPlan plan, CancellationToken ct)
    {
        if (plan.TechnicalSourceKey(product, platform) == null || settings.ItchArchiveIdentity == null) return [];
        var offered = new ItchArchiveOnlineOffer(plan.BuildId, plan.SourceOffer!, plan.Archive?.SourceValidator);
        return ListProduct(settings, product, ct).Where(entry => entry.Available && !entry.RemovalPending &&
            entry.Receipt.UploadId == plan.UploadId && entry.Receipt.Platform == platform &&
            entry.Receipt.Origin == (plan.BuildId == null ? ItchArchiveOrigin.Classic : ItchArchiveOrigin.Wharf) &&
            entry.Receipt.Evidence.Offer.Channel == offered.Metadata.Channel &&
            ItchArchiveUpdate.Compare(entry, offered).Status == ItchArchiveUpdateStatus.Current &&
            (offered.Build != null || offered.Validator == null || HasValidator(entry, offered.Validator))).ToArray();
    }

    internal static bool HasValidator(Entry entry, ItchPackageTransfer.PartialIdentity identity) =>
        (entry.Observation?.Evidence ?? entry.Receipt.Evidence).Validator == identity && entry.Receipt.Length == identity.Length;

    internal ItchArchiveUpdate CheckOrder(DownloadSettings settings, ItchArchiveOrder order, CancellationToken ct)
    {
        Open(order.Target, settings);
        var check = order.Update!;
        var entries = ListProduct(settings, check.Variant.Product, ct, includeAssociated: true)
            .Where(entry => ItchArchiveVariant.From(entry) == check.Variant).ToArray();
        return EvaluateOrder(check, entries);
    }

    private static ItchArchiveUpdate EvaluateOrder(ItchArchiveCheck check, IReadOnlyList<Entry> entries)
    {
        var decision = ItchArchiveUpdate.Evaluate(check.Variant, entries, check);
        if (decision.Status == ItchArchiveUpdateStatus.Current && check.Offer is { Build: null, Validator: { } identity } &&
            !entries.Any(entry => entry.Available && !entry.RemovalPending && HasValidator(entry, identity)))
            return decision with { Status = ItchArchiveUpdateStatus.UpdateAvailable, Reason = ItchArchiveUpdateReason.ChangedValidator };
        return decision;
    }

    internal async Task CheckUpdatesAsync(DownloadSettings settings, ItchProvider provider, string? product,
        Action<UpdateBatch> report, CancellationToken ct, Action<long, Guid>? account = null, bool prepareDownload = false)
    {
        var entries = await Task.Run(() => ListProduct(settings, product, ct, includeAssociated: true), ct).ConfigureAwait(false);
        var target = entries.FirstOrDefault()?.Target ?? Current(settings);
        var known = entries.FirstOrDefault()?.Catalog?.Manifest;
        var scope = known?.Packages.Select(receipt => ItchArchiveVariant.From(new Entry(target, receipt, false)
            { Catalog = entries[0].Catalog })).ToHashSet() ?? [];
        var pending = new List<ItchArchiveCheck>();
        var interval = Stopwatch.StartNew();
        var context = provider.ArchiveAccountContext;
        if (context != null && ReadUpdateChecks(settings, context).Values.Max(check => check.RetryAt) is { } retry)
            provider.DeferArchiveChecksUntil(context, retry);
        var complete = 0;
        var total = 0;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? writeFailure = null;
        try
        {
            await provider.CheckArchivedUploadsAsync(entries, (current, checks, done, count) =>
            {
                if (context != current)
                {
                    pending.Clear();
                    context = current;
                }
                pending.AddRange(checks);
                complete = done;
                total = count;
                if (done == count || pending.Count >= 512 || interval.ElapsedMilliseconds >= 5000 ||
                    pending.Count >= 32 && interval.ElapsedMilliseconds >= 500)
                    TryFlush();
            }, run.Token, account, prepareDownload).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (writeFailure != null) { }
        finally
        {
            // Keep completed results when the user cancels the remaining requests.
            if (writeFailure == null) TryFlush();
        }
        if (writeFailure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(writeFailure).Throw();

        void TryFlush()
        {
            try { Flush(); }
            catch (Exception ex) when (ex is ItchException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                writeFailure = ex;
                run.Cancel();
            }
        }

        void Flush()
        {
            if (pending.Count == 0) return;
            if (context != provider.ArchiveAccountContext)
            {
                pending.Clear();
                return;
            }
            var root = Open(target, settings);
            // Optional check metadata has its own short write lease. Package
            // publication, installation and removal can continue independently.
            var lockPath = Path.Combine(root.Path, UpdateLockName);
            using var lease = LinuxFileSystemHelper.OpenRegularFile(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                StoreDirectoryDeletionHelper.ReadRegularChild(root, lockPath, singleLink: true), exclusiveLease: true);
            var saved = ReadUpdateChecks(root, target.Id, context);
            var removed = saved.Keys.Where(key => !scope.Contains(key)).ToList();
            foreach (var key in removed) saved.Remove(key);
            var changed = new List<ItchArchiveCheck>();
            foreach (var check in pending)
            {
                if (saved.TryGetValue(check.Variant, out var previous))
                {
                    if (previous.StartedAt > check.StartedAt) continue;
                    if (check.SucceededAt == null && previous.SucceededAt != null)
                    {
                        // Keep the last successful observation (and its own basis/date),
                        // even if the current projection no longer uses it for display.
                        var preserved = previous with { StartedAt = check.StartedAt, Failure = check.Failure, FailedAt = check.FailedAt, RetryAt = check.RetryAt };
                        saved[check.Variant] = preserved;
                        changed.Add(preserved);
                        continue;
                    }
                }
                saved[check.Variant] = check;
                changed.Add(check);
            }
            var retained = saved.Values.OrderByDescending(check => check.StartedAt).ToArray();
            if (retained.Sum(check => (long)check.Basis.Length) > MaxPackages)
            {
                var count = 0;
                retained = retained.Where(check =>
                {
                    if (count + check.Basis.Length > MaxPackages) return false;
                    count += check.Basis.Length;
                    return true;
                }).ToArray();
                var retainedKeys = retained.Select(check => check.Variant).ToHashSet();
                removed.AddRange(saved.Keys.Where(key => !retainedKeys.Contains(key)));
                changed.RemoveAll(check => !retainedKeys.Contains(check.Variant));
            }
            VerifyRoot(root, target, settings);
            if (context != provider.ArchiveAccountContext)
            {
                pending.Clear();
                return;
            }
            ItchPackageTransfer.WriteRecord(root, Path.Combine(root.Path, UpdateFileName),
                new UpdateFile(UpdateFileVersion, target.Id, context, retained), MaxManifestBytes);
            pending.Clear();
            report(new(target, context, changed.ToArray(), complete, total, removed.Count == 0 ? null : removed.ToArray()));
            interval.Restart();
        }
    }
}
