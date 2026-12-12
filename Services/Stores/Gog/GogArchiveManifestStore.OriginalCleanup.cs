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

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private async Task RunOriginalReplacementsAsync(Archive archive, DownloadSettings settings, GogArchiveOverview overview,
        GogArchivePackageReceipt[] receipts, IReadOnlyList<DownloadJob> jobs, Guid consent, string? retry, byte[] buffer,
        Action<string> trackDirectory, bool canRebind, Func<string, HeldCleanupReplacement, Task> cleanRecordedPredecessors,
        Action<GogArchivePackageReceipt> save, Action current, Action snapshot, Action requested, CancellationToken ct)
    {
        var target = GogArchiveTarget.Capture(settings);
        foreach (var job in jobs.Where(j => j.HasPreparedOriginalCompletion && j.ArchiveTarget == target &&
            j.PreparedOriginals!.Consent == consent))
        {
            current();
            if (RecordPreparedOriginals(archive, overview, receipts, job, consent) is { } updated)
                save(updated);
        }
        Dictionary<GogOriginalKey, GogOriginalDecision> decisions;
        LinuxFileSystemHelper.FileStamp? authority;
        try { decisions = ReadDecisions(archive, out authority); }
        catch (Exception ex) when (ex is InvalidDataException || IsFileError(ex) && ex is not GogArchiveVolumeException) { return; }
        var marker = archive.Directory.ObserveFile(GogArchiveVolume.MarkerName);
        if (authority == null || marker == null) return;
        var fileSystem = archive.Directory.ReadExtFileSystemBinding();
        var superseded = receipts.SelectMany(r => r.Replaces).Select(p => p.GenerationId).ToHashSet(StringComparer.Ordinal);
        var eligible = new List<(string Generation, GogOriginalPublication Publication)>();
        foreach (var published in receipts)
        {
            current();
            var receipt = published;
            if (receipt.Cleanup?.HasRemoval == true || superseded.Contains(receipt.GenerationId)) continue;
            foreach (var batch in receipt.OriginalPublications())
            {
                var publication = batch;
                if ((publication.PreparedConsent ?? receipt.CleanupConsent) != consent) continue;
                if (publication.Completion is not (GogOriginalCompletion.QueuedDownload or GogOriginalCompletion.PreparedInstallation) &&
                    receipt.InstallCleanup is { Completed: false }) continue;
                if (publication.Completion == GogOriginalCompletion.ReappliedDlc && receipt.InstallCleanup?.Completed != true) continue;
                if (publication.Completion is not (GogOriginalCompletion.DirectInstallation or GogOriginalCompletion.ReappliedDlc) &&
                    !publication.QueueCompleted)
                {
                    if (!jobs.Any(job => ProvesOriginalCompletion(job, receipt, target, consent))) continue;
                    publication = publication with { QueueCompleted = true };
                    save(receipt = receipt.WithOriginalPublication(publication));
                }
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
            foreach (var entry in group.SelectMany(e => e.Publication.Originals.Select(link => (e.Publication.Operation, Link: link))))
            {
                var original = entry.Link;
                var publication = receipt.OriginalPublications().First(p => p.Operation == entry.Operation);
                if (retry != null && retry != original.Generation && retry != original.Revision.ToString("N")) continue;
                var key = new GogOriginalKey(receipt.Assignment.ProductId, original.Installer);
                if (!decisions.TryGetValue(key, out var decision) || decision.Kind != GogOriginalDecisionKind.Approved ||
                    decision.Revision != original.Revision || decision.Generation != original.Generation || decision.Variant != variant)
                    continue;
                var previous = receipts.FirstOrDefault(r => r.GenerationId == original.Generation);
                if (original.Generation != null && (previous?.Origin != GogArchiveReceiptOrigin.Adopted ||
                    previous.SourceDirectory != key.Installer.Directory || !SameBinding(previous.Assignment, receipt.Assignment))) continue;
                var progress = previous?.Cleanup ?? original.Progress;
                if (progress is { OriginalRevision: null, OriginalApproved: false, Steps.IsEmpty: true } &&
                    progress.Replacement == receipt.GenerationId && progress.Consent == consent) progress = null;
                if (progress != null && (progress.Replacement != receipt.GenerationId || progress.Consent != consent ||
                    progress.OriginalRevision != decision.Revision || progress.JobId != publication.Operation)) continue;
                // Several publications may have captured the same permission. A started journal pins exactly one.
                if (started[original.Revision].Any(g => g != receipt.GenerationId) ||
                    byRevision[original.Revision].Count() > 1 && progress == null) continue;
                var parts = previous == null ? decision.LocalParts :
                    previous.Files.Select(f => new GogOriginalPart(f.RelativePath, f.FileIdentity, f.Sha256)).ToImmutableArray();
                if (parts.IsDefaultOrEmpty || parts.Length != original.FileCount ||
                    progress?.Steps.Any(s => s.Index >= parts.Length || previous == null && s.OriginalFile != parts[s.Index].Name) == true ||
                    progress != null && (progress.Steps.Length == parts.Length && progress.Steps.All(s => s.State == GogArchiveCleanupStepState.Removed) ||
                        progress.Steps.Any(s => s.State == GogArchiveCleanupStepState.Uncertain))) continue;
                progress ??= new(publication.Operation, receipt.GenerationId, consent, false, [], OriginalRevision: decision.Revision);
                var held = new Dictionary<int, (LinuxFileSystemHelper.FileStamp Stamp, FileStream Input)>();
                try
                {
                    current();
                    if (!CurrentAuthority()) continue;
                    using var dir = archive.OpenDirectory(key.Installer.Directory);
                    if (dir == null || !HasApprovedBinding(dir)) { Block(GogArchiveCleanupBlock.Binding); continue; }
                    if (SameOriginalPayload(parts, receipt)) { Block(GogArchiveCleanupBlock.Identical); continue; }
                    var indices = Enumerable.Range(0, parts.Length).Where(i => !WasRemoved(i))
                        .OrderBy(i => parts[i].Name == key.Installer.FileName).ToArray();
                    var missing = indices.Where(i => dir.ObserveFile(parts[i].Name) == null).ToArray();
                    if (missing.Length > 0)
                    {
                        foreach (var i in missing) Step(i, progress.Steps.Any(s => s.Index == i && s.State == GogArchiveCleanupStepState.Pending)
                            ? GogArchiveCleanupStepState.Uncertain : GogArchiveCleanupStepState.Missing);
                        continue;
                    }
                    if (!MembershipCurrent(dir)) { Block(GogArchiveCleanupBlock.Parts); continue; }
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
                        if (!StringComparer.OrdinalIgnoreCase.Equals(digest?.Sha256, part.Sha256) || dir.ObserveOpenedFile(input) != stamp)
                        { Block(GogArchiveCleanupBlock.Checksum); break; }
                        checkedCount++;
                        checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupFileChecked, FromDirectory(key.Installer.Directory, part.Name));
                    }
                    if (checkedCount != indices.Length) continue;
                    if (!await replacement.VerifyAsync(buffer, current, requested, checkpoint, ct).ConfigureAwait(false))
                    { Block(GogArchiveCleanupBlock.Replacement); continue; }
                    foreach (var i in indices)
                    {
                        current();
                        if (!StillAuthorized()) break;
                        var file = held[i];
                        var reason = GogArchiveCleanupFailure.None;
                        var result = RemoveCheckedCleanupFile(archive, dir, key.Installer.Directory, parts[i].Name, file.Input,
                            file.Stamp, () => Step(i, GogArchiveCleanupStepState.Pending),
                            () => StillAuthorized() ? null : GogArchiveCleanupStepState.Changed,
                            failure => { reason = failure; return GogArchiveCleanupStepState.Failed; },
                            () => trackDirectory(key.Installer.Directory));
                        Step(i, result, reason);
                        checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupResultSaved, FromDirectory(key.Installer.Directory, parts[i].Name));
                        if (result != GogArchiveCleanupStepState.Removed) break;
                    }
                    if (previous != null) TryRemoveCleanedGenerationDirectory(archive, previous, dir, canRebind);

                    bool StillAuthorized()
                    {
                        current();
                        snapshot();
                        if (!CurrentAuthority()) return false;
                        if (!replacement.IsCurrent()) { Block(GogArchiveCleanupBlock.Replacement); return false; }
                        if (archive.FindDirectory(key.Installer.Directory) != dir.Identity || !MembershipCurrent(dir) ||
                            held.Any(entry => !WasRemoved(entry.Key) && (dir.ObserveOpenedFile(entry.Value.Input) != entry.Value.Stamp ||
                                dir.ObserveFile(parts[entry.Key].Name) != entry.Value.Stamp)))
                        { Block(GogArchiveCleanupBlock.Source); return false; }
                        return true;
                    }
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not (CleanupStateException or GogArchiveVolumeException))
                {
                    current();
                    Block(GogArchiveCleanupBlock.Unreadable);
                }
                finally { foreach (var file in held.Values) file.Input.Dispose(); }

                bool WasRemoved(int index) => progress.Steps.Any(s => s.Index == index && s.State == GogArchiveCleanupStepState.Removed);

                bool CurrentAuthority() => archive.Directory.ObserveFile(OriginalsFile) == authority &&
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
                        !IncludesInstaller(overview.Manifest.Assignments, assignment, key.Installer.Directory, names) ||
                        overview.Manifest.IgnoredImports.Any(i => SameDirectory(i.Directory) && i.Files.Any(names.Contains)) ||
                        overview.Manifest.Assignments.SelectMany(a => a.BoundInstallers).Any(r => r != key.Installer &&
                            SameDirectory(r.Directory) && names.Contains(r.FileName)) ||
                        receipts.Any(r => r.GenerationId != previous?.GenerationId && SameDirectory(r.SourceDirectory) &&
                            r.Files.Any(f => names.Contains(f.RelativePath)))) return false;
                    var proven = ProvenOriginalVariant(previous, receipts.Where(r => r.Assignment.ProductId == key.ProductId && !r.IsFullyRemoved).ToArray());
                    var fingerprintParts = previous == null ? parts.Select(p => p with { Sha256 = null }) : parts;
                    return OriginalFingerprint(archive.Id, fileSystem, marker.Value, dir.Identity, key, assignment,
                        original.Generation, proven, fingerprintParts) == decision.Fingerprint;
                    bool SameDirectory(string path) => StringComparer.OrdinalIgnoreCase.Equals(path, key.Installer.Directory);
                }

                void Step(int index, GogArchiveCleanupStepState state, GogArchiveCleanupFailure failure = GogArchiveCleanupFailure.None)
                {
                    Persist(progress with { Block = GogArchiveCleanupBlock.None,
                        Steps = [.. progress.Steps.Where(s => s.Index != index), new(index, state, failure, previous == null ? parts[index].Name : null)] });
                }

                void Block(GogArchiveCleanupBlock reason)
                {
                    if (progress.Block != reason) Persist(progress with { Block = reason });
                }

                void Persist(GogArchiveCleanupProgress updated)
                {
                    progress = updated;
                    if (previous != null) save(previous = previous with { Cleanup = progress });
                    else
                    {
                        publication = publication with { Originals = publication.Originals.Select(l =>
                            l.Revision == original.Revision ? l with { Progress = progress } : l).ToImmutableArray() };
                        save(receipt = receipt.WithOriginalPublication(publication));
                    }
                }
            }
            await cleanRecordedPredecessors(receipt.GenerationId, replacement).ConfigureAwait(false);
        }
    }

    private static GogArchivePackageReceipt? RecordPreparedOriginals(Archive archive, GogArchiveOverview overview,
        GogArchivePackageReceipt[] receipts, DownloadJob job, Guid consent)
    {
        var prepared = job.PreparedOriginals!;
        var matches = receipts.Where(r => prepared.Generation != null
            ? r.GenerationId == prepared.Generation && r.VerifiedUtc == prepared.VerifiedUtc
            : r.PreparedByInstallation == prepared.Scope.Operation).Take(2).ToArray();
        if (matches is not [var receipt] || !IsManagedPublishedGeneration(receipt) || receipt.Evidence != GogArchiveReceiptEvidence.Provider ||
            receipt.Cleanup != null || receipt.Assignment.ProductId != job.StoreGameId || receipt.PackageRevision != job.Revision ||
            GogInstallerArchive.GetPlatformName(receipt.Platform) != job.Platform ||
            job.PayloadRevision != receipt.PackageRevision && job.PayloadRevision != receipt.PayloadRevision ||
            receipt.GroupId is not { } group || receipt.Language is not { } language ||
            prepared.Scope.For(receipt.Assignment.ProductId, new(receipt.Platform, language, group)) is not { } applicable ||
            !IsCurrentReceiptAssignment(archive, overview.Manifest, receipt) ||
            receipt.OriginalPublications().Any(p => p.Operation == prepared.Scope.Operation) ||
            receipts.Any(r => r.Replaces.Any(link => link.GenerationId == receipt.GenerationId) ||
                r.GenerationId != receipt.GenerationId && r.Origin == GogArchiveReceiptOrigin.Downloaded &&
                r.Assignment.ProductId == receipt.Assignment.ProductId && r.Platform == receipt.Platform &&
                r.Language == language && r.GroupId == group && ByteEvidence(r).SequenceEqual(ByteEvidence(receipt)))) return null;
        var recorded = receipt.OriginalPublications().SelectMany(p => p.Originals).Select(l => l.Revision).ToHashSet();
        var links = ApprovedOriginalLinks(archive, receipt, receipts, applicable).Where(l => !recorded.Contains(l.Revision)).ToImmutableArray();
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
                job.ArchiveInstallConsent != consent || job.StoreGameId != receipt.Assignment.ProductId &&
                job.StoreGameId != receipt.Assignment.BaseProductId) return false;
            scope = job.OriginalScope;
        }
        return scope?.Operation == publication.Operation && publication.Originals.All(l =>
            scope.Claims.Contains(new(l.Revision, receipt.Assignment.ProductId, variant)));
    }

    private static (IReadOnlyList<GogOriginalCleanupStatus> Status, IReadOnlyList<GogOriginalSet> Sets,
        IReadOnlyList<GogArchivePackageReceipt> Replacements) ReadOriginalCleanupStatus(DownloadSettings settings,
        GogArchiveCleanupPreview preview, CancellationToken ct)
    {
        var overview = preview.Overview;
        var rows = new List<GogOriginalCleanupStatus>();
        try
        {
            using var archive = Open(settings);
            using var lease = archive.TryExistingLease(false, out _);
            if (lease == null || !MatchesOverview(archive, overview, ct))
                return ([new("", "", "Protected", "Cleanup.Reason.ArchiveChanged")], [], []);
            var decisions = ReadDecisions(archive, out _);
            var active = decisions.Values.Where(d => d.Kind == GogOriginalDecisionKind.Approved).ToDictionary(d => d.Revision);
            var sets = OriginalSets(archive, settings, overview, decisions, ct);
            var represented = new HashSet<Guid>();
            var superseded = overview.Receipts.SelectMany(r => r.Replaces).Select(p => p.GenerationId).ToHashSet(StringComparer.Ordinal);
            foreach (var receipt in overview.Receipts)
            foreach (var publication in receipt.OriginalPublications())
            foreach (var link in publication.Originals)
            {
                ct.ThrowIfCancellationRequested();
                var progress = link.Generation == null ? link.Progress : overview.Receipts.FirstOrDefault(r =>
                    r.GenerationId == link.Generation)?.Cleanup;
                var state = "Pending";
                string? reason = null;
                if (progress?.OriginalRevision == link.Revision && progress.Steps.Length == link.FileCount &&
                    progress.Steps.All(s => s.State == GogArchiveCleanupStepState.Removed)) state = "Cleaned";
                else if (!active.ContainsKey(link.Revision)) reason = "Original.NoAuthority";
                else if ((publication.PreparedConsent ?? receipt.CleanupConsent) != preview.Consent) reason = "Cleanup.Reason.NoCurrentConsent";
                else if (receipt.Cleanup?.HasRemoval == true || superseded.Contains(receipt.GenerationId))
                    reason = "Cleanup.Block.Replacement";
                else if (progress is { Block: not GogArchiveCleanupBlock.None }) reason = "Cleanup.Block." + progress.Block;
                else if (progress?.Steps.FirstOrDefault(s => s.State is not (GogArchiveCleanupStepState.Removed or
                    GogArchiveCleanupStepState.Pending)) is { } problem) reason = "Cleanup.Step." + problem.State;
                else if (progress != null && progress.Replacement != receipt.GenerationId ||
                    overview.Receipts.Count(r => r.OriginalPublications().Any(p => p.Originals.Any(l => l.Revision == link.Revision))) > 1 &&
                    progress == null) reason = "Cleanup.Reason.InvalidRelationship";
                else if (publication.Completion is not (GogOriginalCompletion.QueuedDownload or GogOriginalCompletion.PreparedInstallation) &&
                    receipt.InstallCleanup is { Completed: false }) reason = "Cleanup.Reason.AwaitingInstallation";
                var key = new GogOriginalKey(receipt.Assignment.ProductId, link.Installer);
                // Failed checks can be retried under the same authorization. An uncertain unlink or
                // a different journal must stay protected even when the approval is still present.
                Guid? retry = state != "Cleaned" && active.ContainsKey(link.Revision) &&
                    (publication.PreparedConsent ?? receipt.CleanupConsent) == preview.Consent &&
                    !superseded.Contains(receipt.GenerationId) && receipt.Cleanup?.HasRemoval != true &&
                    (publication.Completion is GogOriginalCompletion.QueuedDownload or GogOriginalCompletion.PreparedInstallation ||
                        receipt.InstallCleanup?.Completed != false) &&
                    (progress == null ? reason == null : progress.OriginalRevision == link.Revision &&
                        progress.Replacement == receipt.GenerationId && progress.JobId == publication.Operation &&
                        progress.Steps.All(s => s.State != GogArchiveCleanupStepState.Uncertain)) ? link.Revision : null;
                var files = link.Generation == null
                    ? decisions.GetValueOrDefault(key)?.LocalParts.Select(part => part.Name)
                        .Concat(progress?.Steps.Select(s => s.OriginalFile).OfType<string>() ?? []).Distinct(StringComparer.Ordinal).ToArray()
                    : null;
                rows.Add(new(receipt.Assignment.ProductTitle ?? receipt.Assignment.ProductId, link.Installer.FileName,
                    reason == null || reason == "Cleanup.Reason.AwaitingInstallation" ? state : "Protected", reason, key, link.Generation, retry, files, progress));
                represented.Add(link.Revision);
            }
            foreach (var set in sets.Where(set => set.Decision?.Kind == GogOriginalDecisionKind.Approved &&
                !represented.Contains(set.Decision.Revision)))
            {
                var reason = !set.Approved ? "Cleanup.Block.Binding" : preview.Consent == null ? "Cleanup.Reason.NoCurrentConsent" : null;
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
            archive.VerifyLease();
            return (rows, sets, replacements);
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException)
        { return ([new("", "", "Protected", "Original.NoAuthority")], [], []); }
    }

    private static bool SameOriginalPayload(ImmutableArray<GogOriginalPart> parts, GogArchivePackageReceipt replacement) =>
        parts.Select(p => (p.Stamp.Size, p.Sha256!.ToUpperInvariant())).Order()
            .SequenceEqual(replacement.Files.Select(f => (f.Size, f.Sha256.ToUpperInvariant())).Order());
}
