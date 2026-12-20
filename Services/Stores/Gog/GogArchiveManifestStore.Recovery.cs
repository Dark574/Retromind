using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveRecoveryOverview(GogArchiveManifestSnapshot Snapshot,
    LinuxFileSystemHelper.FileStamp? Previous, int? RecordedSets, IReadOnlyList<GogArchiveReceiptIssue> Issues,
    GogArchiveRecoveryPlan? Reconstruction = null);

internal sealed partial class GogArchiveManifestStore
{
    internal Task<GogArchiveRecoveryOverview> ReadRecoveryOverviewAsync(DownloadSettings selection, CancellationToken ct) =>
        Task.Run(() =>
        {
            try
            {
                using var archive = Open(selection);
                var overview = ReadOverview(archive, ct, checkMissingReceipts: false);
                var snapshot = overview.Manifest;
                var previous = snapshot.Status is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Recoverable
                    ? ReadPreviousManifest(archive) : null;
                var evidence = CanRebuild(snapshot) ? DiscoverPackages(archive, ct) : null;
                if (!SameSnapshot(Read(archive), snapshot))
                    return new GogArchiveRecoveryOverview(new(GogArchiveManifestStatus.Unavailable), null, null, []);
                return evidence == null ? new GogArchiveRecoveryOverview(snapshot, previous,
                    snapshot.Status == GogArchiveManifestStatus.Ready ? overview.Receipts.Count : null, overview.Issues)
                    : new GogArchiveRecoveryOverview(snapshot, previous, evidence.Receipts.Count, evidence.Issues, BuildPlan(snapshot, evidence));
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                return new GogArchiveRecoveryOverview(new(StatusFor(ex)), null, null, []);
            }
        }, ct);

