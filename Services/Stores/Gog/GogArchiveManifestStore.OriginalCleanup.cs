using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.ArchiveRemoval;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private async Task RunOriginalReplacementsAsync(Archive archive, DownloadSettings settings, GogArchiveOverview overview,
        GogArchivePackageReceipt[] receipts, Guid consent, string? retry,
        GogArchiveManualCleanupRow? reviewed, byte[] buffer,
        Action<string> trackDirectory, bool canRebind, Func<string, HeldCleanupReplacement, Task> cleanRecordedPredecessors,
        Action<GogArchivePackageReceipt> save, Action current, Action snapshot, Action requested, CancellationToken ct,
        Action<HeldCleanupReplacement> recordReplacement,
        Func<string, string, string?, GogArchivePackageReceipt?, IDisposable?> reserveSource, Action<string[]> setScope, ArchiveFileReferences references)
    {
        Dictionary<GogOriginalKey, GogOriginalDecision> decisions;
        LinuxFileSystemHelper.FileStamp? authority;
        LinuxFileSystemHelper.FileStamp? protection;
        try { decisions = ReadDecisions(archive, out authority, out protection); }
        catch (Exception ex) when (ex is InvalidDataException || IsFileError(ex) && ex is not GogArchiveVolumeException) { return; }
        var bindingIndex = new GogArchiveInstallerBindingIndex(overview.Manifest);
        var marker = archive.Directory.ObserveFile(GogArchiveVolume.MarkerName);
        if (marker == null || authority == null && reviewed == null) return;
        ConfirmOriginalDecisionStorage(archive, authority, protection);
        var fileSystem = archive.Directory.ReadExtFileSystemBinding();
        var superseded = receipts.SelectMany(r => r.Replaces).Select(p => p.GenerationId).ToHashSet(StringComparer.Ordinal);
        var protectedReplacements = CleanupProtectedReplacements(receipts);
        var eligible = new List<(string Generation, GogOriginalPublication Publication)>();
        if (reviewed != null)
        {
            current();
            if (PrepareReviewedRemoval(archive, settings, overview, receipts, decisions, superseded, protectedReplacements,
                    reviewed, ct) is not { } review)
                return;
            eligible.Add((reviewed.Replacement.GenerationId, review));
        }
        else foreach (var published in receipts)
        {
            current();
            var receipt = published;
            if (receipt.Cleanup?.HasRemoval == true || superseded.Contains(receipt.GenerationId)) continue;
            foreach (var batch in receipt.OriginalPublications())
            {
                var publication = batch;
                if (publication.Completion == GogOriginalCompletion.ReviewedRemoval ||
                    !publication.AuthorizesCleanup(receipt, consent)) continue;
                if (publication.Completion is not (GogOriginalCompletion.QueuedDownload or GogOriginalCompletion.PreparedInstallation) &&
                    receipt.InstallCleanup is { Completed: false }) continue;
                if (publication.Completion == GogOriginalCompletion.ReappliedDlc && receipt.InstallCleanup?.Completed != true) continue;
                if (publication.Completion is not (GogOriginalCompletion.DirectInstallation or GogOriginalCompletion.ReappliedDlc) &&
                    !publication.QueueCompleted)
                    continue;
                eligible.Add((receipt.GenerationId, publication));
            }
        }
        var byRevision = eligible.SelectMany(e => e.Publication.Originals.Select(l => (l.Revision, e.Generation)))
            .ToLookup(x => x.Revision, x => x.Generation);
        var started = receipts.SelectMany(r => r.OriginalPublications().SelectMany(p => p.Originals).Where(l => l.Progress != null)
            .Select(l => (l.Revision, r.GenerationId))).ToLookup(x => x.Revision, x => x.GenerationId);
        foreach (var group in eligible.GroupBy(e => e.Generation))
        {
            var receipt = receipts.First(r => r.GenerationId == group.Key);
            var variant = new GogOriginalVariant(receipt.Platform, receipt.Language!, receipt.GroupId!);
            using var replacement = new HeldCleanupReplacement(archive, receipt, canRebind);
            foreach (var entry in group.SelectMany(e => e.Publication.Originals.Select(link => (e.Publication, Link: link))))
            {
                var original = entry.Link;
                var existing = receipt.OriginalPublications().FirstOrDefault(p => p.Operation == entry.Publication.Operation);
                var publication = existing ?? entry.Publication;
                var recorded = existing != null;
                var operationConsent = publication.PreparedConsent ?? consent;
                if (retry != null && retry != original.Generation && retry != original.Revision.ToString("N")) continue;
                var key = new GogOriginalKey(receipt.Assignment.ProductId, original.Installer);
                setScope(reviewed == null
                    ? [key.Installer.Directory, receipt.SourceDirectory, receipt.Assignment.RelativePath]
                    : []);
                if ((reserveCleanup == null || original.Generation == null || reviewed != null) &&
                    installerDirectoryInUse?.Invoke(archive.Id, key.Installer.Directory) == true)
                    continue;
                var decision = decisions.GetValueOrDefault(key);
                if (original.Reviewed is { } evidence
                        ? !ReviewedEvidenceCurrent(evidence, decision, overview, canRebind)
                        : decision is not { CanAuthorize: true } || decision.Revision != original.Revision ||
                            decision.Generation != original.Generation || decision.Variant?.Allows(variant) != true)
                    continue;
                var previous = receipts.FirstOrDefault(r => r.GenerationId == original.Generation);
                if (previous != null && protectedReplacements.Contains(previous.GenerationId))
                    continue;
                if (original.Generation != null && (previous?.Origin != GogArchiveReceiptOrigin.Adopted ||
                    previous.SourceDirectory != key.Installer.Directory || !SameBinding(previous.Assignment, receipt.Assignment) ||
                    previous.Files.Any(file => !file.RecordedFileIdentity.HasMode) ||
                    reviewed == null && KnownNonNewerVersion(receipt, previous))) continue;
                var progress = previous?.Cleanup ?? original.Progress;
                if (progress is { OriginalRevision: null, OriginalApproved: false, ReviewedOriginal: false, Steps.IsEmpty: true } &&
                    progress.Replacement == receipt.GenerationId && progress.Consent == operationConsent) progress = null;
                if (progress != null && (progress.Replacement != receipt.GenerationId || progress.Consent != operationConsent ||
                    progress.OriginalRevision != original.Revision || progress.JobId != publication.Operation)) continue;
                // Several publications may have captured the same permission. A started journal pins exactly one.
                if (started[original.Revision].Any(g => g != receipt.GenerationId) ||
                    byRevision[original.Revision].Count() > 1 && progress == null) continue;
                var parts = previous == null ? original.Reviewed?.Parts ?? decision!.Parts :
                    previous.Files.Select(f => new GogOriginalPart(f.RelativePath, f.FileIdentity, f.Sha256)).ToImmutableArray();
                if (parts.IsDefaultOrEmpty || parts.Length != original.FileCount ||
                    progress?.Steps.Any(s => s.Index >= parts.Length || previous == null && s.OriginalFile != parts[s.Index].Name) == true ||
                    progress != null && (progress.Workspace == null && progress.Steps.Length == parts.Length && progress.Steps.All(s => s.State == GogArchiveCleanupStepState.Removed) ||
                        progress.Steps.Any(s => s.State == GogArchiveCleanupStepState.Uncertain))) continue;
                progress ??= new(publication.Operation, receipt.GenerationId, operationConsent, false, [], OriginalRevision: original.Revision);
                using var reservation = reserveSource(key.ProductId, previous?.GenerationId ?? original.Revision.ToString("N"),
                    previous?.PackageRevision, previous == null && reviewed == null ? receipt : null);
                if (reserveCleanup != null && reservation == null) continue;
                var held = new Dictionary<int, (LinuxFileSystemHelper.FileStamp Stamp, FileStream Input)>();
                try
                {
                    current();
                    if (!CurrentAuthority()) continue;
                    using var dir = archive.OpenDirectory(key.Installer.Directory);
                    if (dir == null || !HasApprovedBinding(dir)) { Block(GogArchiveCleanupBlock.Binding); continue; }
                    if (reviewed == null && SameOriginalPayload(parts, receipt))
                    { Block(GogArchiveCleanupBlock.Identical); continue; }
                    if (reviewed != null && !HasSeparateOriginalFiles(parts, receipt, canRebind))
                    { Block(GogArchiveCleanupBlock.Parts); continue; }
                    var indices = Enumerable.Range(0, parts.Length).Where(i => !WasRemoved(i))
                        .OrderBy(i => parts[i].Name == key.Installer.FileName).ToArray();
                    if (progress.Workspace is { } workspace)
                    {
                        if (workspace.Progress.Parts.Any(p => !parts.Any(f => f.Name == p.Name &&
                            SameCleanupStamp(f.Stamp, p.Original, canRebind)))) continue;
                        if (!await replacement.VerifyAsync(buffer, current, requested, checkpoint, ct).ConfigureAwait(false))
                        { Block(GogArchiveCleanupBlock.Replacement); continue; }
                        recordReplacement(replacement);
                        await ExecuteSet([]).ConfigureAwait(false);
                        continue;
                    }
                    var missing = indices.Where(i => dir.ObserveFile(parts[i].Name) == null).ToArray();
                    if (missing.Length > 0)
                    {
                        foreach (var i in missing) Step(i, progress.Steps.Any(s => s.Index == i && s.State == GogArchiveCleanupStepState.Pending)
                            ? GogArchiveCleanupStepState.Uncertain : GogArchiveCleanupStepState.Missing);
                        continue;
                    }
                    if (!MembershipCurrent(dir)) { Block(GogArchiveCleanupBlock.Parts); continue; }
                    var unrecordedParts = original.Reviewed != null && !recorded ? parts.ToBuilder() : null;
                    var checkedCount = 0;
                    foreach (var i in indices)
                    {
                        current();
                        var part = parts[i];
                        if (dir.ObserveFile(part.Name) is not { } stamp || !SameCleanupStamp(part.Stamp, stamp, canRebind))
                        { Step(i, GogArchiveCleanupStepState.Changed); break; }
                        var input = dir.OpenRegularFile(part.Name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
                        held.Add(i, (stamp, input));
                        var digest = await ReadFileDigestsAsync(input, stamp.Size, buffer, _ => requested(), ct,
                            includeMd5: false).ConfigureAwait(false);
                        if (digest == null || part.Sha256 != null &&
                            !StringComparer.OrdinalIgnoreCase.Equals(digest.Value.Sha256, part.Sha256) || dir.ObserveOpenedFile(input) != stamp)
                        { Block(GogArchiveCleanupBlock.Checksum); break; }
                        if (unrecordedParts != null)
                            unrecordedParts[i] = part with { Sha256 = digest.Value.Sha256 };
                        checkedCount++;
                        checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupFileChecked, FromDirectory(key.Installer.Directory, part.Name));
                    }
                    if (checkedCount != indices.Length) continue;
                    if (!recorded)
                    {
                        if (!StillAuthorized(checkReplacement: false)) continue;
                        if (original.Reviewed is { } reviewedEvidence && unrecordedParts != null)
                        {
                            original = original with { Reviewed = reviewedEvidence with { Parts = unrecordedParts.ToImmutable() } };
                        }
                        publication = publication with { Originals = [original] };
                        save(receipt = receipt with { PreparedPublications = receipt.PreparedPublications.IsDefault
                            ? [publication] : receipt.PreparedPublications.Add(publication) });
                        recorded = true;
                    }
                    if (!await replacement.VerifyAsync(buffer, current, requested, checkpoint, ct).ConfigureAwait(false))
                    { Block(GogArchiveCleanupBlock.Replacement); continue; }
                    recordReplacement(replacement);
                    if (!StillAuthorized()) continue;
                    await ExecuteSet(indices.Select(i => new RemovalPart(parts[i].Name, held[i].Stamp)).ToArray()).ConfigureAwait(false);

                    Task ExecuteSet(IReadOnlyList<RemovalPart> checkedParts)
                    {
                        return ExecuteCheckedCleanupAsync(archive, dir, key.Installer.Directory, parts.Select(p => p.Name).ToArray(),
                            checkedParts, progress, previous == null, Persist, () =>
                            {
                                current();
                                snapshot();
                                ArchiveRemovalExecutor.Require(CurrentAuthority() && replacement.IsCurrent() &&
                                    archive.FindDirectory(key.Installer.Directory) == dir.Identity &&
                                    (reserveCleanup != null && previous != null || installerDirectoryInUse?.Invoke(archive.Id, key.Installer.Directory) != true));
                            }, trackDirectory, async (input, name) =>
                            {
                                var part = parts.Single(p => p.Name == name);
                                var digest = await ReadFileDigestsAsync(input, part.Stamp.Size, buffer,
                                    _ => requested(), ct, includeMd5: false).ConfigureAwait(false);
                                return digest != null && (part.Sha256 == null ||
                                    StringComparer.OrdinalIgnoreCase.Equals(part.Sha256, digest.Value.Sha256));
                            });
                    }
                    if (previous != null && TryRemoveCleanedGenerationDirectory(archive, previous, dir, canRebind))
                        trackDirectory(ParentOf(previous.SourceDirectory));

                    bool StillAuthorized(bool checkReplacement = true)
                    {
                        current();
                        snapshot();
                        if (!CurrentAuthority()) return false;
                        if (checkReplacement && !replacement.IsCurrent()) { Block(GogArchiveCleanupBlock.Replacement); return false; }
                        if (archive.FindDirectory(key.Installer.Directory) != dir.Identity || !MembershipCurrent(dir) ||
                            held.Any(entry => !WasRemoved(entry.Key) && (dir.ObserveOpenedFile(entry.Value.Input) != entry.Value.Stamp ||
                                dir.ObserveFile(parts[entry.Key].Name) != entry.Value.Stamp)))
                        { Block(GogArchiveCleanupBlock.Source); return false; }
                        return true;
                    }
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not (CleanupStateException or GogArchiveVolumeException or ArchiveRemovalUnsupportedFileSystem))
                {
                    current();
                    Block(GogArchiveCleanupBlock.Unreadable);
                }
                finally { foreach (var file in held.Values) file.Input.Dispose(); }

                bool WasRemoved(int index) => progress.Steps.Any(s => s.Index == index && s.State == GogArchiveCleanupStepState.Removed);

                bool CurrentAuthority() => archive.Directory.ObserveFile(OriginalsFile) == authority &&
                    archive.Directory.ObserveFile(OriginalAuthorityFile) == protection &&
                    archive.Directory.ObserveFile(GogArchiveVolume.MarkerName) == marker;

                bool MembershipCurrent(LinuxFileSystemHelper.DirectoryHandle dir)
                {
                    var names = ReadExplicitInstallerFiles(dir, key.Installer);
                    var remaining = parts.Where((_, i) => !WasRemoved(i)).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                    return names.Count > 0 && names.All(remaining.Contains) &&
                        (previous != null || remaining.SetEquals(names)) &&
                        parts.Where((_, i) => WasRemoved(i)).All(p => dir.ReadEntry(p.Name, out _) == null);
                }

                bool HasApprovedBinding(LinuxFileSystemHelper.DirectoryHandle dir)
                {
                    var assignment = overview.Manifest.Assignments.First(a => a.ProductId == key.ProductId);
                    var names = parts.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (parts.Length != names.Count || !names.Contains(key.Installer.FileName) ||
                        previous == null && !assignment.BoundInstallers.Contains(key.Installer) ||
                        !bindingIndex.Includes(assignment, key.Installer.Directory, names) ||
                        overview.Manifest.IgnoredImports.Any(i => SameDirectory(i.Directory) && i.Files.Any(names.Contains)) ||
                        overview.Manifest.Assignments.SelectMany(a => a.BoundInstallers).Any(r => r != key.Installer &&
                            SameDirectory(r.Directory) && names.Contains(r.FileName)) ||
                        parts.Any(p => references.ClaimedByAnother(previous?.GenerationId,
                            FromDirectory(key.Installer.Directory, p.Name), p.Stamp.Identity))) return false;
                    var proven = ProvenOriginalVariant(previous, receipts.Where(r => r.Assignment.ProductId == key.ProductId && !r.IsFullyRemoved).ToArray());
                    if (proven != null && decision?.Variant?.Respects(proven) != true) return false;
                    var fingerprintParts = previous == null ? parts.Select(p => p with { Sha256 = null }) : parts;
                    return OriginalFingerprint(archive.Id, fileSystem, marker.Value, dir.Identity, key, assignment,
                        original.Generation, proven, fingerprintParts) == (original.Reviewed?.Fingerprint ?? decision!.Fingerprint);
                    bool SameDirectory(string path) => StringComparer.OrdinalIgnoreCase.Equals(path, key.Installer.Directory);
                }

                void Step(int index, GogArchiveCleanupStepState state, GogArchiveCleanupFailure failure = GogArchiveCleanupFailure.None)
                {
                    var step = new GogArchiveCleanupStep(index, state, failure, previous == null ? parts[index].Name : null);
                    // A previous attempt can leave the pending intent visible after a failed directory sync.
                    if (state != GogArchiveCleanupStepState.Pending &&
                        progress.Block == GogArchiveCleanupBlock.None && progress.Steps.Contains(step)) return;
                    Persist(progress with { Block = GogArchiveCleanupBlock.None,
                        Steps = [.. progress.Steps.Where(s => s.Index != index), step] });
                }

                void Block(GogArchiveCleanupBlock reason)
                {
                    if (progress.Block != reason) Persist(progress with { Block = reason });
                }

                void Persist(GogArchiveCleanupProgress updated)
                {
                    progress = updated;
                    if (!recorded) return;
                    if (previous != null) save(previous = previous with { Cleanup = progress });
                    else
                    {
                        publication = publication with { Originals = publication.Originals.Select(l =>
                            l.Revision == original.Revision ? l with { Progress = progress } : l).ToImmutableArray() };
                        save(receipt = receipt.WithOriginalPublication(publication));
                    }
                }
            }
            if (reviewed == null)
                await cleanRecordedPredecessors(receipt.GenerationId, replacement).ConfigureAwait(false);
        }
    }

    private static GogOriginalPublication? PrepareReviewedRemoval(Archive archive, DownloadSettings settings, GogArchiveOverview overview,
        IReadOnlyList<GogArchivePackageReceipt> receipts, Dictionary<GogOriginalKey, GogOriginalDecision> decisions,
        IReadOnlySet<string> superseded, IReadOnlySet<string> protectedReplacements, GogArchiveManualCleanupRow reviewed,
        CancellationToken ct)
    {
        var key = new GogOriginalKey(reviewed.Assignment.ProductId, reviewed.Installer);
        if (OriginalSets(archive, settings, overview, decisions, ct).FirstOrDefault(set => set.Key == key) is not { } set ||
            BuildReviewedRemoval(archive, settings, overview, receipts, superseded, protectedReplacements, set) is not { } current ||
            current.Replacement.GenerationId != reviewed.Replacement.GenerationId || current.Source != reviewed.Source ||
            current.OriginalRevision != reviewed.OriginalRevision || current.ReviewedFingerprint != reviewed.ReviewedFingerprint ||
            !current.Files.SequenceEqual(reviewed.Files)) return null;
        if (reviewed.OriginalRevision is { } revision && current.Replacement.OriginalPublications().SingleOrDefault(publication =>
            publication.Completion == GogOriginalCompletion.ReviewedRemoval && publication.Originals[0].Revision == revision) is { } saved)
            return saved;

        var operation = Guid.NewGuid();
        GogOriginalReplacement link;
        if (set.Approved)
        {
            var decision = set.Decision!;
            var fileCount = current.Previous?.Files.Length ?? decision.LocalParts.Length;
            link = new(decision.Revision, key.Installer, set.Generation, fileCount);
        }
        else
        {
            var parts = set.Current && set.Decision is { HasRecordedModes: true } decision && decision.LocalParts.Length == set.Parts.Length
                ? decision.Parts : set.Parts;
            link = new(operation, key.Installer, null, parts.Length, Reviewed:
                new(set.Fingerprint, overview.ManifestStamp!.Value, set.Decision?.Revision, parts));
        }
        return new(operation, GogOriginalCompletion.ReviewedRemoval, [link], PreparedConsent: operation);
    }

    private static bool ReviewedRemovalCompleted(Archive archive, IReadOnlyList<GogArchivePackageReceipt> receipts, GogArchiveManualCleanupRow row)
    {
        if (row.Previous != null)
            return receipts.Any(receipt => receipt.GenerationId == row.Previous.GenerationId && receipt.IsFullyRemoved &&
                receipt.Cleanup?.OriginalRevision == row.OriginalRevision);
        return receipts.Where(receipt => receipt.GenerationId == row.Replacement.GenerationId).SelectMany(r => r.OriginalPublications())
            .Where(publication => publication.Completion == GogOriginalCompletion.ReviewedRemoval)
            .SelectMany(publication => publication.Originals)
            .Any(link => link.Installer == row.Installer && IsCompletedOriginalRemoval(link.Progress, link) &&
                (link.Revision == row.OriginalRevision || row.OriginalRevision == null && link.Reviewed?.Fingerprint == row.ReviewedFingerprint) &&
                RemovedFilesStillAbsent(archive, link.Installer.Directory, link.Progress!.Steps.Select(step => step.OriginalFile!)));
    }

    private static GogArchiveManualCleanupRow? BuildReviewedRemoval(Archive archive, DownloadSettings settings, GogArchiveOverview overview,
        IReadOnlyList<GogArchivePackageReceipt> receipts, IReadOnlySet<string> superseded,
        IReadOnlySet<string> protectedReplacements, GogOriginalSet set)
    {
        if (HasRelevantCleanupIssue(overview, set.Key.Installer.Directory, set.Key.Installer.Directory) ||
            overview.Manifest.Assignments.FirstOrDefault(a => a.ProductId == set.Key.ProductId) is not { } assignment)
            return null;
        var decision = set.Decision;
        if (decision is { Kind: GogOriginalDecisionKind.Approved } &&
            (!decision.CanAuthorize || set.MatchesHistoricalFingerprint))
            return null;
        var previous = receipts.FirstOrDefault(r => r.GenerationId == set.Generation);
        if (previous != null && protectedReplacements.Contains(previous.GenerationId))
            return null;
        if (set.Generation != null && previous is not { Origin: GogArchiveReceiptOrigin.Adopted })
            return null;
        var parts = previous == null ? set.Approved ? decision!.Parts : set.Parts :
            previous.Files.Select(part => new GogOriginalPart(part.RelativePath, part.FileIdentity, part.Sha256)).ToImmutableArray();
        var canRebind = settings.GogCleanupFileSystem != null && settings.GogCleanupFileSystem == set.FileSystem;
        var linked = receipts.Where(r => r.Assignment.ProductId == set.Key.ProductId).SelectMany(r => r.OriginalPublications()
            .SelectMany(p => p.Originals.Where(link => link.Revision == decision?.Revision ||
                link.Installer == set.Key.Installer && link.Reviewed is { } evidence &&
                (!IsCompletedOriginalRemoval(link.Progress, link) || ReviewedEvidenceCurrent(evidence, decision, overview, canRebind)))
                .Select(link => (Receipt: r, Publication: p, Link: link))))
            .Take(2).ToArray();
        var progress = previous?.Cleanup;
        Guid? revision = set.Approved ? decision!.Revision : null;
        string? pinned = null;
        var variant = set.Approved ? decision!.Variant! : set.ApprovalVariant;
        if (linked is [{ Publication.Completion: GogOriginalCompletion.ReviewedRemoval } existing])
        {
            if (existing.Link.Reviewed is { } evidence)
            {
                if (!ReviewedEvidenceCurrent(evidence, decision, overview, canRebind)) return null;
                parts = evidence.Parts;
                variant = new(existing.Receipt.Platform, existing.Receipt.Language, existing.Receipt.GroupId);
            }
            else if (decision is not { CanAuthorize: true, Variant: { } approved })
                return null;
            else
            {
                variant = approved;
                if (previous == null) parts = decision.Parts;
            }
            revision = existing.Link.Revision;
            pinned = existing.Receipt.GenerationId;
            progress ??= existing.Link.Progress;
            if (progress != null && (progress.JobId != existing.Publication.Operation || progress.Replacement != pinned ||
                progress.OriginalRevision != revision ||
                progress.Steps.Any(step => step.State == GogArchiveCleanupStepState.Uncertain))) return null;
        }
        else if (linked.Length != 0 || (previous != null || decision?.Kind == GogOriginalDecisionKind.Approved) && !set.Approved || progress != null)
            return null;
        if (parts.IsDefaultOrEmpty || set.Protected &&
            !(pinned != null && set.Protection?.Kind == GogOriginalProtection.CleanupStarted) &&
            !(pinned != null && progress?.Workspace != null && set.ProtectionReasons.All(reason =>
                reason.Kind is GogOriginalProtection.CleanupStarted or GogOriginalProtection.IncompleteSet)) &&
            progress?.Steps.Any(step => step.State == GogArchiveCleanupStepState.Removed) != true)
            return null;
        var remaining = parts.Where((_, index) =>
            progress?.Steps.Any(step => step.Index == index && step.State == GogArchiveCleanupStepState.Removed) != true).ToArray();
        if (remaining.Length == 0) return null;
        try
        {
            using var source = archive.OpenDirectory(set.Key.Installer.Directory);
            if (source == null ||
                parts.Except(remaining).Any(part => source.ReadEntry(part.Name, out _) != null)) return null;
            var observed = source.ObserveDirectory();
            IReadOnlyList<GogArchiveCleanupFile> files;
            if (progress?.Workspace is { } workspace)
            {
                files = ReviewedWorkspaceParts(archive, source, set.Key.Installer.Directory, workspace,
                    (name, stamp) => parts.Any(part => part.Name == name && SameCleanupStamp(part.Stamp, stamp, canRebind)));
                if (files.Count == 0) return null;
            }
            else
            {
                var observedFiles = new List<GogArchiveCleanupFile>();
                foreach (var part in remaining)
                {
                    if (source.ObserveFile(part.Name) is not { } stamp || !SameCleanupStamp(part.Stamp, stamp, canRebind))
                        return null;
                    observedFiles.Add(new(set.Key.Installer.Directory, part.Name, stamp));
                }
                files = observedFiles;
            }
            var matches = receipts.Where(r => (pinned == null || r.GenerationId == pinned) &&
                r.GenerationId != set.Generation && r.Assignment.ProductId == set.Key.ProductId &&
                SameBinding(assignment, r.Assignment) && !superseded.Contains(r.GenerationId) &&
                r is { Evidence: GogArchiveReceiptEvidence.Provider, Management: GogArchiveManagement.Confirmed,
                    Origin: GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted } &&
                variant.Allows(new(r.Platform, r.Language, r.GroupId)) &&
                r.Cleanup?.HasRemoval != true && HasSeparateOriginalFiles(parts, r, canRebind) &&
                !HasRelevantCleanupIssue(overview, r.SourceDirectory, r.Assignment.RelativePath))
                .Where(Ready).Take(2).ToArray();
            return matches is [var replacement] && source.ObserveDirectory() == observed
                ? new(assignment, set.Key.Installer, set.Version ?? string.Empty, previous, replacement, observed, files,
                    revision, set.Generation == null ? set.Fingerprint : null) : null;
        }
        catch (Exception ex) when (ex is InvalidDataException || IsFileError(ex) && ex is not GogArchiveVolumeException) { return null; }

        bool Ready(GogArchivePackageReceipt receipt)
        {
            using var directory = OpenCleanupSource(archive, receipt, canRebind);
            return directory != null && MatchFiles(directory, receipt, canRebind);
        }
    }

    private static bool ReviewedEvidenceCurrent(GogReviewedOriginalEvidence evidence, GogOriginalDecision? decision,
        GogArchiveOverview overview, bool canRebind) =>
        decision is not { Kind: GogOriginalDecisionKind.Approved, CanAuthorize: false } &&
        evidence.DecisionRevision == decision?.Revision && overview.ManifestStamp is { } stamp &&
        SameCleanupStamp(evidence.ManifestStamp, stamp, canRebind);

    private static bool IsCompletedOriginalRemoval(GogArchiveCleanupProgress? progress, GogOriginalReplacement link) =>
        progress?.OriginalRevision == link.Revision && progress.Workspace == null && progress.Steps.Length == link.FileCount &&
        progress.Steps.All(step => step.State == GogArchiveCleanupStepState.Removed);

    private static GogArchivePackageReceipt? RecordPreparedOriginals(Archive archive, GogArchiveOverview overview,
        GogArchivePackageReceipt[] receipts, GogArchivePackageReceipt receipt, DownloadJob job, Guid consent, out bool resolved, bool retireAuthority = false)
    {
        resolved = false;
        var prepared = job.PreparedOriginals!;
        if (!IsManagedPublishedGeneration(receipt) || receipt.Evidence != GogArchiveReceiptEvidence.Provider ||
            receipt.Cleanup != null || receipt.Assignment.ProductId != job.StoreGameId || receipt.PackageRevision != job.Revision ||
            GogInstallerArchive.GetPlatformName(receipt.Platform) != job.Platform ||
            job.PayloadRevision != receipt.PackageRevision && job.PayloadRevision != receipt.PayloadRevision ||
            receipt.GroupId is not { } group || receipt.Language is not { } language ||
            prepared.Scope.For(receipt.Assignment.ProductId, new(receipt.Platform, language, group)) is not { } applicable ||
            !IsCurrentReceiptAssignment(archive, overview.Manifest, receipt) ||
            receipt.OriginalPublications().Any(p => p.Operation == prepared.Scope.Operation) ||
            !retireAuthority && receipts.Any(r => r.Replaces.Any(link => link.GenerationId == receipt.GenerationId) ||
                r.GenerationId != receipt.GenerationId && r.Origin == GogArchiveReceiptOrigin.Downloaded &&
                r.Assignment.ProductId == receipt.Assignment.ProductId && r.Platform == receipt.Platform &&
                r.Language == language && r.GroupId == group && ByteEvidence(r).SequenceEqual(ByteEvidence(receipt)))) return null;
        if (retireAuthority)
        {
            // No new original links are authorized. Remember the completed operation so
            // a restart cannot execute its captured claims under a resurrected consent.
            resolved = true;
            var retired = new GogOriginalPublication(applicable.Operation, GogOriginalCompletion.PreparedInstallation, [],
                QueueCompleted: true, PreparedConsent: consent, CleanupAuthorityRetired: true);
            return receipt with { PreparedPublications = receipt.PreparedPublications.IsDefault ? [retired] : receipt.PreparedPublications.Add(retired) };
        }
        var recorded = receipt.OriginalPublications().SelectMany(p => p.Originals).Select(l => l.Revision).ToHashSet();
        var candidates = ApprovedOriginalLinks(archive, receipt, receipts, applicable, requireReadableDecisions: true);
        if (candidates.IsDefault) return null;
        var links = candidates.Where(l => !recorded.Contains(l.Revision)).ToImmutableArray();
        resolved = true;
        if (links.IsEmpty) return null;
        var batch = new GogOriginalPublication(applicable.Operation, GogOriginalCompletion.PreparedInstallation, links,
            QueueCompleted: true, PreparedConsent: consent);
        // The installation proof grants only these originals. Older predecessor consent and journals stay independent.
        return receipt with { PreparedPublications = receipt.PreparedPublications.IsDefault ? [batch] : receipt.PreparedPublications.Add(batch) };
    }

    private static bool ProvesOriginalCompletion(DownloadJob job, GogArchivePackageReceipt receipt, GogArchiveTarget target, Guid consent)
    {
        var publication = receipt.OriginalPublication!;
        var variant = new GogOriginalVariant(receipt.Platform, receipt.Language!, receipt.GroupId!);
        if (job.State != DownloadState.Completed || job.Reason != DownloadReason.None) return false;
        GogOriginalScope? scope;
        if (publication.Completion == GogOriginalCompletion.ArchiveOrder)
        {
            if (job.PublishedArchiveGeneration != receipt.GenerationId || job.ArchiveDownload is not { } order ||
                order.Target != target || order.CleanupConsent != consent || order.Product.Id != receipt.Assignment.ProductId ||
                order.Platform != variant.Platform || order.Language != variant.Language || order.GroupId != variant.Group ||
                order.ProviderRevision != receipt.PackageRevision || order.CleanupInstallation != receipt.InstallCleanup?.Operation)
                return false;
            scope = order.OriginalScope;
        }
        else if (publication.Completion == GogOriginalCompletion.QueuedDownload)
        {
            if (job.Kind != DownloadKind.OfflineInstaller || job.ArchiveDownload != null || job.Id != publication.Operation ||
                job.ArchiveTarget != target || job.ArchiveInstallConsent != consent || job.StoreGameId != receipt.Assignment.ProductId ||
                job.Revision != receipt.PackageRevision || job.PublishedArchiveGeneration != receipt.GenerationId) return false;
            scope = job.OriginalScope;
        }
        else
        {
            if (!job.HasArchiveInstallCompletion || job.Id != publication.Operation || job.ArchiveTarget != target ||
                job.ArchiveInstallConsent != consent || job.StoreGameId != receipt.Assignment.ProductId ||
                job.Revision != receipt.PackageRevision || job.Platform != GogInstallerArchive.GetPlatformName(receipt.Platform) ||
                job.InstalledArchiveGeneration != null && job.InstalledArchiveGeneration != receipt.GenerationId) return false;
            scope = job.OriginalScope;
        }
        return scope?.Operation == publication.Operation && publication.Originals.All(l =>
            scope.Claims.Any(claim => claim.Revision == l.Revision && claim.ProductId == receipt.Assignment.ProductId &&
                claim.Variant.Allows(variant)));
    }

    private static GogArchiveCleanupPreview ReadOriginalCleanupStatus(DownloadSettings settings,
        GogArchiveCleanupPreview preview, CancellationToken ct, bool reviewPairs = true)
    {
        var overview = preview.Overview;
        var rows = new List<GogOriginalCleanupStatus>();
        try
        {
            using var archive = Open(settings);
            using var lease = PresentationLease();
            if (lease == null || !MatchesOverview(archive, overview, ct))
                return preview with { Originals = [new("", "", "Protected", "Cleanup.Reason.ArchiveChanged")] };
            FileStream? PresentationLease()
            {
                // A just-closed window may still be releasing its selection probe.
                // Don't present a complete inventory as stale on that brief collision.
                for (var attempt = 0; ; attempt++)
                {
                    var held = archive.TryExistingLease(false, out var exists);
                    if (held != null || !exists || reviewPairs || attempt == 3) return held;
                    if (ct.WaitHandle.WaitOne(10 << attempt)) ct.ThrowIfCancellationRequested();
                }
            }

            var removedGenerations = overview.Receipts.Where(receipt => receipt.IsFullyRemoved &&
                overview.Manifest.Document?.Removal?.Receipt.GenerationId != receipt.GenerationId &&
                RemovedFilesStillAbsent(archive, receipt.SourceDirectory, receipt.Files.Select(file => file.RelativePath)))
                .Select(receipt => receipt.GenerationId).ToHashSet(StringComparer.Ordinal);
            var removedOriginals = JournaledOriginalRemovals(overview).Where(removed =>
                RemovedFilesStillAbsent(archive, removed.Key.Installer.Directory, removed.Files))
                .Select(removed => removed.Key).ToHashSet();
            var canRebind = settings.GogCleanupFileSystem != null &&
                settings.GogCleanupFileSystem == archive.Directory.ReadExtFileSystemBinding();
            var journalRows = preview.Rows.Select(row =>
            {
                if (row.Previous.Cleanup is not { Steps.IsEmpty: false } && row.Previous.RemovalHistory is not { UncertainParts.IsDefaultOrEmpty: false })
                    return row;
                var inspected = row.Previous.Cleanup?.Steps.Where(step => step.ReviewedStamp != null).ToDictionary(step => step.Index);
                var historical = row.Previous.Files.Where((part, index) => !part.RecordedFileIdentity.HasMode &&
                    inspected?.ContainsKey(index) != true).Select(part => part.RelativePath).ToHashSet(StringComparer.Ordinal);
                var presence = ObserveCleanupParts(archive, row.Previous.SourceDirectory, row.Previous.Files.Select((part, index) =>
                    (part.RelativePath, (LinuxFileSystemHelper.FileStamp?)(inspected?.GetValueOrDefault(index)?.ReviewedStamp ?? part.FileIdentity))),
                    canRebind, historical, row.Previous.Cleanup?.Workspace);
                return row with { Presence = presence };
            }).ToArray();
            preview = preview with { RemovedGenerations = removedGenerations, RemovedOriginals = removedOriginals, Rows = journalRows };
            foreach (var receipt in overview.Receipts)
                foreach (var original in receipt.RemovalHistory?.Originals ?? [])
                {
                    var uncertain = original.UncertainFiles.IsDefault ? [] : original.UncertainFiles;
                    var names = original.Files.Concat(uncertain).ToArray();
                    rows.Add(new(receipt.Assignment.ProductTitle ?? receipt.Assignment.ProductId, original.Installer.FileName,
                        original.IsComplete ? "Cleaned" : "Protected", original.IsComplete ? null : uncertain.IsEmpty
                            ? "Cleanup.Reason.RestoredReceipt" : "Cleanup.Step.Uncertain",
                        new(receipt.Assignment.ProductId, original.Installer), Files: names, RecordedRemovedFiles: original.Files)
                    {
                        RecordedUncertainFiles = uncertain,
                        Presence = ObserveCleanupParts(archive, original.Installer.Directory,
                            names.Select(name => (name, (LinuxFileSystemHelper.FileStamp?)null)), canRebind)
                    });
                }
            var decisions = ReadDecisions(archive, out var decisionStamp, out var authorityStamp);
            var active = decisions.Values.Where(d => d.CanAuthorize).ToDictionary(d => d.Revision);
            var sets = OriginalSets(archive, settings, overview, decisions, ct);
            // A retained veto is authority metadata, not an installer registration.
            if (!reviewPairs)
                sets.RemoveAll(set => set.Protection?.Kind == GogOriginalProtection.MissingBinding &&
                    set.Decision?.Kind == GogOriginalDecisionKind.Revoked);
            var setsByKey = sets.ToDictionary(set => set.Key);
            var represented = new HashSet<Guid>();
            var interruptedReviews = new HashSet<GogOriginalKey>();
            var superseded = overview.Receipts.SelectMany(r => r.Replaces).Select(p => p.GenerationId).ToHashSet(StringComparer.Ordinal);
            var protectedReplacements = CleanupProtectedReplacements(overview.Receipts);
            foreach (var receipt in overview.Receipts)
            foreach (var publication in receipt.OriginalPublications())
            foreach (var link in publication.Originals)
            {
                ct.ThrowIfCancellationRequested();
                var progress = link.Generation == null ? link.Progress : overview.Receipts.FirstOrDefault(r =>
                    r.GenerationId == link.Generation)?.Cleanup;
                var state = "Pending";
                string? reason = null;
                var key = new GogOriginalKey(receipt.Assignment.ProductId, link.Installer);
                var manual = publication.Completion == GogOriginalCompletion.ReviewedRemoval;
                if (manual && progress != null && !IsCompletedOriginalRemoval(progress, link))
                    interruptedReviews.Add(key);
                if (IsCompletedOriginalRemoval(progress, link)) state = "Cleaned";
                else if (link.Reviewed is { } evidence
                    ? !ReviewedEvidenceCurrent(evidence, decisions.GetValueOrDefault(key), overview,
                        settings.GogCleanupFileSystem != null && settings.GogCleanupFileSystem == archive.Directory.ReadExtFileSystemBinding())
                    : !active.ContainsKey(link.Revision) ||
                        progress?.Workspace == null &&
                        setsByKey.GetValueOrDefault(key)?.ApprovalStatus == GogOriginalApprovalStatus.ReconfirmationRequired)
                    reason = OriginalApprovalBlock(decisions.GetValueOrDefault(key), setsByKey.GetValueOrDefault(key));
                else if (!manual && !publication.AuthorizesCleanup(receipt, preview.Consent)) reason = "Cleanup.Reason.NoCurrentConsent";
                else if (receipt.Cleanup?.HasRemoval == true || superseded.Contains(receipt.GenerationId))
                    reason = "Cleanup.Block.Replacement";
                else if (manual && progress?.Steps.FirstOrDefault(step => step.State == GogArchiveCleanupStepState.Pending)
                    is { OriginalFile: { } pendingFile } &&
                    (progress.Workspace == null ? RemovedFilesStillAbsent(archive, key.Installer.Directory, [pendingFile]) :
                        progress.Workspace.Progress.Parts.Any(part => part.Name == pendingFile && part.State == RemovalStep.Deleting) &&
                        ObserveCleanupParts(archive, key.Installer.Directory, [(pendingFile, null)], canRebind,
                            workspace: progress.Workspace)[pendingFile] == GogCleanupPartPresence.Missing))
                    reason = "Cleanup.Step.Uncertain";
                else if (progress is { Block: not GogArchiveCleanupBlock.None }) reason = "Cleanup.Block." + progress.Block;
                else if (progress?.Steps.FirstOrDefault(s => s.State is not (GogArchiveCleanupStepState.Removed or
                    GogArchiveCleanupStepState.Pending)) is { } problem) reason = "Cleanup.Step." + problem.State;
                else if (progress != null && progress.Replacement != receipt.GenerationId ||
                    overview.Receipts.Count(r => r.OriginalPublications().Any(p => p.Originals.Any(l => l.Revision == link.Revision))) > 1 &&
                    progress == null) reason = "Cleanup.Reason.InvalidRelationship";
                else if (!manual && publication.Completion is not (GogOriginalCompletion.QueuedDownload or GogOriginalCompletion.PreparedInstallation) &&
                    receipt.InstallCleanup is { Completed: false }) reason = "Cleanup.Reason.AwaitingInstallation";
                // Failed checks can be retried under the same authorization. An uncertain unlink or
                // a different journal must stay protected even when the approval is still present.
                Guid? retry = !manual && state != "Cleaned" && active.ContainsKey(link.Revision) &&
                    (progress?.Workspace != null || setsByKey.GetValueOrDefault(key)?.ApprovalStatus != GogOriginalApprovalStatus.ReconfirmationRequired) &&
                    publication.AuthorizesCleanup(receipt, preview.Consent) &&
                    !superseded.Contains(receipt.GenerationId) && receipt.Cleanup?.HasRemoval != true &&
                    (publication.Completion is GogOriginalCompletion.QueuedDownload or GogOriginalCompletion.PreparedInstallation ||
                        receipt.InstallCleanup?.Completed != false) &&
                    (progress == null ? reason == null : progress.OriginalRevision == link.Revision &&
                        progress.Replacement == receipt.GenerationId && progress.JobId == publication.Operation &&
                        progress.Steps.All(s => s.State != GogArchiveCleanupStepState.Uncertain)) ? link.Revision : null;
                var files = link.Generation == null
                    ? (link.Reviewed?.Parts ?? decisions.GetValueOrDefault(key)?.Parts ?? []).Select(part => part.Name)
                        .Concat(progress?.Steps.Select(s => s.OriginalFile).OfType<string>() ?? []).Distinct(StringComparer.Ordinal).ToArray()
                    : null;
                var status = new GogOriginalCleanupStatus(receipt.Assignment.ProductTitle ?? receipt.Assignment.ProductId,
                    link.Installer.FileName, reason == null || reason == "Cleanup.Reason.AwaitingInstallation" ? state : "Protected",
                    reason, key, link.Generation, retry, files, progress);
                if (progress != null && files != null)
                {
                    var decision = decisions.GetValueOrDefault(key);
                    var parts = link.Reviewed?.Parts ?? (decision?.Revision == link.Revision ? decision.Parts : []);
                    status = status with { Presence = ObserveCleanupParts(archive, key.Installer.Directory, files.Select(name =>
                        (name, parts.FirstOrDefault(part => part.Name == name)?.Stamp)), canRebind, workspace: progress.Workspace) };
                }
                rows.Add(status);
                represented.Add(link.Revision);
            }
            var journaledKeys = rows.Select(row => row.Key).OfType<GogOriginalKey>().ToHashSet();
            foreach (var set in sets.Where(set => set.Decision is { } decision && !represented.Contains(decision.Revision) &&
                (decision.Kind == GogOriginalDecisionKind.Approved ||
                    decision.Kind == GogOriginalDecisionKind.Revoked && !journaledKeys.Contains(set.Key))))
            {
                var reason = !set.Approved ? OriginalApprovalBlock(set.Decision, set) :
                    preview.Consent == null ? "Cleanup.Reason.NoCurrentConsent" : null;
                rows.Add(new(set.Title, set.Key.Installer.FileName, reason == null ? "Waiting" : "Protected", reason,
                    set.Key, set.Generation));
            }
            var products = sets.Where(set => !set.Protected).Select(set => set.Key.ProductId).ToHashSet(StringComparer.Ordinal);
            var replacements = new List<GogArchivePackageReceipt>();
            foreach (var receipt in overview.Receipts.Where(receipt =>
                products.Contains(receipt.Assignment.ProductId) && !superseded.Contains(receipt.GenerationId) &&
                receipt is { Evidence: GogArchiveReceiptEvidence.Provider, Management: GogArchiveManagement.Confirmed,
                    Origin: GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted, GroupId.Length: > 0 } &&
                receipt.Cleanup?.HasRemoval != true &&
                !HasRelevantCleanupIssue(overview, receipt.SourceDirectory, receipt.Assignment.RelativePath)))
            {
                ct.ThrowIfCancellationRequested();
                using var source = OpenCleanupSource(archive, receipt, canRebind: false);
                if (source != null && MatchFiles(source, receipt, canRebind: false)) replacements.Add(receipt);
            }
            var reviewed = sets.Where(set => (reviewPairs || interruptedReviews.Contains(set.Key)) &&
                    !removedOriginals.Contains(set.Key))
                .Select(set => BuildReviewedRemoval(archive, settings, overview, overview.Receipts, superseded, protectedReplacements, set))
                .OfType<GogArchiveManualCleanupRow>().ToArray();
            var approvedKeys = sets.Where(set => set.Decision?.Kind == GogOriginalDecisionKind.Approved)
                .Select(set => set.Key).ToHashSet();
            var presence = ReadInstallerPresence(archive, overview, sets, removedOriginals, removedGenerations, canRebind, ct);
            if (!MatchesOverview(archive, overview, ct) || archive.Directory.ObserveFile(OriginalsFile) != decisionStamp ||
                archive.Directory.ObserveFile(OriginalAuthorityFile) != authorityStamp)
                return preview with { RemovedGenerations = new HashSet<string>(), RemovedOriginals = new HashSet<GogOriginalKey>(),
                    Originals = [new("", "", "Protected", "Cleanup.Reason.ArchiveChanged")] };
            archive.VerifyLease();
            return preview with { Originals = rows, OriginalSets = sets, VerifiedReplacementOptions = replacements, InstallerPresence = presence,
                ManualRows = [.. reviewed, .. preview.ManualRows.Where(row =>
                    !approvedKeys.Contains(new(row.Assignment.ProductId, row.Installer)) &&
                    !removedOriginals.Contains(new(row.Assignment.ProductId, row.Installer)))] };
        }
        catch (InvalidDataException)
        { return preview with { Originals = [new("", "", "Protected", "Original.DocumentInvalid")] }; }
        catch (GogArchiveVolumeException ex) when (ex.Reason == DownloadReason.ArchiveVolumeDifferent)
        { return preview with { Originals = [new("", "", "Protected", "Cleanup.VolumeBindingMismatch")] }; }
        catch (Exception ex) when (IsFileError(ex))
        { return preview with { Originals = [new("", "", "Protected", "Original.Error")] }; }
    }

    private static string OriginalApprovalBlock(GogOriginalDecision? decision, GogOriginalSet? set) => decision?.Kind switch
    {
        null => "Original.NoAuthority",
        GogOriginalDecisionKind.Revoked => "Original.Revoked",
        GogOriginalDecisionKind.Approved when set?.ApprovalStatus == GogOriginalApprovalStatus.ReconfirmationRequired ||
            set == null && !decision.HasRecordedModes => "Original.ReconfirmationRequired",
        _ => "Original.Changed"
    };

    private static IEnumerable<(GogOriginalKey Key, IReadOnlyList<string> Files)> JournaledOriginalRemovals(GogArchiveOverview overview) =>
        JournaledOriginalRemovals(overview.Receipts);

    private static IEnumerable<(GogOriginalKey Key, IReadOnlyList<string> Files)> JournaledOriginalRemovals(
        IEnumerable<GogArchivePackageReceipt> receipts) =>
        receipts.SelectMany(receipt => receipt.OriginalPublications().SelectMany(publication => publication.Originals)
            .Where(link => link.Generation == null && IsCompletedOriginalRemoval(link.Progress, link))
            .Select(link => (new GogOriginalKey(receipt.Assignment.ProductId, link.Installer),
                (IReadOnlyList<string>)link.Progress!.Steps.Select(step => step.OriginalFile!).ToArray()))
            .Concat((receipt.RemovalHistory?.Originals ?? []).Where(original => original.IsComplete)
                .Select(original => (new GogOriginalKey(receipt.Assignment.ProductId, original.Installer),
                    (IReadOnlyList<string>)original.Files))));

    private static bool RemovedFilesStillAbsent(Archive archive, string directory, IEnumerable<string> names)
    {
        try
        {
            using var source = archive.OpenDirectory(directory);
            return source == null || names.All(name => source.ReadEntry(name, out _) == null);
        }
        catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException) { return false; }
    }

    private static bool SameOriginalPayload(ImmutableArray<GogOriginalPart> parts, GogArchivePackageReceipt replacement) =>
        parts.Select(p => (p.Stamp.Size, p.Sha256!.ToUpperInvariant())).Order()
            .SequenceEqual(replacement.Files.Select(f => (f.Size, f.Sha256.ToUpperInvariant())).Order());

    private static bool HasSeparateOriginalFiles(ImmutableArray<GogOriginalPart> parts,
        GogArchivePackageReceipt replacement, bool canRebind) =>
        parts.All(part => replacement.Files.All(file => !SameCleanupEntry(part.Stamp.Identity, file.FileIdentity.Identity, canRebind)));
}
