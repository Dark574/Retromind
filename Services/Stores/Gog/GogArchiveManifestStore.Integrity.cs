using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveIntegrityStatus { Complete, Incomplete, Cancelled, Unavailable, Busy, Changed }
internal enum GogArchiveIntegrityFinding { Match, Missing, Damaged, Changed, Unreadable, Removed, Unrecorded, ReceiptIssue, IdentityChanged }

internal sealed record GogArchiveIntegrityFile(string Product, string RelativePath, GogArchiveIntegrityFinding Finding,
    string? Generation = null, string? Version = null, GogArchiveReceiptProblem? ReceiptProblem = null);
internal sealed record GogArchiveIntegrityProgress(int CheckedFiles, int TotalFiles, long BytesRead);
internal sealed record GogArchiveIntegrityResult(GogArchiveIntegrityStatus Status,
    IReadOnlyList<GogArchiveIntegrityFile> Files, GogArchiveIntegrityProgress Progress, GogArchiveRebindingPlan? Rebinding = null)
{
    internal GogArchiveCheckBinding? CheckBinding { get; init; }
    internal IReadOnlyList<GogArchiveContentObservation> Observations { get; init; } = [];
}

internal sealed partial class GogArchiveManifestStore
{
    internal Task<GogArchiveIntegrityResult> CheckIntegrityAsync(DownloadSettings selection, IReadOnlySet<string> productIds,
        IProgress<GogArchiveIntegrityProgress>? progress, CancellationToken ct) =>
        Task.Run(() => CheckIntegrityCoreAsync(selection, productIds, progress, ct));

    internal Task<GogArchiveIntegrityResult> CheckGenerationIntegrityAsync(DownloadSettings selection, GogArchivePackageReceipt expected,
        IProgress<GogArchiveIntegrityProgress>? progress, CancellationToken ct) =>
        Task.Run(() => CheckIntegrityCoreAsync(selection, new HashSet<string>(StringComparer.Ordinal) { expected.Assignment.ProductId },
            progress, ct, expected));

