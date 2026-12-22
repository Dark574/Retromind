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

    internal async Task CheckUpdatesAsync(DownloadSettings settings, ItchProvider provider, string? product,
        Action<UpdateBatch> report, CancellationToken ct)
    {
        var entries = await Task.Run(() => ListProduct(settings, product, ct, includeAssociated: true), ct).ConfigureAwait(false);
        var target = entries.FirstOrDefault()?.Target ?? Current(settings);
        var known = entries.FirstOrDefault()?.Catalog?.Manifest;
        var scope = known?.Packages.Select(receipt => ItchArchiveVariant.From(new Entry(target, receipt, false)
            { Catalog = entries[0].Catalog })).ToHashSet() ?? [];
        var entryGroups = entries.GroupBy(ItchArchiveVariant.From).ToDictionary(group => group.Key, group => group.ToArray());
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
            }, run.Token).ConfigureAwait(false);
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
                        if (entryGroups.TryGetValue(check.Variant, out var currentEntries) &&
                            ItchArchiveUpdate.Evaluate(check.Variant, currentEntries, previous).Status != ItchArchiveUpdateStatus.Unchecked)
                        {
                            var preserved = previous with { StartedAt = check.StartedAt, Failure = check.Failure, FailedAt = check.FailedAt, RetryAt = check.RetryAt };
                            saved[check.Variant] = preserved;
                            changed.Add(preserved);
                            continue;
                        }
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
