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
        return BuildCleanupPreview(selection, overview, clock, ct, ReadImportedCleanupDecisions(selection, overview));
    }

    private static GogArchiveCleanupPreview BuildCleanupPreview(DownloadSettings selection, GogArchiveOverview overview,
        Stopwatch clock, CancellationToken ct, ImportedCleanupDecisions? importedDecisions = null)
    {
        var consent = overview.Manifest.ArchiveId is { } id ? selection.CleanupConsentFor(id) : null;
        var edges = overview.Receipts.SelectMany(receipt => receipt.Replaces.Select(link => (link, receipt)))
            .ToLookup(edge => edge.link.GenerationId, StringComparer.Ordinal);
        var references = IndexFiles(overview);
        var ignored = IgnoredPaths(overview);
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
            Guid? importedConsent = null;
            HashSet<string>? visited = null;
            var currentConsent = consent != null;
            while (edges[previous.GenerationId].Any())
            {
                visited ??= new(StringComparer.Ordinal) { receipt.GenerationId };
                ct.ThrowIfCancellationRequested();
                var candidates = edges[previous.GenerationId].Take(2).ToArray();
                if (candidates.Length != 1 || candidates[0].link != GogArchivePredecessor.From(previous) ||
                    !candidates[0].receipt.IsReplacementFor(previous) ||
                    previous.Cleanup is not { ReviewedOriginal: true } &&
                    !(previous.Cleanup is { } legacy && legacy.JobId == legacy.Consent) &&
                    KnownNonNewerVersion(candidates[0].receipt, previous) ||
                    !visited.Add(candidates[0].receipt.GenerationId))
                {
                    status = GogArchiveCleanupStatus.MetadataProblem;
                    reason = GogArchiveCleanupReason.InvalidRelationship;
                    break;
                }
                if (candidates[0].receipt.UsesPublicationCleanup && !ReferenceEquals(previous, receipt))
                    break;
                previous = candidates[0].receipt;
                currentConsent &= previous.EffectiveCleanupConsent == consent && previous.OriginalPublication?.OriginalsOnly != true;
                // Legacy administrative evidence is not a reason to start a new
                // removal. An existing journal can still use its historical grant.
                currentConsent &= previous.UsesPublicationCleanup ? previous.DownloadCompletion != null :
                    receipt.Cleanup?.HasRemoval == true;
                if (previous.UsesPublicationCleanup)
                {
                    currentConsent &= previous.DownloadCompletion?.Predecessors.Contains(receipt.GenerationId) == true;
                    break;
                }
            }

            var replacement = ReferenceEquals(previous, receipt) ? null : previous;
            if (replacement is { UsesPublicationCleanup: false })
                currentConsent &= receipt.Cleanup is { HasRemoval: true } journal && journal.Replacement == replacement.GenerationId;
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
                else if (receipt.Files.Any(file => references.SharedForCleanup(
                    FromDirectory(receipt.SourceDirectory, file.RelativePath), file.FileIdentity.Identity)))
                    reason = GogArchiveCleanupReason.SharedFiles;
                else
                {
                    if (TryGetImportedCleanup(selection, overview, receipt, replacement, references, importedDecisions, out var granted))
                        importedConsent = granted;
                    reason = selection.GogRetention == GogInstallerRetention.KeepAll ? GogArchiveCleanupReason.RetentionDisabled :
                        !currentConsent ? GogArchiveCleanupReason.NoCurrentConsent :
                        receipt.Origin != GogArchiveReceiptOrigin.Downloaded && importedConsent == null &&
                        !(receipt.Cleanup is { OriginalApproved: true } approved && approved.Consent == consent &&
                            approved.Replacement == replacement.GenerationId) ? GogArchiveCleanupReason.AdoptedConsentRequired :
                        GogArchiveCleanupReason.None;
                    canCheck = true;
                    if (reason == GogArchiveCleanupReason.None)
                        status = GogArchiveCleanupStatus.Pending;
                }
            }
            var row = new GogArchiveCleanupRow(receipt, replacement, status, reason, bytes, canCheck)
                { ImportedConsent = importedConsent };
            if (canCheck && (receipt.Cleanup?.Workspace == null || receipt.Cleanup.JobId == receipt.Cleanup.Consent) &&
                !receipt.IsFullyRemoved && edges[receipt.GenerationId].FirstOrDefault().receipt is { } direct)
            {
                var reviewedOriginal = IsReviewedOriginalPair(receipt, direct);
                if ((reviewedOriginal || IsReviewedManagedPair(receipt, direct)) &&
                    !IsReviewedPairJournalProtected(receipt, direct, reviewedOriginal))
                    row = row with { RemovalReplacement = direct };
            }
            rows.Add(row);
        }

        // A direct successor remains the evidence for its own pending predecessor
        // until that removal settles. This also covers a source reservation failure
        // before any removal journal had to be opened.
        var needed = rows.Where(row => row.IsCandidate && !row.Previous.IsFullyRemoved &&
            row.Replacement != null).Select(row => row.Replacement!.GenerationId).ToHashSet(StringComparer.Ordinal);
        for (var index = 0; index < rows.Count; index++)
            if (rows[index].IsCandidate && rows[index].Replacement?.UsesPublicationCleanup == true && needed.Contains(rows[index].Previous.GenerationId))
                rows[index] = rows[index] with { Status = GogArchiveCleanupStatus.Protected, Reason = GogArchiveCleanupReason.ReplacementInUse, CanCheck = false };

        return new(overview, rows, consent, rows.Where(row => row.IsCandidate)
            .Aggregate(0L, (sum, row) => StoreDiskSpaceHelper.SaturatingAdd(sum, row.DocumentedBytes)), clock.Elapsed, references);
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

    internal Task<GogArchiveCleanupRow> CheckCleanupAsync(DownloadSettings selection, GogArchiveCleanupPreview preview,
        GogArchiveCleanupRow row, IProgress<long>? progress = null, CancellationToken ct = default) =>
        ReviewCleanupAsync(selection, preview, row, progress, prepareRemoval: false, ct);

    internal Task<GogArchiveCleanupRow> PrepareCleanupAsync(DownloadSettings selection, GogArchiveCleanupPreview preview,
        GogArchiveCleanupRow row, CancellationToken ct, GogArchiveManualCleanupRow? legacy = null) =>
        ReviewCleanupAsync(selection, preview, row, progress: null, prepareRemoval: true, ct, legacy);

    private Task<GogArchiveCleanupRow> ReviewCleanupAsync(DownloadSettings selection, GogArchiveCleanupPreview preview,
        GogArchiveCleanupRow row, IProgress<long>? progress, bool prepareRemoval, CancellationToken ct,
        GogArchiveManualCleanupRow? legacy = null) =>
        Task.Run(async () =>
        {
            var bytes = 0L;
            var lastProgress = Stopwatch.GetTimestamp();
            GogArchiveCleanupRow Result(GogArchiveCleanupStatus status, GogArchiveCleanupReason? reason = null,
                GogArchiveCleanupCheckIssue issue = GogArchiveCleanupCheckIssue.None, string? path = null) =>
                row with { Status = status, Reason = reason ?? row.Reason, CheckedBytes = bytes, CheckIssue = issue, CheckPath = path };
            if (!preview.Rows.Contains(row) || !row.CanCheck)
                return row;

            var previous = row.Previous;
            var oldRoute = prepareRemoval && row.RemovalReplacement == null &&
                legacy is { Previous: not null, OriginalRevision: null } &&
                legacy.Previous == previous && preview.ManualRows.Contains(legacy);
            if ((prepareRemoval ? row.RemovalReplacement ?? (oldRoute ? legacy!.Replacement : null) : row.Replacement)
                is not { } replacement)
                return row;
            var missingModes = previous.Files.Concat(replacement.Files).Any(part => !part.RecordedFileIdentity.HasMode);
            var reviewedOriginal = !oldRoute && (IsReviewedOriginalPair(previous, replacement) ||
                row.ProposedReplacementLink && previous.Origin == GogArchiveReceiptOrigin.Adopted);
            var reviewedPair = !oldRoute && (IsReviewedManagedPair(previous, replacement) || reviewedOriginal);
            LinuxFileSystemHelper.MountChangeWatch? mountWatch = null;

            try
            {
                using var archive = Open(selection);
                var fileSystem = archive.Directory.ReadExtFileSystemBinding();
                var canRebind = !reviewedPair && !oldRoute &&
                    selection.GogCleanupFileSystem != null && selection.GogCleanupFileSystem == fileSystem;
                // Open has validated the marker and manifest is checked below. For an ext remount,
                // historical device, inode, full stamps and both contents must still agree.
                var allowHistoricalMountChange = reviewedPair && fileSystem != null;
                if (selection.GogCleanupFileSystem != null && selection.GogCleanupFileSystem != fileSystem)
                    return Result(GogArchiveCleanupStatus.VolumeUnavailable);
                var uniqueMount = reviewedPair || oldRoute ? archive.Directory.ReadUniqueMountId() : null;
                if (reviewedOriginal && uniqueMount == null && fileSystem == null)
                    return Result(GogArchiveCleanupStatus.VolumeUnavailable);
                if (prepareRemoval && uniqueMount == null && (mountWatch = LinuxFileSystemHelper.MountChangeWatch.Open()) == null)
                    return Result(GogArchiveCleanupStatus.VolumeUnavailable);
                using var lease = archive.TryExistingLease(exclusive: !prepareRemoval, out var exists);
                if (lease == null)
                    return exists ? Result(GogArchiveCleanupStatus.InUse) :
                        Result(GogArchiveCleanupStatus.MetadataProblem, GogArchiveCleanupReason.LeaseMissing);
                if (!IsSameArchive(archive, preview.Overview.Manifest))
                    return Result(GogArchiveCleanupStatus.VolumeUnavailable);
                if (selection.CleanupConsentFor(archive.Id) != preview.Consent ||
                    archive.Directory.ObserveFile(GogArchiveManifest.FileName) != preview.Overview.ManifestStamp)
                    return Result(GogArchiveCleanupStatus.MetadataProblem, GogArchiveCleanupReason.ArchiveChanged);
                if (row.ProposedReplacementLink && !CanDocumentReviewedReplacement(preview, previous, replacement))
                    return Result(GogArchiveCleanupStatus.Protected, GogArchiveCleanupReason.InvalidRelationship);

                if (reviewedPair && IsReviewedPairJournalProtected(previous, replacement, reviewedOriginal))
                    return Result(GogArchiveCleanupStatus.Protected, GogArchiveCleanupReason.UncertainOutcome);
                if (reviewedPair && ReviewedPairConflict(preview.Overview, preview.References, previous, replacement) is { } conflict)
                    return Result(GogArchiveCleanupStatus.Protected, conflict);

                var assignment = preview.Overview.Manifest.Assignments.Single(entry => entry.ProductId == previous.Assignment.ProductId);
                var primary = previous.Files.FirstOrDefault(part => IsInstallerEntry(part.RelativePath)) ?? previous.Files[0];
                var reference = new GogArchiveInstallerReference(previous.SourceDirectory, primary.RelativePath);
                GogOriginalDecision? originalDecision = null;
                LinuxFileSystemHelper.FileStamp? decisions = null, authority = null;
                if (reviewedOriginal)
                {
                    if (!CanReviewAdoptedPair(preview.Overview, previous, replacement, assignment, reference))
                        return Result(GogArchiveCleanupStatus.Protected, GogArchiveCleanupReason.InvalidRelationship);
                    originalDecision = ReadDecisions(archive, out decisions, out authority).GetValueOrDefault(new(assignment.ProductId, reference));
                    if (IsReviewProtectedByDecision(originalDecision))
                        return Result(GogArchiveCleanupStatus.Protected, GogArchiveCleanupReason.OriginalDecisionProtected);
                }

                using var source = OpenSource(previous);
                using var target = OpenSource(replacement);
                if (Inspect(source, previous, true, out var sourceStamp, out var oldFiles) is { } oldFailure)
                    return oldFailure;
                if (Inspect(target, replacement, false, out var targetStamp, out var newFiles) is { } newFailure)
                    return newFailure;
                if (oldRoute && (sourceStamp != legacy!.Source || !oldFiles.SequenceEqual(legacy.Files)))
                    return Result(GogArchiveCleanupStatus.MetadataProblem, GogArchiveCleanupReason.ArchiveChanged);
                var resuming = previous.Cleanup?.Workspace != null;
                if (reviewedOriginal && !resuming && oldFiles.Length > 0 && !MatchesAdoptedParts(source!, reference, oldFiles))
                    return Result(GogArchiveCleanupStatus.Protected, GogArchiveCleanupReason.SharedFiles);
                if (!prepareRemoval && !MatchesOverview(archive, preview.Overview, ct))
                    return Result(GogArchiveCleanupStatus.MetadataProblem, GogArchiveCleanupReason.ArchiveChanged);

                if (!prepareRemoval)
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                    try
                    {
                        var failure = await VerifyAsync(source!, previous, true, oldFiles, buffer).ConfigureAwait(false) ??
                            await VerifyAsync(target!, replacement, false, newFiles, buffer).ConfigureAwait(false);
                        if (failure != null)
                            return failure;
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                }

                progress?.Report(bytes);
                ct.ThrowIfCancellationRequested();
                archive.VerifyLease();
                if (archive.FindDirectory(previous.SourceDirectory) != source!.Identity || source.ObserveDirectory() != sourceStamp)
                    return Failure(true, GogArchiveCleanupCheckIssue.DirectoryChanged, previous.SourceDirectory);
                if (archive.FindDirectory(replacement.SourceDirectory) != target!.Identity || target.ObserveDirectory() != targetStamp)
                    return Failure(false, GogArchiveCleanupCheckIssue.DirectoryChanged, replacement.SourceDirectory);
                if (resuming ? !RemainingReviewedParts(archive, source, previous, replacement).SequenceEqual(oldFiles) :
                    oldFiles.Any(part => source.ObserveFile(part.Name) != part.Stamp))
                    return Failure(true, GogArchiveCleanupCheckIssue.StampChanged, previous.SourceDirectory);
                if (newFiles.Any(part => target.ObserveFile(part.Name) != part.Stamp))
                    return Failure(false, GogArchiveCleanupCheckIssue.StampChanged, replacement.SourceDirectory);
                if (!MatchesOverview(archive, preview.Overview, ct) ||
                    reviewedOriginal && !SameDecisionFiles(archive, decisions, authority))
                    return Result(GogArchiveCleanupStatus.MetadataProblem, GogArchiveCleanupReason.ArchiveChanged);

                if (mountWatch?.IsCurrent() == false)
                    return Result(GogArchiveCleanupStatus.VolumeUnavailable);
                if (!prepareRemoval && !resuming && checks != null)
                {
                    var checkedAt = DateTimeOffset.UtcNow;
                    var checksForPair = new[]
                    {
                        VerifiedContent(previous, source!.Identity,
                            oldFiles.ToDictionary(part => part.Name, part => part.Stamp, StringComparer.Ordinal), checkedAt),
                        VerifiedContent(replacement, target!.Identity,
                            newFiles.ToDictionary(part => part.Name, part => part.Stamp, StringComparer.Ordinal), checkedAt)
                    };
                    RecordArchiveCheckChanges(selection, archive, [], checksForPair.OfType<GogArchiveContentObservation>().ToArray());
                }
                var result = Result(prepareRemoval ? GogArchiveCleanupStatus.Pending : GogArchiveCleanupStatus.Passed);
                if ((!reviewedPair && !oldRoute) || oldFiles.IsEmpty)
                    return result;

                var candidate = new GogArchiveManualCleanupRow(assignment, reference,
                    previous.VersionLabel ?? string.Empty, previous, replacement, sourceStamp, oldFiles);
                // Only an explicit diagnostic may return an old-kernel root pin. A removal
                // preview closes every archive handle and uses a namespace watch if needed.
                var review = new GogArchiveManualCleanupProof(preview, candidate, targetStamp, newFiles, uniqueMount, fileSystem,
                    missingModes, originalDecision, !prepareRemoval && uniqueMount == null ? archive.Directory.Duplicate() : null,
                    mountWatch, decisions, authority, LegacyConfirmation: oldRoute, RecordReplacementLink: row.ProposedReplacementLink);
                mountWatch = null;
                return result with { ManualProof = review };

                GogArchiveCleanupRow Failure(bool original, GogArchiveCleanupCheckIssue issue, string path) =>
                    Result(original ? GogArchiveCleanupStatus.FileChanged : GogArchiveCleanupStatus.MissingReplacement,
                        issue: issue, path: path);

                LinuxFileSystemHelper.DirectoryHandle? OpenSource(GogArchivePackageReceipt receipt)
                {
                    try { return archive.OpenDirectory(receipt.SourceDirectory); }
                    catch (IOException ex) when (ex is not GogArchiveVolumeException) { archive.VerifyLease(); return null; }
                }

                GogArchiveCleanupRow? Inspect(LinuxFileSystemHelper.DirectoryHandle? directory, GogArchivePackageReceipt receipt,
                    bool original, out LinuxFileSystemHelper.FileStamp stamp, out ImmutableArray<GogArchiveCleanupFile> checkedFiles)
                {
                    stamp = default;
                    checkedFiles = [];
                    if (directory == null)
                        return Failure(original, GogArchiveCleanupCheckIssue.DirectoryMissing, receipt.SourceDirectory);
                    if ((reviewedPair || oldRoute) && receipt.SourceIdentity == null)
                        return Failure(original, GogArchiveCleanupCheckIssue.DirectoryChanged, receipt.SourceDirectory);
                    if (receipt.SourceIdentity is { } identity && !MatchesIdentity(identity, directory.Identity))
                        return Failure(original, reviewedPair && GogArchiveRecordedFileStamp.SameLocalIdentity(identity, directory.Identity)
                            ? GogArchiveCleanupCheckIssue.MediumUnconfirmed : GogArchiveCleanupCheckIssue.DirectoryChanged,
                            receipt.SourceDirectory);
                    stamp = directory.ObserveDirectory();
                    if (original && receipt.Cleanup?.Workspace != null)
                    {
                        checkedFiles = [.. RemainingReviewedParts(archive, directory, previous, replacement)];
                        return checkedFiles.IsEmpty ? Failure(true, GogArchiveCleanupCheckIssue.StampChanged, receipt.SourceDirectory) : null;
                    }
                    var files = ImmutableArray.CreateBuilder<GogArchiveCleanupFile>();
                    for (var index = 0; index < receipt.Files.Length; index++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var part = receipt.Files[index];
                        var path = FromDirectory(receipt.SourceDirectory, part.RelativePath);
                        LinuxFileSystemHelper.FileStamp? file;
                        try { file = directory.ObserveFile(part.RelativePath); }
                        catch (IOException) { return Failure(original, GogArchiveCleanupCheckIssue.FileIdentityChanged, path); }
                        var recordedStep = (reviewedPair || oldRoute) && original
                            ? receipt.Cleanup?.Steps.FirstOrDefault(step => step.Index == index) : null;
                        if (recordedStep?.State == GogArchiveCleanupStepState.Removed)
                        {
                            if (file != null)
                                return Failure(original, GogArchiveCleanupCheckIssue.FileIdentityChanged, path);
                            continue;
                        }
                        if (file is not { } observed)
                            return Failure(original, GogArchiveCleanupCheckIssue.PartMissing, path);
                        if (!MatchesIdentity(part.FileIdentity.Identity, observed.Identity))
                            return Failure(original, GogArchiveCleanupCheckIssue.FileIdentityChanged, path);
                        if (part.RecordedFileIdentity.HasMode && part.FileIdentity.Mode != observed.Mode)
                            return Failure(original, GogArchiveCleanupCheckIssue.ModeChanged, path);
                        if (!part.RecordedFileIdentity.HasMode && !reviewedPair)
                            return Failure(original, GogArchiveCleanupCheckIssue.HistoricalModeMissing, path);
                        if (reviewedOriginal && part.ProviderSize is { } providerSize && providerSize != observed.Size)
                            return Failure(original, GogArchiveCleanupCheckIssue.DigestMismatch, path);
                        if (recordedStep is { State: GogArchiveCleanupStepState.Pending } &&
                            (recordedStep.ReviewedStamp is { } reviewed ? observed != reviewed :
                                part.FileIdentity.Identity.MountId != observed.Identity.MountId) ||
                            (reviewedPair ? !part.RecordedFileIdentity.MatchesArchiveObservation(observed, allowHistoricalMountChange) :
                                !MatchesCompleteReceipt(part, observed, canRebind)))
                            return Failure(original, GogArchiveCleanupCheckIssue.StampChanged, path);
                        files.Add(new(receipt.SourceDirectory, part.RelativePath, observed));
                    }
                    checkedFiles = files.ToImmutable();
                    return null;
                }

                bool MatchesIdentity(LinuxFileSystemHelper.EntryIdentity recorded, LinuxFileSystemHelper.EntryIdentity current) =>
                    reviewedPair ? GogArchiveRecordedFileStamp.MatchesArchiveIdentity(recorded, current, allowHistoricalMountChange) :
                        SameCleanupEntry(recorded, current, canRebind);

                async Task<GogArchiveCleanupRow?> VerifyAsync(LinuxFileSystemHelper.DirectoryHandle directory,
                    GogArchivePackageReceipt receipt, bool original, ImmutableArray<GogArchiveCleanupFile> observed, byte[] buffer)
                {
                    var recorded = receipt.Files.ToDictionary(part => part.RelativePath, StringComparer.Ordinal);
                    var workspace = original ? receipt.Cleanup?.Workspace : null;
                    using var work = workspace != null && archive.Directory.ReadEntry(workspace.Progress.Folder, out _) is { } location
                        ? archive.Directory.OpenChildDirectory(workspace.Progress.Folder, location) : null;
                    foreach (var file in observed)
                    {
                        ct.ThrowIfCancellationRequested();
                        archive.VerifyLease();
                        if (archive.FindDirectory(receipt.SourceDirectory) != directory.Identity)
                            return Failure(original, GogArchiveCleanupCheckIssue.DirectoryChanged, receipt.SourceDirectory);
                        var path = FromDirectory(receipt.SourceDirectory, file.Name);
                        try
                        {
                            var parent = work != null && directory.ObserveFile(file.Name) == null ? work : directory;
                            using var stream = parent.OpenRegularFile(file.Name, FileMode.Open, FileAccess.Read, file.Stamp.Identity, out _);
                            if (parent.ObserveOpenedFile(stream) != file.Stamp || parent.ObserveFile(file.Name) != file.Stamp)
                                return Failure(original, GogArchiveCleanupCheckIssue.FileIdentityChanged, path);
                            if (!await VerifyCleanupDigestsAsync(stream, recorded[file.Name], buffer, count =>
                            {
                                bytes = StoreDiskSpaceHelper.SaturatingAdd(bytes, count);
                                if (Stopwatch.GetElapsedTime(lastProgress).TotalMilliseconds >= 125)
                                {
                                    progress?.Report(bytes);
                                    lastProgress = Stopwatch.GetTimestamp();
                                }
                            }, ct).ConfigureAwait(false))
                                return Failure(original, GogArchiveCleanupCheckIssue.DigestMismatch, path);
                            checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupFileChecked, path);
                            archive.VerifyLease();
                            if (parent.ObserveOpenedFile(stream) != file.Stamp || parent.ObserveFile(file.Name) != file.Stamp)
                                return Failure(original, GogArchiveCleanupCheckIssue.StampChanged, path);
                        }
                        catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
                        {
                            archive.VerifyLease();
                            return Failure(original, GogArchiveCleanupCheckIssue.Unreadable, path);
                        }
                    }
                    return null;
                }
            }
            catch (GogArchiveVolumeException) { return Result(GogArchiveCleanupStatus.VolumeUnavailable); }
            catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException)
            {
                return Result(GogArchiveCleanupStatus.MetadataProblem, GogArchiveCleanupReason.ArchiveChanged);
            }
            finally { mountWatch?.Dispose(); }
        }, ct);

    private static bool IsReviewedManagedPair(GogArchivePackageReceipt previous, GogArchivePackageReceipt replacement) =>
        previous.Origin == GogArchiveReceiptOrigin.Downloaded && replacement.Origin == GogArchiveReceiptOrigin.Downloaded &&
        IsPublishedGenerationPath(previous) && IsPublishedGenerationPath(replacement);

    internal static bool IsReviewedOriginalPair(GogArchivePackageReceipt previous, GogArchivePackageReceipt replacement) =>
        previous.Origin == GogArchiveReceiptOrigin.Adopted && (previous.Cleanup?.ReviewedOriginal == true ||
            previous.Files.Concat(replacement.Files).Any(part => !part.RecordedFileIdentity.HasMode));

    private static bool IsReviewedPairJournalProtected(GogArchivePackageReceipt previous, GogArchivePackageReceipt replacement,
        bool reviewedOriginal)
    {
        if (replacement.HasRemoval)
            return true;
        if (previous.Cleanup is not { } journal)
            return false;
        if (reviewedOriginal && !journal.ReviewedOriginal)
        {
            // A completed installation may have created an empty journal. The old approval
            // path may also have recorded a failed attempt before any removal. Both require
            // fresh manual confirmation and verification. Other grants and intents stay bound.
            return journal.Replacement != replacement.GenerationId || journal.OriginalRevision != null ||
                journal.ImportedConsent != null || !journal.Steps.IsEmpty && !journal.OriginalApproved ||
                journal.Steps.Any(step => step.State is not (GogArchiveCleanupStepState.Missing or
                    GogArchiveCleanupStepState.Changed or GogArchiveCleanupStepState.Failed));
        }
        return reviewedOriginal && journal.Block != GogArchiveCleanupBlock.None ||
            (reviewedOriginal || journal.HasRemoval) && (journal.JobId != journal.Consent ||
                journal.Replacement != replacement.GenerationId ||
                journal.Steps.Any(step => step.State is not (GogArchiveCleanupStepState.Removed or GogArchiveCleanupStepState.Pending)));
    }

    private static bool IsReviewableAdoptedReceipt(GogArchivePackageReceipt receipt) =>
        receipt.Origin == GogArchiveReceiptOrigin.Adopted && receipt.Evidence == GogArchiveReceiptEvidence.Provider &&
        receipt.SourceIdentity != null && !string.IsNullOrWhiteSpace(receipt.GroupId) &&
        receipt.Files.Count(part => IsInstallerEntry(part.RelativePath)) == 1;

    private static bool CanReviewAdoptedPair(GogArchiveOverview overview, GogArchivePackageReceipt previous,
        GogArchivePackageReceipt replacement, GogArchiveAssignment assignment, GogArchiveInstallerReference reference)
    {
        if (!IsReviewableAdoptedReceipt(previous) || !IsManagedPublishedGeneration(replacement) ||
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

    private static bool MatchesAdoptedParts(LinuxFileSystemHelper.DirectoryHandle source, GogArchiveInstallerReference reference,
        IEnumerable<GogArchiveCleanupFile> files) =>
        files.Select(part => part.Name).ToHashSet(StringComparer.Ordinal).SetEquals(ReadExplicitInstallerFiles(source, reference));

    private static bool IsReviewProtectedByDecision(GogOriginalDecision? decision) =>
        decision is { AuthorityProtected: true } or { Kind: not GogOriginalDecisionKind.Approved };

    private static bool SameDecisionFiles(Archive archive, LinuxFileSystemHelper.FileStamp? decisions,
        LinuxFileSystemHelper.FileStamp? authority) =>
        archive.Directory.ObserveFile(OriginalsFile) == decisions &&
        archive.Directory.ObserveFile(OriginalAuthorityFile) == authority;

    private static GogArchiveCleanupReason? ReviewedPairConflict(GogArchiveOverview overview, ArchiveFileReferences references,
        GogArchivePackageReceipt previous, GogArchivePackageReceipt replacement)
    {
        var ignored = IgnoredPaths(overview);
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

    private static bool MatchFiles(LinuxFileSystemHelper.DirectoryHandle directory, GogArchivePackageReceipt receipt, bool canRebind)
    {
        try { return receipt.Files.All(file => directory.ObserveFile(file.RelativePath) is { } stamp &&
            MatchesCompleteReceipt(file, stamp, canRebind)); }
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