    private async Task<GogArchiveIntegrityResult> CheckIntegrityCoreAsync(DownloadSettings selection,
        IReadOnlySet<string> productIds, IProgress<GogArchiveIntegrityProgress>? progress, CancellationToken ct,
        GogArchivePackageReceipt? expected = null)
    {
        var findings = new List<GogArchiveIntegrityFile>();
        long bytes = 0;
        var completed = 0;
        var total = 0;
        var reading = false;
        GogArchiveCheckBinding? binding = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var archive = Open(selection);
            GogArchiveOverview overview;
            using (var lease = archive.TryExistingLease(exclusive: false, out var exists))
            {
                if (lease == null && exists)
                    return Result(GogArchiveIntegrityStatus.Busy);
                overview = ReadOverview(archive, ct, checkMissingReceipts: false, integrityProducts: productIds);
            }
            if (overview.Manifest.Status != GogArchiveManifestStatus.Ready)
                return Result(GogArchiveIntegrityStatus.Unavailable);
            binding = overview.CheckBinding;

            reading = true;
            var assignments = overview.Manifest.Assignments.Where(assignment =>
                productIds.Count == 0 || productIds.Contains(assignment.ProductId)).ToArray();
            var receipts = overview.Receipts;
            var issues = overview.Issues.Where(issue => issue.Problem != GogArchiveReceiptProblem.MissingDirectory);
            if (expected != null)
            {
                var selected = receipts.FirstOrDefault(receipt => receipt.GenerationId == expected.GenerationId);
                if (selected == null || selected.ArchiveId != expected.ArchiveId || selected.VerifiedUtc != expected.VerifiedUtc ||
                    selected.SourceIdentity != expected.SourceIdentity || !selected.Files.SequenceEqual(expected.Files) ||
                    !assignments.Any(assignment => SameBinding(assignment, selected.Assignment) &&
                        IncludesInstaller(overview.Manifest.Assignments, assignment, selected.SourceDirectory,
                            selected.Files.Select(file => file.RelativePath))))
                    return Result(GogArchiveIntegrityStatus.Changed);
                receipts = [selected];
                var receiptPath = FromDirectory(selected.Assignment.RelativePath, selected.FileName);
                issues = issues.Where(issue => FileSystemPathIdentity.Equals(issue.RelativePath, receiptPath));
            }
            var recorded = receipts.Select(receipt => receipt.Assignment.ProductId).ToHashSet(StringComparer.Ordinal);
            foreach (var assignment in assignments.Where(assignment => !recorded.Contains(assignment.ProductId)))
            {
                var kind = overview.Directories[assignment.RelativePath].Stamp == null
                    ? GogArchiveIntegrityFinding.Missing : GogArchiveIntegrityFinding.Unrecorded;
                findings.Add(new(assignment.ProductTitle ?? assignment.ProductId, assignment.RelativePath, kind));
            }
            foreach (var issue in issues)
                findings.Add(new(issue.ProductId ?? string.Empty, issue.RelativePath, GogArchiveIntegrityFinding.ReceiptIssue,
                    ReceiptProblem: issue.Problem));

            // Historical receipts can refer to the same physical file. Resolve and read each name once,
            // then compare that observation with every generation that documents it.
            var files = receipts.SelectMany(receipt =>
            {
                var removed = receipt.RemovedPartIndices.ToHashSet();
                return receipt.Files.Select((part, index) => (Receipt: receipt, Part: part, Removed: removed.Contains(index)));
            }).GroupBy(item => (item.Receipt.SourceDirectory, item.Part.RelativePath)).ToArray();
            total = files.Length;
            progress?.Report(new(completed, total, bytes));
            var buffer = new byte[128 * 1024];
            var timer = Stopwatch.StartNew();
            var verified = new Dictionary<(string Directory, string Name), GogArchiveVerifiedPart>();
            var observed = new List<(string Generation, LinuxFileSystemHelper.EntryIdentity? Directory, GogArchiveCheckPart Part)>();

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                archive.Verify();
                var (source, name) = file.Key;
                string? sha256 = null;
                LinuxFileSystemHelper.FileStamp? stamp = null;
                LinuxFileSystemHelper.EntryIdentity? directoryIdentity = null;
                GogArchiveIntegrityFinding? failure = null;
                try
                {
                    using var directory = archive.OpenDirectory(source);
                    directoryIdentity = directory?.Identity;
                    stamp = directory?.ObserveFile(name);
                    if (directory != null && stamp is { } before &&
                        file.Any(item => !item.Removed && item.Part.Size == before.Size))
                    {
                        using var stream = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, before.Identity, out _);
                        if (directory.ObserveOpenedFile(stream) != before)
                            failure = GogArchiveIntegrityFinding.Changed;
                        else
                        {
                            sha256 = (await ReadFileDigestsAsync(stream, before.Size, buffer, count =>
                            {
                                bytes += count;
                                ReportIfDue();
                            }, ct, includeMd5: false).ConfigureAwait(false))?.Sha256;
                            if (directory.ObserveOpenedFile(stream) != before)
                                failure = GogArchiveIntegrityFinding.Changed;
                            else if (sha256 == null)
                                failure = GogArchiveIntegrityFinding.Unreadable;
                        }
                    }
                    if (directory?.ObserveFile(name) != stamp || archive.FindDirectory(source) != directoryIdentity)
                        failure = GogArchiveIntegrityFinding.Changed;
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    failure = GogArchiveIntegrityFinding.Unreadable;
                }
                // A missing or changed medium invalidates the run, including failed per-file observations.
                archive.Verify();
                if (failure == null && sha256 != null && stamp is { } checkedFile && directoryIdentity is { } checkedDirectory)
                    verified.Add(file.Key, new(checkedDirectory, checkedFile));

