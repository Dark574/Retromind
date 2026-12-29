using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.Stores.Gog.GogArchiveCleanupRules;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal Task<GogArchiveCleanupRun> FinishCompletedRemovalsAsync(DownloadSettings selection,
        IReadOnlyCollection<string> products, Func<bool> current, CancellationToken ct = default, Guid? expectedRetirement = null) => Task.Run(() =>
    {
        if (archiveUse == null || reserveCleanup == null || products.Count == 0 || !current())
            return GogArchiveCleanupRun.Protected;
        try
        {
            using var archive = Open(selection);
            if (selection.GogCleanupFileSystem != null && selection.GogCleanupFileSystem != archive.Directory.ReadExtFileSystemBinding())
                return GogArchiveCleanupRun.VolumeUnavailable;
            using var lease = archive.TryExistingLease(exclusive: true, out var exists);
            if (lease == null) return exists ? GogArchiveCleanupRun.Busy : GogArchiveCleanupRun.Protected;
            var manifest = Read(archive, verifyDirectories: false, showRemoval: true);
            if (manifest.Status != GogArchiveManifestStatus.Ready) return GogArchiveCleanupRun.Protected;
            if (expectedRetirement != null && manifest.Document?.Removal?.Progress.Operation != expectedRetirement)
                return GogArchiveCleanupRun.Protected;
            if (manifest.Document?.Removal is { } journal)
            {
                if (!IsCompletedRetirement(journal) || !products.Contains(journal.Product))
                    return GogArchiveCleanupRun.Protected;
                if (!ResumeCompletedRetirement(selection, archive, journal, current, ct)) return GogArchiveCleanupRun.Busy;
                manifest = Read(archive, verifyDirectories: false);
            }
            var paths = manifest.Assignments.Where(a => products.Contains(a.ProductId)).Select(a => a.RelativePath).Distinct().ToArray();
            if (paths.Length == 0) return GogArchiveCleanupRun.Finished;
            var overview = ReadOverview(archive, ct, false, localDirectories: path => paths.Any(p => Overlaps(p, path)));
            if (overview.Manifest.Status != GogArchiveManifestStatus.Ready || !MatchesOverview(archive, overview, ct))
                return GogArchiveCleanupRun.Protected;
            var observations = new Dictionary<string, GogArchiveDirectoryObservation>(overview.Directories, StringComparer.Ordinal);
            var folders = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                CompactCompletedRemovals(selection, archive, overview with { Directories = observations }, observations,
                    products.ToHashSet(StringComparer.Ordinal), current, folders, ct);
            }
            finally { RecordArchiveCheckChanges(selection, archive, folders); }
            return GogArchiveCleanupRun.Finished;
        }
        catch (GogArchiveVolumeException) { return GogArchiveCleanupRun.VolumeUnavailable; }
        catch (InvalidDataException) { return GogArchiveCleanupRun.Protected; }
        catch (Exception ex) when (IsFileError(ex)) { return GogArchiveCleanupRun.PersistenceFailed; }
    }, ct);

    // The full journal is authoritative until every part and the workspace have
    // been durably settled. A missing file by itself never proves completion.
    private static bool CompletedRemoval(GogArchivePackageReceipt receipt) =>
        receipt.IsFullyRemoved && receipt.Pending == null &&
        (receipt.RemovalHistory is { UncertainParts.IsDefaultOrEmpty: true } ||
            receipt.Cleanup is { Block: GogArchiveCleanupBlock.None } cleanup &&
            cleanup.Steps.All(s => s.State == GogArchiveCleanupStepState.Removed && s.Failure == GogArchiveCleanupFailure.None));

    private static bool UnsettledPublication(GogArchivePackageReceipt receipt) => receipt.Pending != null;

    private static bool UnsettledRemoval(GogArchivePackageReceipt receipt) => !CompletedRemoval(receipt) &&
        (receipt.HasRemoval || receipt.Cleanup is { Steps.IsEmpty: false } or { Block: not GogArchiveCleanupBlock.None });

    private static bool CanReleaseHistoricalBindings(Archive archive, GogArchiveOverview overview, CancellationToken ct)
    {
        var all = overview.CompleteScope ? overview : ReadOverview(archive, ct, false);
        return all.Manifest.Status == GogArchiveManifestStatus.Ready && all.ManifestStamp == overview.ManifestStamp && all.Issues.Count == 0;
    }

    private static GogArchivePackageReceipt DetachCompletedPredecessor(GogArchivePackageReceipt receipt, string generation) =>
        receipt.Replacement?.Previous.GenerationId == generation ? receipt with { Replacement = null } : receipt;

    // Reuse the overview taken for the actual cleanup. Only products touched by
    // the operation are candidates, including their previously completed ancestors.
    private void CompactCompletedRemovals(DownloadSettings selection, Archive archive, GogArchiveOverview overview,
        Dictionary<string, GogArchiveDirectoryObservation> observations, IReadOnlySet<string> products,
        Func<bool> current, HashSet<string> changedFolders, CancellationToken ct)
    {
        if (archiveUse == null || reserveCleanup == null || products.Count == 0 || overview.Manifest.Document?.Removal != null)
            return;
        var receipts = overview.Receipts.ToDictionary(r => r.GenerationId, StringComparer.Ordinal);
        var groups = receipts.Values.ToLookup(r => r.Assignment.ProductId, StringComparer.Ordinal);
        var protectedReplacements = CleanupProtectedReplacements(receipts.Values);
        var activeReferences = IndexFiles(overview with { Receipts = receipts.Values.Where(r => !r.IsFullyRemoved).ToArray() });
        var incoming = receipts.Values.SelectMany(r => r.Replaces.Select(p => p.GenerationId)
            .Concat(r.Cleanup == null ? [] : [r.Cleanup.Replacement])
            .Select(generation => (Generation: generation, Product: r.Assignment.ProductId))).ToLookup(r => r.Generation);
        bool? canEditManifest = null;
        var decisionStamp = archive.Directory.ObserveFile(SuppressionsFile);
        foreach (var candidate in products.SelectMany(product => groups[product]).Where(CompletedRemoval)
            .OrderBy(r => r.VerifiedUtc))
        {
            ct.ThrowIfCancellationRequested();
            if (!current()) return;
            if (!receipts.TryGetValue(candidate.GenerationId, out var receipt)) continue;
            var id = receipt.GenerationId;
            var product = receipt.Assignment.ProductId;
            var folder = receipt.Assignment.RelativePath;
            var scope = new[] { folder };
            if (protectedReplacements.Contains(id) || UnsettledPublication(receipt) ||
                HasRelevantCleanupIssue(overview, receipt.SourceDirectory, folder) ||
                receipt.Replaces.Any(p => !receipts.TryGetValue(p.GenerationId, out var previous) || !CompletedRemoval(previous)))
                continue;
            var peers = groups[product].Select(r => receipts.GetValueOrDefault(r.GenerationId)).OfType<GogArchivePackageReceipt>()
                .Where(r => r.GenerationId != id).ToArray();
            var references = peers.Where(r => r.Replacement?.Previous.GenerationId == id).ToArray();
            if (references.Any(r => r.Replacement!.Previous != GogArchivePredecessor.From(receipt) || !r.IsReplacementFor(receipt) || r.Pending != null || UnsettledRemoval(r)) ||
                peers.Any(r => r.Cleanup?.Replacement == id && UnsettledRemoval(r)) || incoming[id].Any(r => r.Product != product)) continue;
            var parts = receipt.Files.Select(p => p.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var key = Key(receipt);
            var replacementReceipt = receipt.Cleanup is { } completedCleanup &&
                receipts.GetValueOrDefault(completedCleanup.Replacement) is { } publication &&
                publication.Replacement?.Operation == completedCleanup.JobId ? publication : null;
            var usage = replacementReceipt != null ? PublicationRemovalPlan(archive, receipt) : null;
            using var reservation = reserveCleanup(key, [], replacementReceipt, usage);
            if (reservation == null) continue;
            if (usage == null && archiveUse(key) != ArchiveUse.None) continue;
            RequireCurrent();
            if (!RemovedFilesStillAbsent(archive, receipt.SourceDirectory, parts)) continue;
            var sourceDirectory = archive.FindDirectory(receipt.SourceDirectory);
            if (sourceDirectory == null && !CanHaveRemovedGenerationDirectory(receipt)) continue;
            if (receipt.SourceIdentity is { } source && sourceDirectory is { } found &&
                !ArchiveFileEvidence.SameEntry(source, found, selection.GogCleanupFileSystem != null &&
                    selection.GogCleanupFileSystem == overview.CheckBinding?.FileSystem ? ArchiveBinding.ConfirmedFileSystem : ArchiveBinding.Exact))
                continue;
            if (usage != null && (finishRemoval?.Invoke(usage) == false || archiveUse(key) != ArchiveUse.None)) continue;

            var canRetire =
                references.All(r => !UnsettledPublication(r) && archiveUse(Key(r)) == ArchiveUse.None) &&
                !receipt.Files.Any(f => activeReferences.ActivePathClaimedByAnother(id,
                    FromDirectory(receipt.SourceDirectory, f.RelativePath))) &&
                !peers.Any(r => r.Cleanup?.Replacement == id && !CompletedRemoval(r));
            if (!canRetire)
            {
                // A remaining reference may still require the generation's exact
                // identity and removed part indices. Reuse the restore representation,
                // which carries no executable permission or unfinished step.
                if (receipt.RemovalHistory == null)
                    Save(WithoutCleanupAuthority(receipt) with { SourceIdentity = null });
                continue;
            }
            // Detach only the exact settled edge, never elect another predecessor
            // or remove unrelated publication/completion authority.
            foreach (var related in references)
                Save(DetachCompletedPredecessor(related, id));
            RequireCurrent();
            var manifest = overview.Manifest.Document!;
            var assignment = manifest.Assignments.Single(a => a.ProductId == product);
            var ownedBindings = assignment.BoundInstallers.Where(r => r.Directory == receipt.SourceDirectory && parts.Contains(r.FileName)).ToArray();
            var released = ownedBindings.Where(r =>
                !peers.Any(p => p.SourceDirectory == r.Directory && p.Files.Any(f => f.RelativePath == r.FileName))).ToArray();
            // If another receipt still depends on the bound name, retain the compact
            // history. A later exact registration must establish its own identity.
            if (ownedBindings.Any(r => !released.Contains(r))) continue;
            var next = ReleaseBindings(manifest, product, released);
            if (next.Assignments.All(a => a.ProductId != product) && peers.Length != 0) continue;
            if (next != manifest && !(canEditManifest ??= CanReleaseHistoricalBindings(archive, overview, ct)))
            {
                if (receipt.RemovalHistory == null)
                    Save(WithoutCleanupAuthority(receipt) with { SourceIdentity = null });
                continue;
            }
            if (next != manifest && receipt.RemovalHistory == null)
                Save(receipt = WithoutCleanupAuthority(receipt) with { SourceIdentity = null });
            var stamp = ReceiptStamp(overview, receipt) ?? throw new CleanupStateException();
            using var metadata = archive.OpenDirectory(folder) ?? throw new CleanupStateException();
            if (next == manifest)
            {
                RemoveRetiredReceipt(archive, metadata, receipt, stamp, RequireCurrent);
            }
            else
            {
                // The existing E7d journal protects the interval between removing
                // metadata and releasing the last explicit reference. It contains
                // zero executable file steps for this already completed removal.
                var binding = overview.CheckBinding ?? throw new CleanupStateException();
                var snapshot = new ArchiveRemovalSnapshot(binding.Directory, binding.Mount ?? throw new CleanupStateException(),
                    binding.FileSystem, metadata.ObserveDirectory(), overview.ManifestStamp!.Value, stamp, decisionStamp, null);
                var selectionFiles = receipt.Files.Select(p => new ArchiveRemovalFile(p.RelativePath, p.RecordedFileIdentity.Evidence,
                    null, ArchiveFileState.Missing, 0, IsInstallerEntry(p.RelativePath))).ToImmutableArray();
                var journal = new GogRemovalJournal(receipt, snapshot, selectionFiles,
                    new(Guid.NewGuid(), metadata.Identity, [], RemovalPhase.Metadata));
                var pendingStamp = PublishRetirementManifest(archive, manifest, journal, snapshot.Manifest, () =>
                {
                    TrackCleanupDirectory(archive, observations, ".");
                    RequireCurrent();
                });
                FinishCompletedRetirement(selection, archive, journal, manifest, pendingStamp, metadata, current);
                var manifestSnapshot = Read(archive, verifyDirectories: false);
                overview = overview with { Manifest = manifestSnapshot, ManifestStamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName) };
            }
            receipts.Remove(id);
            observations[folder] = new(metadata.ObserveDirectory(), observations[folder].Metadata.Where(m => m.Name != receipt.FileName).ToArray());
            if (folder != "." && observations.TryGetValue(".", out var root))
                observations["."] = root with { Stamp = archive.Directory.ObserveDirectory() };
            changedFolders.Add(folder);
            changedFolders.Add(receipt.SourceDirectory);
            if (next == manifest) checks?.RemoveGeneration(GogArchiveTarget.Capture(selection), product, id);

            void RequireCurrent()
            {
                archive.VerifyLease();
                if (!current() || !MatchesOverview(archive, overview, ct, scope: scope) ||
                    !SameSuppressions(archive, decisionStamp) || archiveUse(key) != ArchiveUse.None)
                    throw new CleanupStateException();
            }

            void Save(GogArchivePackageReceipt updated)
            {
                RequireCurrent();
                if (archiveUse(Key(updated)) != ArchiveUse.None) throw new CleanupStateException();
                receipts[updated.GenerationId] = WriteCleanupReceipt(archive, overview, observations, updated, scope: scope);
                changedFolders.Add(folder);
            }
        }

        ArchivePackageKey Key(GogArchivePackageReceipt receipt) => new(DownloadStore.Gog, archive.Id,
            receipt.Assignment.ProductId, receipt.GenerationId, receipt.PackageRevision);
    }

    private static bool IsCompletedRetirement(GogRemovalJournal journal) =>
        journal.Receipt is { RemovalHistory: not null, IsFullyRemoved: true } &&
        journal.Progress is { Phase: RemovalPhase.Metadata, Parts.IsEmpty: true } &&
        journal.Progress.Workspace == journal.Snapshot.Parent.Identity &&
        journal.Selection.SequenceEqual(journal.Receipt.Files.Select(p => new ArchiveRemovalFile(p.RelativePath,
            p.RecordedFileIdentity.Evidence, null, ArchiveFileState.Missing, 0, IsInstallerEntry(p.RelativePath))));

    private bool ResumeCompletedRetirement(DownloadSettings settings, Archive archive, GogRemovalJournal journal,
        Func<bool> current, CancellationToken ct)
    {
        var receipt = journal.Receipt!;
        var key = new ArchivePackageKey(DownloadStore.Gog, archive.Id, receipt.Assignment.ProductId,
            receipt.GenerationId, receipt.PackageRevision);
        using var reservation = reserveCleanup!(key, [], null, null);
        if (reservation == null) return false;
        var overview = ReadOverview(archive, ct, false, localDirectories: path => Overlaps(path, receipt.Assignment.RelativePath),
            showRemoval: true);
        if (overview.Manifest.Document?.Removal is not { } latest || DecisionHash(latest) != DecisionHash(journal) ||
            HasRelevantCleanupIssue(overview, receipt.SourceDirectory, receipt.Assignment.RelativePath) ||
            overview.Receipts.Any(r => r.GenerationId != receipt.GenerationId &&
                (r.Replaces.Any(p => p.GenerationId == receipt.GenerationId) ||
                r.SourceDirectory == receipt.SourceDirectory && r.Files.Any(f => receipt.Files.Any(old => old.RelativePath == f.RelativePath)))) ||
            !MatchesOverview(archive, overview, ct)) throw new CleanupStateException();
        using var metadata = archive.OpenDirectory(receipt.Assignment.RelativePath) ?? throw new CleanupStateException();
        FinishCompletedRetirement(settings, archive, journal, overview.Manifest.Document,
            overview.ManifestStamp!.Value, metadata, () => current() && archiveUse!(key) == ArchiveUse.None);
        RecordArchiveCheckChanges(settings, archive, [receipt.Assignment.RelativePath, receipt.SourceDirectory]);
        return true;
    }

    private FileStamp PublishRetirementManifest(Archive archive, GogArchiveManifest manifest, GogRemovalJournal? journal,
        FileStamp expected, Action verify)
    {
        FileStamp prepared = default;
        Write(archive, GogArchiveManifest.FileName, expected.Identity, EncodeRemoval(manifest, journal), () => { }, () =>
        {
            verify();
            if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != expected) throw new CleanupStateException();
        }, beforeReplace: stamp => prepared = stamp);
        var stamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName) ?? throw new CleanupStateException();
        if (!ArchiveRemovalExecutor.SameAfterMove(prepared, stamp)) throw new CleanupStateException();
        return stamp;
    }

    private void RemoveRetiredReceipt(Archive archive, DirectoryHandle metadata, GogArchivePackageReceipt receipt,
        FileStamp expected, Action verify)
    {
        verify();
        if (metadata.ObserveFile(receipt.FileName) is { } present)
        {
            ArchiveRemovalExecutor.Require(present == expected);
            using var held = metadata.PinFile(receipt.FileName, present);
            ArchiveRemovalExecutor.Require(metadata.RemoveVerifiedFile(receipt.FileName, present) == VerifiedFileRemoval.Removed &&
                metadata.WasUnlinked(held, present.Identity));
        }
        metadata.Flush();
        checkpoint?.Invoke(GogArchiveManifestCheckpoint.RemovalReceipt, receipt.FileName);
        archive.VerifyLease();
    }

    private void FinishCompletedRetirement(DownloadSettings settings, Archive archive, GogRemovalJournal journal,
        GogArchiveManifest manifest, FileStamp manifestStamp, DirectoryHandle metadata, Func<bool> current)
    {
        var receipt = journal.Receipt!;
        var binding = ObserveCheckBinding(archive);
        var snapshot = journal.Snapshot;
        var comparison = binding.FileSystem != null ? ArchiveBinding.Remounted : ArchiveBinding.Exact;
        if (!IsCompletedRetirement(journal) || binding.FileSystem != snapshot.FileSystem ||
            !ArchiveFileEvidence.SameEntry(snapshot.Root, binding.Directory, comparison) ||
            !ArchiveFileEvidence.SameEntry(snapshot.Parent.Identity, metadata.Identity, comparison) ||
            binding.Mount == null || binding.FileSystem == null && binding.Mount != snapshot.Mount ||
            !SameMetadata(snapshot.Decisions, archive.Directory.ObserveFile(SuppressionsFile)))
            throw new CleanupStateException();
        var present = metadata.ObserveFile(receipt.FileName);
        if (present is { } recorded && (!new ArchiveFileEvidence(snapshot.Receipt, true).Matches(recorded, comparison) ||
            ReadPackage(archive, metadata, receipt.Assignment.RelativePath, receipt.FileName).Receipt is not { } stored ||
            DecisionHash(stored) != DecisionHash(receipt))) throw new CleanupStateException();
        var assignment = manifest.Assignments.Single(a => a.ProductId == receipt.Assignment.ProductId);
        var released = assignment.BoundInstallers.Where(r => r.Directory == receipt.SourceDirectory &&
            receipt.Files.Any(f => f.RelativePath == r.FileName)).ToArray();
        var next = ReleaseBindings(manifest with { Removal = null }, assignment.ProductId, released);
        if (Validate(null, next) != GogArchiveManifestStatus.Ready) throw new CleanupStateException();
        // Flush the journal after a restart that may have seen its rename before
        // the writer synced the directory. All further actions affect metadata only.
        RequireCurrent();
        archive.Directory.Flush();
        RemoveRetiredReceipt(archive, metadata, receipt, present ?? snapshot.Receipt, RequireCurrent);
        PublishRetirementManifest(archive, next, null, manifestStamp, RequireCurrent);
        checkpoint?.Invoke(GogArchiveManifestCheckpoint.RemovalFinished, receipt.FileName);
        checks?.RemoveGeneration(GogArchiveTarget.Capture(settings), assignment.ProductId, receipt.GenerationId);

        void RequireCurrent()
        {
            archive.VerifyLease();
            if (!current() || archive.Directory.ObserveFile(GogArchiveManifest.FileName) != manifestStamp ||
                archive.FindDirectory(receipt.Assignment.RelativePath) != metadata.Identity ||
                archive.Directory.ReadUniqueMountId() != binding.Mount)
                throw new CleanupStateException();
        }

        bool SameMetadata(FileStamp? old, FileStamp? now) => old is { } recorded && now is { } actual
            ? new ArchiveFileEvidence(recorded, true).Matches(actual, comparison) : old == now;
    }
}
