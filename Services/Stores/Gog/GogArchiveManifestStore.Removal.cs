using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalExecutor;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal sealed partial class RemovalIndex
    {
        internal async Task<ArchiveRemovalBlock> RemoveAsync(GogArchiveManifestStore store, DownloadSettings settings,
            ArchiveRemovalPlan confirmed, DownloadManagerService queue, Func<bool> current)
        {
            var finalizer = store.WithRemovalQueue(queue);
            if (_overview.Manifest.Document?.Removal is { } retirement && IsCompletedRetirement(retirement))
            {
                var inspected = await PrepareAsync(settings, confirmed.Key.Product, confirmed.Key.Package, queue.GetManualArchiveUse).ConfigureAwait(false);
                if (!inspected.SamePreview(confirmed) || !current()) return StaleMetadata;
                return (await finalizer.FinishCompletedRemovalsAsync(settings, [confirmed.Key.Product], current,
                    expectedRetirement: confirmed.Operation).ConfigureAwait(false)) switch
                {
                    GogArchiveCleanupRun.Finished => None,
                    GogArchiveCleanupRun.Busy => InUse,
                    GogArchiveCleanupRun.VolumeUnavailable => VolumeUnavailable,
                    GogArchiveCleanupRun.PersistenceFailed => StorageFailure,
                    _ => StaleMetadata
                };
            }
            var removed = await RemoveConfirmedAsync(store, settings, confirmed, queue, current).ConfigureAwait(false);
            if (removed == None && confirmed.CanPlan && !confirmed.CanReturn &&
                _overview.Receipts.Any(r => r.Assignment.ProductId == confirmed.Key.Product && CompletedRemoval(r)) &&
                await finalizer.FinishCompletedRemovalsAsync(settings, [confirmed.Key.Product], current).ConfigureAwait(false) ==
                GogArchiveCleanupRun.PersistenceFailed) return StorageFailure;
            return removed;
        }

        private Task<ArchiveRemovalBlock> RemoveConfirmedAsync(GogArchiveManifestStore store, DownloadSettings settings,
            ArchiveRemovalPlan confirmed, DownloadManagerService queue, Func<bool> current) => Task.Run(() =>
        {
            if (!confirmed.CanPlan && !confirmed.CanReturn || !current()) return StaleMetadata;
            using var reservation = queue.ReserveRemovalPlan(confirmed);
            if (reservation == null) return InUse;
            var result = StaleMetadata;
            var inspected = Inspect(settings, confirmed.Key.Product, confirmed.Key.Package, queue.GetManualArchiveUse,
                CancellationToken.None, (archive, source, plan, pending, historical) =>
                {
                    if (!plan.SamePreview(confirmed) || !current()) return;
                    var receipt = _packages.GetValueOrDefault(plan.Key.Package);
                    var assignment = _assignments[plan.Key.Product];
                    var binding = receipt == null ? new GogRemovalBinding(plan.Key.Product,
                        new(plan.Directory, plan.Files.Single(f => f.EntryPoint).Name),
                        plan.Metadata.HasFlag(ArchiveMetadataWork.RetirePackage) ? Path.GetFileName(plan.Registration) : null) : null;
                    var folder = assignment.RelativePath;
                    var latest = Read(archive, verifyDirectories: false, showRemoval: true);
                    if (!SameSnapshot(latest, _overview.Manifest) ||
                        latest.Document?.Removal?.Progress.Operation != plan.Operation) return;
                    using var openedMetadata = archive.OpenDirectory(folder);
                    if (openedMetadata?.Identity != _overview.Directories[folder].Stamp?.Identity || openedMetadata == null && receipt != null) return;
                    using var metadata = openedMetadata?.Duplicate() ?? archive.Directory.Duplicate();
                    if (receipt != null)
                    {
                        if (metadata.ReadEntry(receipt.FileName, out _) != null)
                        {
                            var stored = ReadPackage(archive, metadata, folder, receipt.FileName).Receipt;
                            if (stored == null || DecisionHash(stored) != DecisionHash(receipt)) return;
                        }
                        else if (pending?.Progress.Phase != RemovalPhase.Metadata) return;
                    }
                    if (binding?.DamagedReceipt is { } damaged &&
                        metadata.ObserveFile(damaged) != (pending?.Progress.Phase == RemovalPhase.Metadata && metadata.ReadEntry(damaged, out _) == null
                            ? (FileStamp?)null : plan.Snapshot!.Receipt)) return;
                    var changes = RelatedReceipts(assignment, receipt, binding).ToArray();
                    var next = ReleaseBinding(latest.Document!, plan);
                    if (Validate(null, next) != GogArchiveManifestStatus.Ready ||
                        changes.Any(r => !ValidateReceipt(r, archive.Id, folder, r.FileName) ||
                            JsonSerializer.SerializeToUtf8Bytes(r, JsonOptions).Length > MaxReceiptBytes)) return;
                    if (changes.Any(r => _busy.Contains(r.GenerationId) || r.Pending != null ||
                        _packages[r.GenerationId].InstallCleanup is { IsOpen: true } &&
                        (!PendingInstallations(plan.Key.Package).Any(owner => owner.GenerationId == r.GenerationId) ||
                            !CanAbandonForRemoval(_packages[r.GenerationId]))))
                    {
                        result = PendingRemoval;
                        return;
                    }
                    if (changes.Any(r => queue.GetManualArchiveUse(plan.Key with { Package = r.GenerationId, Revision = r.PackageRevision }) != ArchiveUse.None))
                    {
                        result = InUse;
                        return;
                    }

                    void VerifySources()
                    {
                        Require(current() && archive.FindDirectory(plan.Directory) == (plan.Snapshot!.SourceMissing ? (EntryIdentity?)null : source.Identity) &&
                            archive.FindDirectory(folder) == openedMetadata?.Identity &&
                            queue.GetRemovalUse(plan) == ArchiveUse.None &&
                            changes.All(r => queue.GetManualArchiveUse(plan.Key with { Package = r.GenerationId, Revision = r.PackageRevision }) == ArchiveUse.None));
                    }
                    void VerifyOwners()
                    {
                        VerifySources();
                        if (plan.Snapshot!.SourceMissing)
                        {
                            Require(archive.FindDirectory(plan.Directory) == null &&
                                (openedMetadata == null || OwnersCurrent(archive, metadata, folder,
                                    metadata.EnumerateNames().ToLookup(n => n, StringComparer.OrdinalIgnoreCase), CancellationToken.None)) &&
                                SameDecisionFiles(archive, plan.Snapshot.Decisions, plan.Snapshot.Authority));
                            return;
                        }
                        var names = source.EnumerateNames().ToLookup(n => n, StringComparer.OrdinalIgnoreCase);
                        Require(OwnersCurrent(archive, source, plan.Directory, names, CancellationToken.None) &&
                            SameDecisionFiles(archive, plan.Snapshot!.Decisions, plan.Snapshot.Authority));
                        foreach (var file in plan.Files)
                            Require(!names[file.Name].Any(n => n != file.Name) &&
                                (file.Exclusive || source.ObserveFile(file.Name) == file.Current));
                    }

                    VerifyOwners();
                    try
                    {
                        store.ExecuteRemoval(settings, archive, source, metadata, _overview, plan, receipt, binding, pending,
                            next, changes, historical, VerifyOwners, VerifySources, () => queue.FinishArchiveRemoval(plan));
                        result = None;
                    }
                    catch (InvalidDataException) { result = StaleMetadata; }
                    catch (ArchiveRemovalUnsupportedFileSystem) { result = UnsupportedFileSystem; }
                    catch (Exception ex) when (IsFileError(ex))
                    {
                        result = ex is UnauthorizedAccessException or IOException { HResult: 1 or 13 or 30 }
                            ? AccessDenied : StorageFailure;
                    }
                });
            return inspected.CanPlan || inspected.CanReturn ? result : inspected.Block;
        });

        private static GogArchiveManifest ReleaseBinding(GogArchiveManifest manifest, ArchiveRemovalPlan plan)
        {
            if (!plan.Metadata.HasFlag(ArchiveMetadataWork.ReleaseEntryBinding)) return manifest;
            return ReleaseBindings(manifest, plan.Key.Product, [new(plan.Directory, plan.Files.Single(f => f.EntryPoint).Name)]);
        }

        private IEnumerable<GogArchivePackageReceipt> RelatedReceipts(GogArchiveAssignment assignment,
            GogArchivePackageReceipt? selected, GogRemovalBinding? binding)
        {
            var id = selected?.GenerationId ?? binding!.Key;
            var predecessors = (selected?.Replaces ?? []).Select(p => p.GenerationId).ToHashSet(StringComparer.Ordinal);
            var originalRevisions = (selected?.OriginalPublications() ?? []).SelectMany(p => p.Originals)
                .Select(o => o.Revision).ToHashSet();
            foreach (var receipt in _overview.Receipts.Where(r => r.GenerationId != id &&
                SameBinding(r.Assignment, assignment)))
            {
                var links = receipt.Replaces;
                var completion = receipt.DownloadCompletion;
                var cleanup = receipt.Cleanup;
                var modes = receipt.ModeObservation;
                // Removing a tip must never reactivate an older automatic approval.
                // Likewise a previously ambiguous fork must not elect a winner.
                var revived = predecessors.Contains(receipt.GenerationId);
                bool Detach(string generation) => generation == id || predecessors.Contains(generation);
                bool Obsolete(GogOriginalReplacement original) => original.Generation == id ||
                    binding != null && original.Installer == binding.Installer ||
                    original.Progress == null && (revived || originalRevisions.Contains(original.Revision));
                if (!(revived && receipt.CleanupConsent != null) && !links.Any(p => Detach(p.GenerationId)) &&
                    completion?.Predecessors.Any(Detach) != true &&
                    !receipt.OriginalPublications().Any(p => p.Originals.Any(Obsolete)) &&
                    modes?.ReplacementGeneration != id && (cleanup?.Replacement != id || receipt.IsFullyRemoved)) continue;
                links = links.RemoveAll(p => Detach(p.GenerationId));
                if (completion != null)
                {
                    var rest = completion.Predecessors.RemoveAll(Detach);
                    completion = rest.IsEmpty || links.IsEmpty ? null : completion with { Predecessors = rest };
                }
                var regular = Trim(receipt.OriginalPublication);
                var abandon = receipt.InstallCleanup is { IsOpen: true } && CanAbandonForRemoval(receipt) &&
                    (receipt.Replaces.Any(p => p.GenerationId == id) || receipt.OriginalPublications().Any(p => p.Originals.Any(Obsolete)));
                var retiredReceipt = abandon ? receipt.RetireInstallationIntent() : receipt;
                var installation = retiredReceipt.InstallCleanup;
                var retired = retiredReceipt.CleanupAuthorityRetired || installation is { Completed: true } &&
                    (links.IsEmpty || revived) && regular == null;
                if (abandon && regular != null) regular = regular with { CleanupAuthorityRetired = true };
                var consent = (links.IsEmpty || revived) && regular == null &&
                    !(retired && installation != null) ? null : receipt.CleanupConsent;
                yield return receipt with
                {
                    Predecessors = links.IsEmpty ? default : links,
                    CleanupConsent = consent, ImportedCleanupConsent = links.IsEmpty || consent == null ? null : receipt.ImportedCleanupConsent,
                    InstallCleanup = consent == null ? null : installation, CleanupAuthorityRetired = retired,
                    DownloadCompletion = consent == null ? null : completion,
                    OriginalPublication = regular, PreparedPublications = receipt.PreparedPublications.IsDefault ? default :
                        [.. receipt.PreparedPublications.Select(Trim).OfType<GogOriginalPublication>()],
                    ModeObservation = modes?.ReplacementGeneration == id ? null : modes,
                    Cleanup = cleanup?.Replacement == id && !receipt.IsFullyRemoved ? null : cleanup
                };

                GogOriginalPublication? Trim(GogOriginalPublication? publication)
                {
                    if (publication == null) return null;
                    var rest = publication.Originals.RemoveAll(Obsolete);
                    return rest.IsEmpty ? null : publication with { Originals = rest };
                }
            }
        }
    }

    private GogArchiveManifestStore WithRemovalQueue(DownloadManagerService queue) =>
        new(checkpoint, checks, queue.IsGogArchiveSourceInUse, queue.ReserveRemoval, queue.GetArchiveUse, queue.FinishArchiveRemoval);

    private static GogArchiveManifest ReleaseBindings(GogArchiveManifest manifest, string product,
        IReadOnlyCollection<GogArchiveInstallerReference> released)
    {
        var assignment = manifest.Assignments.Single(a => a.ProductId == product);
        var remaining = assignment.BoundInstallers.RemoveAll(released.Contains);
        if (remaining.SequenceEqual(assignment.BoundInstallers)) return manifest;
        // An empty explicit set would silently widen ownership to the whole directory.
        return manifest with { Assignments = remaining.IsEmpty && !assignment.HasDirectoryScope
            ? manifest.Assignments.Remove(assignment)
            : manifest.Assignments.Replace(assignment, assignment with { InstallerSets = remaining }) };
    }

    private void ExecuteRemoval(DownloadSettings settings, Archive archive, DirectoryHandle source, DirectoryHandle metadata,
        GogArchiveOverview overview, ArchiveRemovalPlan plan, GogArchivePackageReceipt? receipt, GogRemovalBinding? binding, GogRemovalJournal? pending,
        GogArchiveManifest next, GogArchivePackageReceipt[] changes, HistoricalOriginalClosure[] historical,
        Action verifyOwners, Action verifySources, Func<bool> finishQueue)
    {
        var root = archive.Directory;
        GogArchivePublication.RequirePersistentFileSystem(root);
        var manifest = overview.Manifest.Document!;
        var stamp = plan.Snapshot!.Manifest;
        var operation = pending?.Progress.Operation ?? Guid.NewGuid();
        var folder = RemovalProgress.WorkspaceName(operation);
        var name = GogArchiveManifest.FileName;
        Check(GogArchiveManifestCheckpoint.RemovalValidated);
        VerifyManifest();
        using var work = pending == null ? (plan.Files.Any(f => f.Exclusive) ? CreateWorkspace(root, folder) : null) :
            root.ReadEntry(folder, out _) is { } location ? root.OpenChildDirectory(folder, location) : null;
        var journal = pending ?? new(receipt, plan.Snapshot, plan.Files,
            new(operation, work?.Identity ?? default, [.. plan.Files.Where(f => f.Exclusive).Select(f => new RemovalPart(f.Name, f.Current!.Value))],
                work == null ? RemovalPhase.Metadata : RemovalPhase.Confirmed), binding);
        if (pending == null && work == null) Commit(manifest, journal);
        if (plan.CanReturn && journal.Progress.Phase == RemovalPhase.Returning && work == null)
        {
            Require(journal.Progress.Parts.All(p => p.State != RemovalStep.Captured));
            Commit(manifest, null);
            return;
        }
        if (journal.Progress.Phase != RemovalPhase.Metadata)
        {
            try
            {
                VerifyWork();
                work!.Flush();
                root.Flush();
                // Re-sync an interrupted rename or journal publication before proceeding.
                if (pending != null) source.Flush();
                if (pending == null)
                {
                    // Reserve headroom for every captured stamp before the first move.
                    var full = journal.Progress with { Parts = [.. journal.Progress.Parts.Select(p =>
                        p with { Captured = p.Original with { ChangeSeconds = long.MaxValue, ChangeNanoseconds = 999999999 } })] };
                    EncodeRemoval(manifest, journal with { Progress = full });
                }
                Commit(manifest, journal);
            }
            catch
            {
                if (pending == null && root.ObserveFile(name) == plan.Snapshot.Manifest && work != null)
                    root.RemoveEmptyChildDirectory(folder, work.Identity);
                throw;
            }
            var executor = new ArchiveRemovalExecutor(source, work!, progress =>
            {
                VerifyWork();
                Commit(manifest, journal with { Progress = progress });
                journal = journal with { Progress = progress };
            }, VerifyWork, (step, file) =>
            {
                if (step is RemovalEvent.Synced or RemovalEvent.Returned) return;
                checkpoint?.Invoke(step switch
                {
                    RemovalEvent.Move => GogArchiveManifestCheckpoint.RemovalMove,
                    RemovalEvent.Moved => GogArchiveManifestCheckpoint.RemovalMoved,
                    RemovalEvent.Captured => GogArchiveManifestCheckpoint.RemovalCaptured,
                    RemovalEvent.Prepared => GogArchiveManifestCheckpoint.RemovalPrepared,
                    RemovalEvent.Unlink => GogArchiveManifestCheckpoint.RemovalUnlink,
                    RemovalEvent.Unlinked => GogArchiveManifestCheckpoint.RemovalUnlinked,
                    _ => GogArchiveManifestCheckpoint.RemovalRemoved
                }, file);
            });
            if (plan.CanReturn)
            {
                executor.ReturnRemaining(journal.Progress);
                CloseWorkspace();
                Commit(manifest, null);
                return;
            }
            executor.Execute(journal.Progress, () =>
            {
                VerifyWork();
                CloseWorkspace();
                Commit(manifest, null);
            });
        }

        Check(GogArchiveManifestCheckpoint.RemovalMetadata);
        VerifyManifest();
        verifyOwners();
        if (receipt != null) next = FinishHistoricalOriginalClosure(archive, next, overview, receipt, historical, VerifyManifest);
        foreach (var updated in changes)
        {
            var expected = ReceiptStamp(overview, updated)!.Value;
            Write(archive, updated.FileName, expected.Identity, JsonSerializer.SerializeToUtf8Bytes(updated, JsonOptions),
                () => { }, () =>
                {
                    VerifyManifest();
                    Require(metadata.ObserveFile(updated.FileName) == expected);
                }, metadata);
        }
        var decisions = ReadDecisions(archive, out var decisionsStamp, out _);
        var key = new GogOriginalKey(plan.Key.Product, new(plan.Directory, plan.Files.Single(f => f.EntryPoint).Name));
        if (decisions.TryGetValue(key, out var decision) && decision.Kind == GogOriginalDecisionKind.Approved &&
            (decision.Generation == receipt?.GenerationId || decision.Generation == null))
        {
            // The old permission cannot authorize a future file reusing this name.
            decisions[key] = Withdraw(decision);
            WriteDecisions(archive, decisions, decisionsStamp, VerifyManifest, establishAuthority: true);
        }
        VerifyHistorical();
        if (!finishQueue()) throw new IOException("Archive removal acknowledgement could not be saved.");
        if (receipt != null)
            RemoveRetiredReceipt(archive, metadata, receipt, plan.Snapshot.Receipt, VerifyManifest);
        if (binding?.DamagedReceipt is { } damaged)
        {
            VerifyManifest();
            if (metadata.ObserveFile(damaged) is { } actual)
            {
                Require(actual == plan.Snapshot.Receipt && metadata.RemoveVerifiedFile(damaged, actual) == VerifiedFileRemoval.Removed);
                metadata.Flush();
                Check(GogArchiveManifestCheckpoint.RemovalReceipt);
            }
            Require(metadata.ReadEntry(damaged, out _) == null);
        }
        CloseWorkspace();
        Require(receipt == null || metadata.ReadEntry(receipt.FileName, out _) == null);
        VerifyHistorical();
        Commit(next, null);
        Check(GogArchiveManifestCheckpoint.RemovalFinished);
        if (receipt != null) checks?.RemoveGeneration(GogArchiveTarget.Capture(settings), plan.Key.Product, plan.Key.Package);
        RecordArchiveCheckChanges(settings, archive, historical.Select(c => c.Key.Installer.Directory)
            .Append(receipt?.Assignment.RelativePath ?? plan.Directory).Append(plan.Directory));

        void VerifyHistorical()
        {
            VerifyManifest();
            Require(historical.All(c => HistoricalFilesAbsent(archive, c.Key.Installer, c.Files, c.Directory)));
        }

        void Check(GogArchiveManifestCheckpoint step) => checkpoint?.Invoke(step, receipt?.FileName ?? binding!.Installer.FileName);

        void VerifyManifest()
        {
            archive.VerifyLease();
            verifySources();
            Require(root.ObserveFile(name) == stamp && root.ReadUniqueMountId() == plan.Snapshot.Mount);
        }

        void VerifyWork()
        {
            VerifyManifest();
            verifyOwners();
            Require(work != null && root.ReadEntry(folder, out _) == work.Identity &&
                work.Identity == journal.Progress.Workspace && work.ObserveDirectory().Mode == (UnixFileMode)448);
        }

        void CloseWorkspace()
        {
            VerifyManifest();
            if (work != null)
            {
                Require(work.Identity == journal.Progress.Workspace && !work.EnumerateNames().Any());
                root.RemoveEmptyChildDirectory(folder, work.Identity);
            }
            Require(root.ReadEntry(folder, out _) == null);
            root.Flush();
        }

        void Commit(GogArchiveManifest document, GogRemovalJournal? state)
        {
            VerifyManifest();
            var bytes = EncodeRemoval(document, state);
            FileStamp prepared = default;
            Write(archive, name, stamp.Identity, bytes, () => { }, VerifyManifest, beforeReplace: value => prepared = value);
            var published = root.ObserveFile(name) ?? throw new IOException("Missing removal manifest.");
            Require(SameAfterMove(prepared, published));
            stamp = published;
        }
    }
}