                foreach (var (receipt, part, removed) in file)
                {
                    var finding = failure ?? ClassifyIntegrityFile(part, receipt.SourceIdentity, directoryIdentity, stamp, sha256, removed);
                    observed.Add((receipt.GenerationId, directoryIdentity, new(part.RelativePath, stamp, finding)));
                    findings.Add(new(receipt.Assignment.ProductTitle ?? receipt.Assignment.ProductId, FromDirectory(source, name), finding,
                        receipt.GenerationId, receipt.VersionLabel));
                }
                completed++;
                ReportIfDue();
            }

            using var finalLease = archive.TryExistingLease(exclusive: false, out var leaseExists);
            if (finalLease == null && leaseExists || !MatchesOverview(archive, overview, ct))
                return Result(GogArchiveIntegrityStatus.Changed);
            var incomplete = assignments.Length == 0 || productIds.Count > 0 && assignments.Length != productIds.Count ||
                recorded.Count != assignments.Length ||
                findings.Any(file => file.Finding is GogArchiveIntegrityFinding.ReceiptIssue or GogArchiveIntegrityFinding.Unreadable);
            var result = Result(incomplete ? GogArchiveIntegrityStatus.Incomplete : GogArchiveIntegrityStatus.Complete);
            var byGeneration = observed.ToLookup(entry => entry.Generation, StringComparer.Ordinal);
            var checkedAt = DateTimeOffset.UtcNow;
            result = result with { Observations = receipts.Select(receipt =>
            {
                var parts = byGeneration[receipt.GenerationId].ToArray();
                var identities = parts.Select(entry => entry.Directory).Distinct().Take(2).ToArray();
                var directory = identities.Length == 1 ? identities[0] : null;
                var successful = directory != null && parts.Length == receipt.Files.Length &&
                    parts.All(entry => entry.Part.Finding == GogArchiveIntegrityFinding.Match);
                var status = directory == null || parts.Length != receipt.Files.Length ||
                    parts.Any(entry => entry.Part.Finding == GogArchiveIntegrityFinding.Unreadable)
                    ? GogArchiveIntegrityStatus.Incomplete : GogArchiveIntegrityStatus.Complete;
                return new GogArchiveContentObservation(receipt.Assignment.ProductId, receipt.GenerationId,
                    CheckReceiptKey(receipt), directory, checkedAt, successful ? checkedAt : null,
                    parts.Select(entry => entry.Part).ToArray(), status);
            }).ToArray() };
            return findings.Any(file => file.Finding == GogArchiveIntegrityFinding.IdentityChanged)
                ? result with { Rebinding = PlanRebinding(archive, selection, overview, receipts, findings, verified, ct) }
                : result;

            void ReportIfDue()
            {
                if (timer.ElapsedMilliseconds < 150)
                    return;
                archive.Verify();
                progress?.Report(new(completed, total, bytes));
                timer.Restart();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Result(GogArchiveIntegrityStatus.Cancelled);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return Result(reading ? GogArchiveIntegrityStatus.Changed : GogArchiveIntegrityStatus.Unavailable);
        }

        GogArchiveIntegrityResult Result(GogArchiveIntegrityStatus status)
        {
            var result = new GogArchiveIntegrityResult(status, findings, new(completed, total, bytes)) { CheckBinding = binding };
            if (binding != null && expected != null)
                result = result with
                {
                    Observations = [new(expected.Assignment.ProductId, expected.GenerationId, CheckReceiptKey(expected), null,
                        DateTimeOffset.UtcNow, null, [], status)]
                };
            return result;
        }
    }

    private static GogArchiveIntegrityFinding ClassifyIntegrityFile(GogArchiveReceiptPart part,
        LinuxFileSystemHelper.EntryIdentity? recordedDirectory, LinuxFileSystemHelper.EntryIdentity? directory,
        LinuxFileSystemHelper.FileStamp? stamp, string? sha256, bool removed)
    {
        if (stamp is not { } current)
            return removed ? GogArchiveIntegrityFinding.Removed : GogArchiveIntegrityFinding.Missing;
        if (removed)
            return GogArchiveIntegrityFinding.Changed;
        if (current.Size != part.Size || !string.Equals(sha256, part.Sha256, StringComparison.OrdinalIgnoreCase))
            return GogArchiveIntegrityFinding.Damaged;
        if (!GogArchiveRecordedFileStamp.SameLocalIdentity(part.FileIdentity.Identity, current.Identity) ||
            recordedDirectory is { } expected &&
                (directory is not { } actual || !GogArchiveRecordedFileStamp.SameLocalIdentity(expected, actual)))
            return GogArchiveIntegrityFinding.IdentityChanged;
        return part.RecordedFileIdentity.MatchesLocalObservation(current)
            ? GogArchiveIntegrityFinding.Match : GogArchiveIntegrityFinding.Changed;
    }
}