    internal Task<GogArchiveRecoveryPlan> PlanRecoveryAsync(DownloadSettings selection, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            try
            {
                using var archive = Open(selection);
                var snapshot = Read(archive);
                if (!CanRebuild(snapshot))
                    return new GogArchiveRecoveryPlan(snapshot, [], []);
                var index = DiscoverPackages(archive, ct);
                return BuildPlan(snapshot, index);
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                return new GogArchiveRecoveryPlan(new GogArchiveManifestSnapshot(StatusFor(ex)), [], []);
            }
        }, ct);

    internal Task<GogArchiveManifestWriteResult> RestoreFromPackagesAsync(DownloadSettings selection,
        GogArchiveRecoveryPlan reviewed, IReadOnlyList<GogArchiveAssignment> chosen, CancellationToken ct = default)
    {
        var entries = chosen.ToImmutableArray();
        return Task.Run(() => RestoreFromPackages(selection, reviewed, entries, ct), ct);
    }

    private GogArchiveManifestWriteResult RestoreFromPackages(DownloadSettings selection,
        GogArchiveRecoveryPlan reviewed, ImmutableArray<GogArchiveAssignment> chosen, CancellationToken ct)
    {
        if (!CanRebuild(reviewed.Snapshot) || chosen.IsDefaultOrEmpty ||
            chosen.Any(item => !reviewed.Proposals.Any(proposal => proposal.Assignment == item)))
            return new(GogArchiveManifestWriteStatus.Blocked);
        var published = false;
        try
        {
            using var archive = Open(selection);
            if (!IsSameArchive(archive, reviewed.Snapshot))
                return new(GogArchiveManifestWriteStatus.Stale);
            using var lease = archive.TryLease();
            if (lease == null)
                return new(GogArchiveManifestWriteStatus.Busy);
            var current = Read(archive);
            if (!SameSnapshot(current, reviewed.Snapshot))
                return new(GogArchiveManifestWriteStatus.Stale, current);

            var verified = DiscoverPackages(archive, ct);
            var proposals = BuildPlan(current, verified);
            if (chosen.Any(item => !proposals.Proposals.Any(proposal => proposal.Assignment == item)))
                return new(GogArchiveManifestWriteStatus.Stale, current);

            var document = new GogArchiveManifest(GogArchiveManifest.CurrentSchema, archive.Id,
                chosen.OrderBy(item => item.ProductId, StringComparer.Ordinal).ToImmutableArray()) { SuppressionsRequired = archive.Directory.ObserveFile(SuppressionsFile) != null };
            if (Validate(archive, document) != GogArchiveManifestStatus.Ready)
                return new(GogArchiveManifestWriteStatus.InvalidAssignment);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
            if (bytes.Length > MaxManifestBytes)
                return new(GogArchiveManifestWriteStatus.InvalidAssignment);
            var evidence = chosen.Select(item => verified.Receipts.First(receipt => receipt.Assignment == item)).ToArray();
            archive.Directory.Flush();

            Write(archive, GogArchiveManifest.FileName, current.PrimaryIdentity, bytes, () => published = true, () =>
            {
                ct.ThrowIfCancellationRequested();
                if (!SameSnapshot(Read(archive), current) ||
                    Validate(archive, document) != GogArchiveManifestStatus.Ready ||
                    evidence.Any(receipt => FindReceipt(archive, receipt.Assignment.RelativePath, receipt.FileName) is not { } found ||
                        found.VerifiedUtc != receipt.VerifiedUtc || found.Assignment != receipt.Assignment))
                    throw new IOException("Archive recovery evidence changed before publication.");
            });
            var after = Read(archive);
            return new(after.Status == GogArchiveManifestStatus.Ready ? GogArchiveManifestWriteStatus.Saved :
                GogArchiveManifestWriteStatus.Uncertain, after);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return new(published ? GogArchiveManifestWriteStatus.Uncertain : GogArchiveManifestWriteStatus.Failed);
        }
    }

    private static bool CanRebuild(GogArchiveManifestSnapshot snapshot) =>
        snapshot.Status is GogArchiveManifestStatus.Missing or GogArchiveManifestStatus.Damaged or GogArchiveManifestStatus.Conflict ||
        snapshot.Status == GogArchiveManifestStatus.Recoverable &&
        snapshot.RecoveryCause is GogArchiveManifestStatus.Missing or GogArchiveManifestStatus.Damaged or GogArchiveManifestStatus.Conflict;

    private static GogArchiveReceiptIndex DiscoverPackages(Archive archive, CancellationToken ct)
    {
        var found = new List<GogArchivePackageReceipt>();
        var issues = new List<GogArchiveReceiptIssue>();
        var pending = new Stack<string>();
        pending.Push(".");
        while (pending.TryPop(out var relative))
        {
            ct.ThrowIfCancellationRequested();
            using var directory = archive.OpenDirectory(relative);
            if (directory == null)
                continue;
            try
            {
                foreach (var name in directory.EnumerateNames())
                {
                    ct.ThrowIfCancellationRequested();
                    var child = FromDirectory(relative, name);
                    if (IsReceiptName(name))
                    {
                        ReadRecoveryReceipt(child);
                        continue;
                    }
                    if (IsRelativeDirectory(child) && directory.ReadEntry(name, out _) is { IsDirectory: true } entry)
                    {
                        if (entry.MountId == directory.Identity.MountId)
                            pending.Push(child);
                        else
                            issues.Add(new(child, GogArchiveReceiptProblem.Unsafe));
                    }

                    void ReadRecoveryReceipt(string receiptPath)
                    {
                        try
                        {
                            var (receipt, problem) = ReadPackage(archive, directory, relative, name);
                            if (receipt == null)
                                issues.Add(new(receiptPath, problem));
                            else if (receipt.Pending != null)
                                issues.Add(new(receiptPath, GogArchiveReceiptProblem.PublicationPending, receipt.Assignment.ProductId, receipt));
                            else if (archive.FindDirectory(receipt.SourceDirectory) == null)
                            {
                                if (!CanHaveRemovedGenerationDirectory(receipt))
                                    issues.Add(new(receiptPath, GogArchiveReceiptProblem.Unsafe));
                            }
                            else
                                found.Add(receipt);
                        }
                        catch (Exception ex) when (IsFileError(ex))
                        {
                            issues.Add(new(receiptPath, GogArchiveReceiptProblem.Unsafe));
                        }
                    }
                }
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                issues.Add(new(relative, GogArchiveReceiptProblem.Unsafe));
            }
            if (archive.FindDirectory(relative) != directory.Identity)
                throw new IOException("The archive changed during recovery discovery.");
        }
        archive.Verify();
        return new GogArchiveReceiptIndex(found, issues);
    }

    private static GogArchiveRecoveryPlan BuildPlan(GogArchiveManifestSnapshot snapshot, GogArchiveReceiptIndex index)
    {
        var distinct = index.Receipts.GroupBy(receipt => (receipt.Assignment.ProductId, receipt.Assignment.RelativePath,
                receipt.Assignment.BaseProductId))
            .Select(group => group.OrderByDescending(receipt => receipt.VerifiedUtc).First().Assignment).ToArray();
        var duplicates = distinct.GroupBy(item => item.ProductId)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var shared = distinct.GroupBy(item => item.RelativePath)
            .Where(group => group.Select(item => item.BaseProductId ?? item.ProductId).Distinct().Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var proposals = distinct.OrderBy(item => item.ProductId, StringComparer.Ordinal)
            .ThenBy(item => item.RelativePath, StringComparer.Ordinal)
            .Select(item => new GogArchiveRecoveryProposal(item,
                duplicates.Contains(item.ProductId) || shared.Contains(item.RelativePath))).ToArray();
        return new GogArchiveRecoveryPlan(snapshot, proposals, index.Issues);
    }
}
