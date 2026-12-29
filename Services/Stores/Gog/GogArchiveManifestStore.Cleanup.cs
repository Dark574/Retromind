using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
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
    internal async Task<GogArchiveCleanupPreview> PreviewCleanupAsync(DownloadSettings selection, CancellationToken ct = default,
        bool checkMissingReceipts = true)
    {
        var clock = Stopwatch.StartNew();
        var overview = await LoadOverviewAsync(selection, ct, checkMissingReceipts).ConfigureAwait(false);
        return BuildCleanupPreview(selection, overview, clock, ct, ReadCleanupSuppressions(selection, overview));
    }

    internal async Task<GogArchiveCleanupPreview> PreviewReviewedCleanupAsync(DownloadSettings selection, CancellationToken ct,
        GogArchiveOverview? observed = null, bool checkMissingReceipts = true)
    {
        var preview = observed != null && IsCurrentOverview(selection, observed, ct)
            ? BuildCleanupPreview(selection, observed, Stopwatch.StartNew(), ct, ReadCleanupSuppressions(selection, observed))
            : await PreviewCleanupAsync(selection, ct, checkMissingReceipts).ConfigureAwait(false);
        if (preview.Overview.Manifest.Status != GogArchiveManifestStatus.Ready) return preview;
        using var archive = Open(selection);
        if (!MatchesOverview(archive, preview.Overview, ct)) return preview;
        var removed = preview.Overview.Receipts.Where(r => CompletedRemoval(r) &&
            RemovedFilesStillAbsent(archive, r.SourceDirectory, r.Files.Select(f => f.RelativePath)))
            .Select(r => r.GenerationId).ToHashSet(StringComparer.Ordinal);
        var canRebind = selection.GogCleanupFileSystem != null && selection.GogCleanupFileSystem == archive.Directory.ReadExtFileSystemBinding();
        return preview with { Rows = ObserveCurrentCleanupRows(archive, preview.Rows, canRebind), RemovedGenerations = removed,
            InstallerPresence = ReadInstallerPresence(archive, preview.Overview, removed, canRebind, ct) };
    }

    internal async Task<GogArchiveCleanupPreview> RefreshReviewedCleanupAsync(DownloadSettings selection, CancellationToken ct)
    {
        var preview = await PreviewReviewedCleanupAsync(selection, ct).ConfigureAwait(false);
        if (preview.Overview.Manifest.Status == GogArchiveManifestStatus.Ready &&
            await Task.Run(() => RecordInterruptedCleanup(selection, preview.Overview, ct), ct).ConfigureAwait(false))
            return await PreviewReviewedCleanupAsync(selection, ct).ConfigureAwait(false);
        return preview;
    }

    private static IReadOnlyList<GogArchiveCleanupRow> ObserveCurrentCleanupRows(Archive archive,
        IReadOnlyList<GogArchiveCleanupRow> rows, bool canRebind) => rows.Select(row => row.Previous.Cleanup == null ? row : row with
        {
            Presence = ObserveCleanupParts(archive, row.Previous.SourceDirectory,
                row.Previous.Files.Select(part => (part.RelativePath, (LinuxFileSystemHelper.FileStamp?)part.FileIdentity)), canRebind,
                row.Previous.Files.Where(part => !part.RecordedFileIdentity.HasMode).Select(part => part.RelativePath).ToHashSet(StringComparer.Ordinal),
                row.Previous.Cleanup.Workspace)
        }).ToArray();

    // Presentation observations never grant removal authority. A successful
    // provider rollback after publication can invalidate a pending retirement.
    private IReadOnlySet<string> ReadRollbackGenerations(DownloadSettings settings, GogArchiveOverview overview)
    {
        if (checks == null || settings.ConfirmedGogCleanupConsent is not { } consent || overview.CheckBinding == null)
            return new HashSet<string>();
        var candidates = overview.Receipts.Where(receipt => receipt.Replacement?.Consent == consent &&
            receipt.Pending == null && !receipt.HasRemoval).ToArray();
        if (candidates.Length == 0) return new HashSet<string>();
        var previous = overview.Receipts.ToLookup(receipt => receipt.GenerationId, StringComparer.Ordinal);
        var target = GogArchiveTarget.Capture(settings);
        var observations = checks.ReadOffers(target,
            candidates.Select(receipt => receipt.Assignment.ProductId).ToHashSet(StringComparer.Ordinal))
            .ToLookup(observation => observation.ProductId, StringComparer.Ordinal);
        return candidates.Where(replacement => previous[replacement.Replacement!.Previous.GenerationId].Take(2).ToArray() is [var predecessor] &&
            (checks.CleanupOfferProtection(target, overview.CheckBinding, predecessor, replacement) ??
                observations[predecessor.Assignment.ProductId].Any(observation => Contradicts(observation, predecessor, replacement, overview.CheckBinding))))
            .Select(replacement => replacement.Replacement!.Previous.GenerationId).ToHashSet(StringComparer.Ordinal);
    }

    private bool CurrentRollback(DownloadSettings settings, GogArchiveCheckBinding? binding,
        GogArchivePackageReceipt predecessor, GogArchivePackageReceipt replacement)
    {
        if (checks == null || binding == null) return false;
        var target = GogArchiveTarget.Capture(settings);
        return checks.CleanupOfferProtection(target, binding, predecessor, replacement) ??
            checks.ReadOffers(target, new HashSet<string>(StringComparer.Ordinal) { predecessor.Assignment.ProductId })
                .Any(observation => Contradicts(observation, predecessor, replacement, binding));
    }

    private static bool Contradicts(GogArchiveOfferObservation observation, GogArchivePackageReceipt predecessor,
        GogArchivePackageReceipt replacement, GogArchiveCheckBinding binding) =>
        binding.Continues(observation.Binding) &&
        observation.ProductId == predecessor.Assignment.ProductId && observation.Platform == predecessor.Platform &&
        observation.Language == predecessor.Language &&
        (observation.SucceededAt >= replacement.VerifiedUtc && GogArchiveOfferBasis.MatchesOffer(predecessor, observation) &&
            !GogArchiveOfferBasis.MatchesOffer(replacement, observation) ||
         observation.SucceededAt == null && observation.AttemptedAt >= replacement.VerifiedUtc &&
            observation.CheckProblem is { IsFailure: true, Endpoint: GogArchiveApiEndpoint.Checksum });

    private GogArchiveCleanupPreview BuildCleanupPreview(DownloadSettings selection, GogArchiveOverview overview,
        Stopwatch clock, CancellationToken ct, CleanupSuppressions? suppressions, IReadOnlySet<string>? rollbacks = null)
    {
        var preview = GogArchiveCleanupPreviewBuilder.Build(selection, overview, suppressions?.Entries,
            rollbacks ?? ReadRollbackGenerations(selection, overview), ct);
        return preview with { Elapsed = clock.Elapsed };
    }

    private static bool HasRelevantCleanupIssue(GogArchiveOverview overview, string source, string replacement) =>
        overview.Issues.Any(issue =>
        {
            var path = issue.Problem == GogArchiveReceiptProblem.MissingDirectory ? issue.RelativePath :
                Path.GetDirectoryName(issue.RelativePath) is { Length: > 0 } parent ? parent : ".";
            return Overlaps(path, source) || Overlaps(path, replacement);
        });

    private static bool Overlaps(string left, string right) => ContainsDirectory(left, right) || ContainsDirectory(right, left);

    private static bool IsInstallerEntry(string name) => GogArchiveStructure.IsInstallerEntry(name);

    private static IReadOnlyList<string> ReadExplicitInstallerFiles(LinuxFileSystemHelper.DirectoryHandle source,
        GogArchiveInstallerReference reference)
    {
        var names = source.EnumerateNames().ToArray();
        if (!names.Contains(reference.FileName, StringComparer.Ordinal))
            return [];
        if (!GogArchiveInstallerParts.IsWindowsEntry(reference.FileName))
            return [reference.FileName];
        var entries = names.Where(GogArchiveInstallerParts.IsWindowsEntry)
            .ToLookup(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase);
        var stem = Path.GetFileNameWithoutExtension(reference.FileName);
        var files = new List<string>();
        foreach (var part in names.Where(name => Path.GetExtension(name).Equals(".bin", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal))
        {
            var exact = Path.GetFileNameWithoutExtension(part);
            var numbered = GogArchiveImportNames.PartStem(part);
            if (!StringComparer.OrdinalIgnoreCase.Equals(stem, exact) && !StringComparer.OrdinalIgnoreCase.Equals(stem, numbered))
                continue;
            var owners = entries[exact].Any() ? entries[exact] : entries[numbered];
            if (owners.Take(2).ToArray() is not [var owner] || owner != reference.FileName || !IsReceiptPart(part))
                return [];
            files.Add(part);
        }
        files.Add(reference.FileName);
        return files;
    }

    private static bool RemovedFilesStillAbsent(Archive archive, string directory, IEnumerable<string> names)
    {
        try
        {
            using var source = archive.OpenDirectory(directory);
            return source == null || names.All(name => source.ReadEntry(name, out _) == null);
        }
        catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException) { return false; }
    }

    private static async Task<bool> VerifyCleanupDigestsAsync(FileStream stream, GogArchiveReceiptPart part, byte[] buffer,
        Action<long> read, CancellationToken ct)
    {
        var digests = await ReadFileDigestsAsync(stream, part.Size, buffer, read, ct, includeMd5: true).ConfigureAwait(false);
        return digests is { } result && result.Sha256.Equals(part.Sha256, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(result.Md5, part.ProviderMd5, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<(string Sha256, string? Md5)?> ReadFileDigestsAsync(FileStream stream, long size, byte[] buffer,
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
}
