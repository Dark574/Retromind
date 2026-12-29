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
using Retromind.Services.ArchiveRemoval;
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
        var consent = overview.Manifest.ArchiveId is { } id ? selection.CleanupConsentFor(id) : null;
        rollbacks ??= ReadRollbackGenerations(selection, overview);
        var edges = overview.Receipts.Where(r => r.Replacement != null).ToLookup(r => r.Replacement!.Previous.GenerationId, StringComparer.Ordinal);
        var variants = overview.Receipts.Where(r => r.Evidence == GogArchiveReceiptEvidence.Provider &&
            !r.HasRemoval && r.Pending == null).ToLookup(r => (r.Assignment.ProductId, r.Platform, r.Language, r.GroupId));
        var references = IndexFiles(overview);
        var ignored = IgnoredPaths(overview);
        var protectedReplacements = CleanupProtectedReplacements(overview.Receipts);
        var rows = new List<GogArchiveCleanupRow>(overview.Receipts.Count);
        foreach (var receipt in overview.Receipts)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = receipt.ActiveParts().Aggregate(0L, (sum, file) => StoreDiskSpaceHelper.SaturatingAdd(sum, file.Size));
            var candidates = edges[receipt.GenerationId].Take(2).ToArray();
            var replacement = candidates.Length == 1 ? candidates[0] : null;
            Guid? importedConsent = null;
            var reason = GogArchiveCleanupReason.None;
            if (receipt.Cleanup?.Steps.Any(s => s.State == GogArchiveCleanupStepState.Uncertain) == true ||
                receipt.RemovalHistory is { UncertainParts.IsDefaultOrEmpty: false }) reason = GogArchiveCleanupReason.UncertainOutcome;
            else if (protectedReplacements.Contains(receipt.GenerationId)) reason = GogArchiveCleanupReason.ReplacementInUse;
            else if (overview.Issues.Count != 0) reason = GogArchiveCleanupReason.ArchiveChanged;
            else if (receipt.Origin == GogArchiveReceiptOrigin.Restored) reason = GogArchiveCleanupReason.RestoredReceipt;
            else if (receipt.Evidence != GogArchiveReceiptEvidence.Provider || string.IsNullOrWhiteSpace(receipt.GroupId)) reason = GogArchiveCleanupReason.InsufficientEvidence;
            else if (candidates.Length == 0)
                reason = UnlinkedCleanupReason(receipt, variants[(receipt.Assignment.ProductId, receipt.Platform, receipt.Language, receipt.GroupId)]);
            else if (replacement == null || replacement.Replacement!.Previous != GogArchivePredecessor.From(receipt) ||
                !replacement.IsReplacementFor(receipt) || !HasOrderedReplacement(replacement, receipt) || replacement.Pending != null || replacement.HasRemoval)
                reason = GogArchiveCleanupReason.InvalidRelationship;
            else if (receipt.Files.Any(f => ignored.Contains((receipt.SourceDirectory, f.RelativePath)))) reason = GogArchiveCleanupReason.IgnoredFiles;
            else if (receipt.Files.Any(f => references.SharedForCleanup(FromDirectory(receipt.SourceDirectory, f.RelativePath), f.FileIdentity.Identity))) reason = GogArchiveCleanupReason.SharedFiles;
            else if (ReplacementConflict(ignored, references, receipt, replacement) is { } conflict) reason = conflict;
            else if (selection.GogRetention == GogInstallerRetention.KeepAll) reason = GogArchiveCleanupReason.RetentionDisabled;
            else if (receipt.Origin == GogArchiveReceiptOrigin.Adopted && selection.GogImportedCleanupConsent == null)
                reason = GogArchiveCleanupReason.ImportCleanupDisabled;
            else if (receipt.Origin == GogArchiveReceiptOrigin.Adopted && receipt.ImportCleanupConsent != selection.ConfirmedGogImportedCleanupConsent)
                reason = GogArchiveCleanupReason.AdoptedConsentRequired;
            else if (consent == null || replacement.CleanupConsent != consent || replacement.Replacement.Operation == null ||
                receipt.Cleanup is { } progress && (progress.JobId != replacement.Replacement.Operation || progress.Consent != consent || progress.Replacement != replacement.GenerationId))
                reason = GogArchiveCleanupReason.NoCurrentConsent;
            else if (rollbacks.Contains(receipt.GenerationId)) reason = GogArchiveCleanupReason.ProviderRollback;
            else if (IsSuppressed(receipt, suppressions)) reason = GogArchiveCleanupReason.OriginalDecisionProtected;
            else if (receipt.Origin != GogArchiveReceiptOrigin.Downloaded)
            {
                if (TryGetImportedCleanup(selection, overview, receipt, replacement, out var granted)) importedConsent = granted;
                else reason = GogArchiveCleanupReason.AdoptedConsentRequired;
            }
            rows.Add(new(receipt, replacement, reason == GogArchiveCleanupReason.None ? GogArchiveCleanupStatus.Pending : reason is GogArchiveCleanupReason.ArchiveChanged or GogArchiveCleanupReason.InvalidRelationship ? GogArchiveCleanupStatus.MetadataProblem : GogArchiveCleanupStatus.Protected,
                reason, bytes, replacement != null) { ImportedConsent = importedConsent });
        }
        var needed = rows.Where(r => r.IsCandidate && !r.Previous.IsFullyRemoved).Select(r => r.Replacement!.GenerationId).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].IsCandidate && needed.Contains(rows[i].Previous.GenerationId))
                rows[i] = rows[i] with { Status = GogArchiveCleanupStatus.Protected, Reason = GogArchiveCleanupReason.ReplacementInUse, CanCheck = false };
        return new(overview, rows, consent, rows.Where(r => r.IsCandidate)
            .Aggregate(0L, (sum, r) => StoreDiskSpaceHelper.SaturatingAdd(sum, r.DocumentedBytes)), clock.Elapsed, references) { Suppressions = suppressions?.Entries.Keys.ToHashSet() };
    }

    // Describe the retained observations without granting cleanup authority.
    // A missing edge must never be reconstructed from a version label.
    private static GogArchiveCleanupReason UnlinkedCleanupReason(GogArchivePackageReceipt receipt,
        IEnumerable<GogArchivePackageReceipt> variant)
    {
        var others = variant.Where(r => r.GenerationId != receipt.GenerationId).Take(2).ToArray();
        if (others.Length == 0) return GogArchiveCleanupReason.NoReplacement;
        if (others is not [var other]) return GogArchiveCleanupReason.UnlinkedReplacement;
        // A compacted/linked predecessor is not a potential replacement.
        if (receipt.Replaces.Contains(GogArchivePredecessor.From(other))) return GogArchiveCleanupReason.NoReplacement;
        return GogArchivePublicationVersionComparer.Compare(other.VersionLabel, receipt.VersionLabel) switch
        {
            > 0 => GogArchiveCleanupReason.UnlinkedReplacement,
            < 0 => GogArchiveCleanupReason.NoReplacement,
            _ => GogArchiveCleanupReason.UnclearVersionOrder
        };
    }

    private static HashSet<(string Directory, string File)> IgnoredPaths(GogArchiveOverview overview) =>
        overview.Manifest.IgnoredImports.SelectMany(item => item.Files.Select(name => (item.Directory, name)))
            .ToHashSet(new CleanupPathComparer());

    private static ArchiveFileReferences IndexFiles(GogArchiveOverview overview)
    {
        var references = new ArchiveFileReferences();
        foreach (var receipt in overview.Receipts)
        {
            var removed = receipt.HasRemoval ? receipt.RemovedPartIndices.ToHashSet() : null;
            for (var i = 0; i < receipt.Files.Length; i++)
            {
                var file = receipt.Files[i];
                references.Add(receipt.GenerationId, FromDirectory(receipt.SourceDirectory, file.RelativePath),
                    file.FileIdentity.Identity, removed?.Contains(i) != true, removed?.Count == receipt.Files.Length);
            }
        }
        return references;
    }

    private static bool IsVerifiedImport(GogArchivePackageReceipt receipt) =>
        receipt.Origin == GogArchiveReceiptOrigin.Adopted && receipt.Evidence == GogArchiveReceiptEvidence.Provider &&
        receipt.SourceIdentity != null && !string.IsNullOrWhiteSpace(receipt.GroupId) &&
        receipt.Files.Count(part => IsInstallerEntry(part.RelativePath)) == 1;

    private static bool CanRemoveImportedPredecessor(GogArchiveOverview overview, GogArchivePackageReceipt previous,
        GogArchivePackageReceipt replacement, GogArchiveAssignment assignment, GogArchiveInstallerReference reference)
    {
        if (!IsVerifiedImport(previous) || !IsManagedPublishedGeneration(replacement) ||
            replacement.Evidence != GogArchiveReceiptEvidence.Provider ||
            !replacement.Replaces.Contains(GogArchivePredecessor.From(previous)) || !replacement.IsReplacementFor(previous) ||
            !SameBinding(assignment, previous.Assignment) || !SameBinding(assignment, replacement.Assignment))
            return false;

        var index = new GogArchiveInstallerBindingIndex(overview.Manifest);
        return index.Includes(assignment, previous.SourceDirectory, previous.Files.Select(part => part.RelativePath)) &&
            index.Includes(assignment, replacement.SourceDirectory, replacement.Files.Select(part => part.RelativePath)) &&
            (assignment.BoundInstallers.Contains(reference) || !overview.Manifest.Assignments.Any(other =>
                other.ProductId != assignment.ProductId && other.HasDirectoryScope &&
                ContainsDirectory(other.RelativePath, previous.SourceDirectory)));
    }

    private static GogArchiveCleanupReason? ReplacementConflict(HashSet<(string Directory, string File)> ignored, ArchiveFileReferences references,
        GogArchivePackageReceipt previous, GogArchivePackageReceipt replacement)
    {
        var shared = false;
        foreach (var receipt in new[] { previous, replacement })
        foreach (var part in receipt.Files)
        {
            if (ignored.Contains((receipt.SourceDirectory, part.RelativePath)))
                return GogArchiveCleanupReason.IgnoredFiles;
            shared |= references.OutsidePair(FromDirectory(receipt.SourceDirectory, part.RelativePath),
                part.FileIdentity.Identity, previous.GenerationId, replacement.GenerationId);
        }
        return shared ? GogArchiveCleanupReason.SharedFiles : null;
    }

    private static bool HasRelevantCleanupIssue(GogArchiveOverview overview, string source, string replacement) =>
        overview.Issues.Any(issue =>
        {
            var path = issue.Problem == GogArchiveReceiptProblem.MissingDirectory ? issue.RelativePath :
                Path.GetDirectoryName(issue.RelativePath) is { Length: > 0 } parent ? parent : ".";
            return Overlaps(path, source) || Overlaps(path, replacement);
        });

    private static bool Overlaps(string left, string right) => ContainsDirectory(left, right) || ContainsDirectory(right, left);

    private static bool IsInstallerEntry(string name) =>
        Path.GetExtension(name)?.ToLowerInvariant() is ".exe" or ".sh" or ".run";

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
