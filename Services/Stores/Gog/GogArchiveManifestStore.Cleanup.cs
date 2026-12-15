using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal async Task<GogArchiveCleanupPreview> PreviewCleanupAsync(DownloadSettings selection, CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        var overview = await LoadOverviewAsync(selection, ct).ConfigureAwait(false);
        return BuildCleanupPreview(selection, overview, clock, ct);
    }

    private static GogArchiveCleanupPreview BuildCleanupPreview(DownloadSettings selection, GogArchiveOverview overview,
        Stopwatch clock, CancellationToken ct)
    {
        var consent = overview.Manifest.ArchiveId is { } id ? selection.CleanupConsentFor(id) : null;
        var edges = overview.Receipts.SelectMany(receipt => receipt.Replaces.Select(link => (link, receipt)))
            .ToLookup(edge => edge.link.GenerationId, StringComparer.Ordinal);
        var sharedPaths = overview.Receipts.SelectMany(receipt => receipt.Files.Select(file => (receipt.SourceDirectory, file.RelativePath)))
            .GroupBy(path => path, new CleanupPathComparer()).Where(group => group.Skip(1).Any())
            .Select(group => group.Key).ToHashSet(new CleanupPathComparer());
        var ignored = overview.Manifest.IgnoredImports.SelectMany(item => item.Files.Select(name => (item.Directory, name)))
            .ToHashSet(new CleanupPathComparer());
        var sharedInodes = overview.Receipts.Where(receipt => !receipt.IsFullyRemoved)
            .SelectMany(receipt => receipt.Files.Select(file => Inode(file.FileIdentity)))
            .GroupBy(inode => inode).Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet();
        var protectedReplacements = CleanupProtectedReplacements(overview.Receipts);
        var rows = new List<GogArchiveCleanupRow>(overview.Receipts.Count);
        foreach (var receipt in overview.Receipts)
        {
            ct.ThrowIfCancellationRequested();
            var handled = receipt.Cleanup?.Steps.Where(step => step.State != GogArchiveCleanupStepState.Pending)
                .Select(step => step.Index).ToHashSet();
            var bytes = receipt.Files.Where((_, index) => handled?.Contains(index) != true)
                .Aggregate(0L, (sum, file) => StoreDiskSpaceHelper.SaturatingAdd(sum, file.Size));
            var previous = receipt;
            var status = GogArchiveCleanupStatus.Protected;
            var reason = GogArchiveCleanupReason.NoReplacement;
            var canCheck = false;
            var visited = new HashSet<string>(StringComparer.Ordinal) { receipt.GenerationId };
            var currentConsent = consent != null;
            var awaitingInstallation = false;
            while (edges[previous.GenerationId].Any())
            {
                ct.ThrowIfCancellationRequested();
                var candidates = edges[previous.GenerationId].Take(2).ToArray();
                if (candidates.Length != 1 || candidates[0].link != GogArchivePredecessor.From(previous) ||
                    !candidates[0].receipt.IsReplacementFor(previous) ||
                    !visited.Add(candidates[0].receipt.GenerationId))
                {
                    status = GogArchiveCleanupStatus.MetadataProblem;
                    reason = GogArchiveCleanupReason.InvalidRelationship;
                    break;
                }
                previous = candidates[0].receipt;
                currentConsent &= previous.CleanupConsent == consent && previous.OriginalPublication?.OriginalsOnly != true;
                awaitingInstallation |= previous.InstallCleanup is { Completed: false };
            }

            var replacement = ReferenceEquals(previous, receipt) ? null : previous;
            if (receipt.Cleanup?.Steps.Any(step => step.State == GogArchiveCleanupStepState.Uncertain) == true ||
                receipt.RemovalHistory is { UncertainParts.IsDefaultOrEmpty: false })
            {
                status = GogArchiveCleanupStatus.Protected;
                reason = GogArchiveCleanupReason.UncertainOutcome;
            }
            else if (protectedReplacements.Contains(receipt.GenerationId))
            {
                status = GogArchiveCleanupStatus.Protected;
                reason = GogArchiveCleanupReason.ReplacementInUse;
            }
            else if (overview.Issues.Count != 0)
            {
                status = GogArchiveCleanupStatus.MetadataProblem;
                reason = GogArchiveCleanupReason.ArchiveChanged;
            }
            else if (receipt.Origin == GogArchiveReceiptOrigin.Restored)
                reason = GogArchiveCleanupReason.RestoredReceipt;
            else if (receipt.Evidence != GogArchiveReceiptEvidence.Provider || string.IsNullOrWhiteSpace(receipt.GroupId))
                reason = GogArchiveCleanupReason.InsufficientEvidence;
            else if (replacement != null && status != GogArchiveCleanupStatus.MetadataProblem)
            {
                if (receipt.Files.Any(file => ignored.Contains((receipt.SourceDirectory, file.RelativePath))))
                    reason = GogArchiveCleanupReason.IgnoredFiles;
                else if (receipt.Files.Any(file => sharedPaths.Contains((receipt.SourceDirectory, file.RelativePath)) ||
                    sharedInodes.Contains(Inode(file.FileIdentity))))
                    reason = GogArchiveCleanupReason.SharedFiles;
                else
                {
                    reason = selection.GogRetention == GogInstallerRetention.KeepAll ? GogArchiveCleanupReason.RetentionDisabled :
                        !currentConsent ? GogArchiveCleanupReason.NoCurrentConsent :
                        awaitingInstallation ? GogArchiveCleanupReason.AwaitingInstallation :
                        receipt.Origin != GogArchiveReceiptOrigin.Downloaded &&
                        !(receipt.Cleanup is { OriginalApproved: true } approved && approved.Consent == consent &&
                            approved.Replacement == replacement.GenerationId) ? GogArchiveCleanupReason.AdoptedConsentRequired :
                        GogArchiveCleanupReason.None;
                    canCheck = reason != GogArchiveCleanupReason.AwaitingInstallation;
                    if (reason == GogArchiveCleanupReason.None)
                        status = GogArchiveCleanupStatus.Pending;
                }
            }
            rows.Add(new(receipt, replacement, status, reason, bytes, canCheck));
        }

        return new(overview, rows, consent, rows.Where(row => row.IsCandidate)
            .Aggregate(0L, (sum, row) => StoreDiskSpaceHelper.SaturatingAdd(sum, row.DocumentedBytes)), clock.Elapsed);

        static (ulong Inode, uint Major, uint Minor) Inode(LinuxFileSystemHelper.FileStamp stamp) =>
            (stamp.Identity.Inode, stamp.Identity.DeviceMajor, stamp.Identity.DeviceMinor);
    }

    internal Task<GogArchiveCleanupRow> CheckCleanupAsync(DownloadSettings selection, GogArchiveCleanupPreview preview,
        GogArchiveCleanupRow row, IProgress<long>? progress = null, CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            var bytes = 0L;
            var lastProgress = Stopwatch.GetTimestamp();
            GogArchiveCleanupRow Result(GogArchiveCleanupStatus status, GogArchiveCleanupReason? reason = null) =>
                row with { Status = status, Reason = reason ?? row.Reason, CheckedBytes = bytes };
            if (!preview.Rows.Contains(row) || !row.CanCheck || row.Replacement is not { } replacement)
                return row;

            try
            {
                using var archive = Open(selection);
                var canRebind = selection.GogCleanupFileSystem != null &&
                    selection.GogCleanupFileSystem == archive.Directory.ReadExtFileSystemBinding();
                if (selection.GogCleanupFileSystem != null && !canRebind)
                    return Result(GogArchiveCleanupStatus.VolumeUnavailable);
                using var lease = archive.TryExistingLease(exclusive: true, out var exists);
                if (lease == null)
                    return exists ? Result(GogArchiveCleanupStatus.InUse) :
                        Result(GogArchiveCleanupStatus.MetadataProblem, GogArchiveCleanupReason.LeaseMissing);
                if (selection.CleanupConsentFor(archive.Id) != preview.Consent ||
                    !IsSameArchive(archive, preview.Overview.Manifest) ||
                    archive.Directory.ObserveFile(GogArchiveManifest.FileName) != preview.Overview.ManifestStamp)
                    return Result(GogArchiveCleanupStatus.MetadataProblem, GogArchiveCleanupReason.ArchiveChanged);

                using var source = OpenSource(row.Previous);
                using var target = OpenSource(replacement);
                if (source == null || row.Previous.SourceIdentity is { } oldIdentity && !SameCleanupEntry(oldIdentity, source.Identity, canRebind) ||
                    !MatchFiles(source, row.Previous, canRebind))
                    return Result(GogArchiveCleanupStatus.FileChanged);
                if (target == null || replacement.SourceIdentity is { } newIdentity && !SameCleanupEntry(newIdentity, target.Identity, canRebind) ||
                    !MatchFiles(target, replacement, canRebind))
                    return Result(GogArchiveCleanupStatus.MissingReplacement);
                if (!MatchesOverview(archive, preview.Overview, ct))
                    return Result(GogArchiveCleanupStatus.MetadataProblem, GogArchiveCleanupReason.ArchiveChanged);

                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                try
                {
                    if (!await VerifyAsync(source, row.Previous, buffer).ConfigureAwait(false))
                        return Result(GogArchiveCleanupStatus.FileChanged);
                    if (!await VerifyAsync(target, replacement, buffer).ConfigureAwait(false))
                        return Result(GogArchiveCleanupStatus.MissingReplacement);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }

                archive.VerifyLease();
                if (archive.FindDirectory(row.Previous.SourceDirectory) != source.Identity || !MatchFiles(source, row.Previous, canRebind))
                    return Result(GogArchiveCleanupStatus.FileChanged);
                if (archive.FindDirectory(replacement.SourceDirectory) != target.Identity || !MatchFiles(target, replacement, canRebind))
                    return Result(GogArchiveCleanupStatus.MissingReplacement);
                return MatchesOverview(archive, preview.Overview, ct) ? Result(GogArchiveCleanupStatus.Passed) :
                    Result(GogArchiveCleanupStatus.MetadataProblem, GogArchiveCleanupReason.ArchiveChanged);

                LinuxFileSystemHelper.DirectoryHandle? OpenSource(GogArchivePackageReceipt receipt)
                {
                    try { return archive.OpenDirectory(receipt.SourceDirectory); }
                    catch (IOException) { archive.VerifyLease(); return null; }
                }

                async Task<bool> VerifyAsync(LinuxFileSystemHelper.DirectoryHandle directory,
                    GogArchivePackageReceipt receipt, byte[] buffer)
                {
                    foreach (var part in receipt.Files)
                    {
                        ct.ThrowIfCancellationRequested();
                        archive.VerifyLease();
                        if (archive.FindDirectory(receipt.SourceDirectory) != directory.Identity)
                            return false;
                        try
                        {
                            if (directory.ObserveFile(part.RelativePath) is not { } observed ||
                                !SameCleanupStamp(part.FileIdentity, observed, canRebind))
                                return false;
                            using var stream = directory.OpenRegularFile(part.RelativePath, FileMode.Open, FileAccess.Read,
                                observed.Identity, out _);
                            if (directory.ObserveOpenedFile(stream) != observed)
                                return false;
                            if (!await VerifyCleanupDigestsAsync(stream, part, buffer, count =>
                            {
                                bytes = StoreDiskSpaceHelper.SaturatingAdd(bytes, count);
                                if (Stopwatch.GetElapsedTime(lastProgress).TotalMilliseconds >= 125)
                                {
                                    progress?.Report(bytes);
                                    lastProgress = Stopwatch.GetTimestamp();
                                }
                            }, ct).ConfigureAwait(false))
                                return false;
                            checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupFileChecked,
                                FromDirectory(receipt.SourceDirectory, part.RelativePath));
                            archive.VerifyLease();
                            if (directory.ObserveOpenedFile(stream) != observed ||
                                directory.ObserveFile(part.RelativePath) != observed)
                                return false;
                        }
                        catch (IOException ex) when (ex is not GogArchiveVolumeException)
                        {
                            archive.VerifyLease();
                            return false;
                        }
                    }
                    return true;
                }
            }
            catch (GogArchiveVolumeException) { return Result(GogArchiveCleanupStatus.VolumeUnavailable); }
            catch (Exception ex) when (IsFileError(ex))
            {
                return Result(GogArchiveCleanupStatus.MetadataProblem, GogArchiveCleanupReason.ArchiveChanged);
            }
        }, ct);

    private static bool MatchFiles(LinuxFileSystemHelper.DirectoryHandle directory, GogArchivePackageReceipt receipt, bool canRebind)
    {
        try { return receipt.Files.All(file => directory.ObserveFile(file.RelativePath) is { } stamp &&
            SameCleanupStamp(file.FileIdentity, stamp, canRebind)); }
        catch (IOException) { return false; }
    }

    private static async Task<bool> VerifyCleanupDigestsAsync(FileStream stream, GogArchiveReceiptPart part, byte[] buffer,
        Action<long> read, CancellationToken ct)
    {
        var digests = await ReadFileDigestsAsync(stream, part.Size, buffer, read, ct, includeMd5: true).ConfigureAwait(false);
        return digests is { } result && result.Sha256.Equals(part.Sha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(result.Md5, part.ProviderMd5, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(string Sha256, string? Md5)?> ReadFileDigestsAsync(FileStream stream, long size, byte[] buffer,
        Action<long> read, CancellationToken ct, bool includeMd5)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = includeMd5 ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
        var remaining = size;
        while (remaining > 0)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct)
                .ConfigureAwait(false);
            if (count == 0)
                return null;
            sha256.AppendData(buffer, 0, count);
            md5?.AppendData(buffer, 0, count);
            remaining -= count;
            read(count);
        }
        return (Convert.ToHexString(sha256.GetHashAndReset()), md5 == null ? null : Convert.ToHexString(md5.GetHashAndReset()));
    }

    internal static FileStream? HoldArchiveInstallerUse(GogArchiveVolume? volume)
    {
        if (volume?.ArchiveId == null)
            return null;
        using var archive = Open(volume);
        var lease = archive.TryExistingLease(exclusive: false, out var exists);
        return lease == null && exists ? throw new GogArchivePublicationDeferred(DownloadReason.ArchiveBusy) : lease;
    }

    private sealed class CleanupPathComparer : IEqualityComparer<(string Directory, string File)>
    {
        public bool Equals((string Directory, string File) left, (string Directory, string File) right) =>
            StringComparer.OrdinalIgnoreCase.Equals(left.Directory, right.Directory) &&
            StringComparer.OrdinalIgnoreCase.Equals(left.File, right.File);

        public int GetHashCode((string Directory, string File) path) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(path.Directory),
                StringComparer.OrdinalIgnoreCase.GetHashCode(path.File));
    }
}
