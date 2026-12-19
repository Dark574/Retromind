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
        receipt.IsFullyRemoved && receipt.Pending == null && receipt.InstallCleanup is not { IsOpen: true } &&
        (receipt.RemovalHistory is { UncertainParts.IsDefaultOrEmpty: true } ||
            receipt.Cleanup is { Block: GogArchiveCleanupBlock.None } cleanup &&
            cleanup.Steps.All(s => s.State == GogArchiveCleanupStepState.Removed && s.Failure == GogArchiveCleanupFailure.None));

    private static bool UnsettledPublication(GogArchivePackageReceipt receipt) =>
        receipt.Pending != null || receipt.InstallCleanup is { IsOpen: true } ||
        receipt.OriginalPublications().Any(p => p.Originals.Any(link =>
            !NeutralClaim(receipt, p, link) && (link.Generation != null || !IsCompletedOriginalRemoval(link.Progress, link) ||
                link.Progress!.Block != GogArchiveCleanupBlock.None)));

    private static bool NeutralClaim(GogArchivePackageReceipt receipt, GogOriginalPublication publication, GogOriginalReplacement link) =>
        link.Progress == null && (publication.CleanupAuthorityRetired ||
            publication.PreparedConsent == null && receipt.CleanupAuthorityRetired) &&
        (publication.QueueCompleted || receipt.InstallCleanup is { IsOpen: false });

    private static bool UnsettledRemoval(GogArchivePackageReceipt receipt) => !CompletedRemoval(receipt) &&
        (receipt.HasRemoval || receipt.Cleanup is { Steps.IsEmpty: false } or { OriginalApproved: true } or
            { Block: not GogArchiveCleanupBlock.None });

    private static bool CanReleaseHistoricalBindings(Archive archive, GogArchiveOverview overview, CancellationToken ct)
    {
        // A legacy reviewed-original operation can pin the complete manifest.
        // Only a manifest edit needs this archive-wide metadata evidence. A
        // targeted handoff may retire directory-wide receipts without it.
        var all = overview.CompleteScope ? overview : ReadOverview(archive, ct, false);
        return all.Manifest.Status == GogArchiveManifestStatus.Ready && all.ManifestStamp == overview.ManifestStamp &&
            all.Issues.Count == 0 && !all.Receipts.Any(r => r.OriginalPublications().Any(p => p.Originals.Any(link =>
            link.Reviewed != null && !IsCompletedOriginalRemoval(link.Progress, link))));
    }

    private static GogArchivePackageReceipt DetachCompletedPredecessor(GogArchivePackageReceipt receipt, string generation)
    {
        var links = receipt.Replaces.RemoveAll(p => p.GenerationId == generation);
        var completion = receipt.DownloadCompletion;
        if (completion != null)
        {
            var rest = completion.Predecessors.RemoveAll(id => id == generation);
            completion = rest.IsEmpty ? null : completion with { Predecessors = rest };
        }
        var settledInstallation = links.IsEmpty && receipt.OriginalPublication == null && receipt.InstallCleanup is { IsOpen: false };
        var consent = links.IsEmpty && receipt.OriginalPublication == null && !settledInstallation ? null : receipt.CleanupConsent;
        return receipt with
        {
            Predecessors = links.IsEmpty ? default : links,
            CleanupConsent = consent,
            CleanupAuthorityRetired = receipt.CleanupAuthorityRetired || settledInstallation,
            ImportedCleanupConsent = links.IsEmpty ? null : receipt.ImportedCleanupConsent,
            InstallCleanup = consent == null ? null : receipt.InstallCleanup,
            DownloadCompletion = consent == null ? null : completion,
            OriginalPublication = TrimNeutral(receipt.OriginalPublication),
            PreparedPublications = receipt.PreparedPublications.IsDefault ? default : [.. receipt.PreparedPublications.Select(p => TrimNeutral(p)!)]
        };

        GogOriginalPublication? TrimNeutral(GogOriginalPublication? publication)
        {
            if (publication == null) return null;
            var remaining = publication.Originals.RemoveAll(link => link.Generation == generation && NeutralClaim(receipt, publication, link));
            return remaining.Length == publication.Originals.Length ? publication :
                publication with { Originals = remaining, CleanupAuthorityRetired = true };
        }
    }

    // Reuse the overview taken for the actual cleanup. Only products touched by
    // the operation are candidates, including their previously completed ancestors.
    private void CompactCompletedRemovals(DownloadSettings selection, Archive archive, GogArchiveOverview overview,
        Dictionary<string, GogArchiveDirectoryObservation> observations, IReadOnlySet<string> products,
        Func<bool> current, HashSet<string> changedFolders, CancellationToken ct)
    {
        if (archiveUse == null || reserveCleanup == null || products.Count == 0 || overview.Manifest.Document?.Removal != null)
            return;
        var receipts = overview.Receipts.ToDictionary(r => r.GenerationId, StringComparer.Ordinal);
        overview = CompactCompletedOriginals(selection, archive, overview, receipts, observations, products,
            current, changedFolders, ct);
        var groups = receipts.Values.ToLookup(r => r.Assignment.ProductId, StringComparer.Ordinal);
        var protectedReplacements = CleanupProtectedReplacements(receipts.Values);
        var activeReferences = IndexFiles(overview with { Receipts = receipts.Values.Where(r => !r.IsFullyRemoved).ToArray() });
        var incoming = receipts.Values.SelectMany(r => r.Replaces.Select(p => p.GenerationId)
            .Concat(r.Cleanup == null ? [] : [r.Cleanup.Replacement])
            .Concat(r.OriginalPublications().SelectMany(p => p.Originals).Select(o => o.Generation).OfType<string>())
            .Select(generation => (Generation: generation, Product: r.Assignment.ProductId))).ToLookup(r => r.Generation);
        bool? canEditManifest = null;
        var decisions = ReadDecisions(archive, out var decisionStamp, out var authorityStamp);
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
            var references = peers.Where(r => r.Replaces.Any(p => p.GenerationId == id) ||
                r.OriginalPublications().Any(p => p.Originals.Any(link => link.Generation == id && NeutralClaim(r, p, link)))).ToArray();
            if (references.Any(r => r.Replaces.Any(p => p.GenerationId == id && p != GogArchivePredecessor.From(receipt)) ||
                r.Replaces.Any(p => p.GenerationId == id) && !r.IsReplacementFor(receipt) || r.Pending != null || r.InstallCleanup is { IsOpen: true } ||
                UnsettledRemoval(r)) ||
                peers.Any(r => r.OriginalPublications().Any(p => p.Originals.Any(link => link.Generation == id && !NeutralClaim(r, p, link)))) ||
                peers.Any(r => r.ModeObservation?.ReplacementGeneration == id && !r.IsFullyRemoved) ||
                peers.Any(r => r.Cleanup?.Replacement == id && UnsettledRemoval(r)) ||
                incoming[id].Any(r => r.Product != product))
                continue;
            var parts = receipt.Files.Select(p => p.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var originalLinks = receipt.OriginalPublications().SelectMany(p => p.Originals.Where(link => !NeutralClaim(receipt, p, link))).ToArray();
            var history = RestoredRemovalHistory(receipt)!;
            var historicalOriginals = history.Originals;
            var relevantDecisions = decisions.Values.Where(d => d.Key.ProductId == product &&
                (d.Generation == id || d.Key.Installer.Directory == receipt.SourceDirectory && parts.Contains(d.Key.Installer.FileName) ||
                    originalLinks.Any(link => link.Revision == d.Revision || link.Installer == d.Key.Installer) ||
                    historicalOriginals.Any(o => o.Installer == d.Key.Installer))).ToArray();
            // The original authority store remains the sole owner of individual
            // decisions. Keep the claim journal while an approved revision can
            // still be captured by another publication or direct installation.
            if (relevantDecisions.Any(d => d.Kind == GogOriginalDecisionKind.Approved || !d.DirectPlans.IsDefaultOrEmpty) ||
                originalLinks.Any(link => peers.Any(r => r.OriginalPublications().Any(p => p.Originals.Any(o => o.Revision == link.Revision)))))
                continue;
            var key = Key(receipt);
            var replacementReceipt = receipt.Cleanup is { } completedCleanup &&
                receipts.GetValueOrDefault(completedCleanup.Replacement) is { UsesPublicationCleanup: true } publication &&
                publication.DownloadCompletion?.Operation == completedCleanup.JobId ? publication : null;
            var usage = replacementReceipt != null ? PublicationRemovalPlan(archive, receipt) : null;
            using var reservation = reserveCleanup(key, [], [], replacementReceipt, usage);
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

            var canRetire = historicalOriginals.All(original => original.IsComplete &&
                archive.FindDirectory(original.Installer.Directory) != null &&
                RemovedFilesStillAbsent(archive, original.Installer.Directory, original.Files) &&
                !peers.Any(peer => peer.OriginalPublications().Any(p => p.Originals.Any(link => link.Installer == original.Installer)) ||
                    peer.SourceDirectory == original.Installer.Directory && peer.Files.Any(f => original.Files.Contains(f.RelativePath)))) &&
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
                    Save(WithoutCleanupAuthority(receipt) with { SourceIdentity = null, ModeObservation = null });
                continue;
            }
            // Detach only the exact settled edge, never elect another predecessor
            // or remove unrelated publication/completion authority.
            foreach (var related in references)
                Save(DetachCompletedPredecessor(related, id));
            RequireCurrent();
            var manifest = overview.Manifest.Document!;
            var assignment = manifest.Assignments.Single(a => a.ProductId == product);
            var ownedBindings = assignment.BoundInstallers.Where(r => r.Directory == receipt.SourceDirectory && parts.Contains(r.FileName) ||
                historicalOriginals.Any(original => original.Installer == r)).ToArray();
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
                    Save(WithoutCleanupAuthority(receipt) with { SourceIdentity = null, ModeObservation = null });
                continue;
            }
            if (next != manifest && receipt.RemovalHistory == null)
                Save(receipt = WithoutCleanupAuthority(receipt) with { SourceIdentity = null, ModeObservation = null });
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
                    binding.FileSystem, metadata.ObserveDirectory(), overview.ManifestStamp!.Value, stamp, decisionStamp, authorityStamp);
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
                    !SameDecisionFiles(archive, decisionStamp, authorityStamp) || archiveUse(key) != ArchiveUse.None)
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

    private GogArchiveOverview CompactCompletedOriginals(DownloadSettings selection, Archive archive, GogArchiveOverview overview,
        Dictionary<string, GogArchivePackageReceipt> receipts, Dictionary<string, GogArchiveDirectoryObservation> observations,
        IReadOnlySet<string> products, Func<bool> current, HashSet<string> changedFolders, CancellationToken ct)
    {
        var claims = receipts.Values.Where(r => products.Contains(r.Assignment.ProductId))
            .SelectMany(r => r.OriginalPublications().SelectMany(p => p.Originals.Select(link =>
                (Owner: r.GenerationId, Publication: p.Operation, Link: link, Key: new GogOriginalKey(r.Assignment.ProductId, link.Installer)))))
            .ToLookup(claim => claim.Key);
        if (claims.Count == 0) return overview;
        var decisions = ReadDecisions(archive, out var decisionStamp, out var authorityStamp);
        bool? canEditManifest = null;
        foreach (var group in claims)
        {
            ct.ThrowIfCancellationRequested();
            if (!current()) break;
            var original = group.Key;
            if (!decisions.TryGetValue(original, out var decision) ||
                decision.Kind is not (GogOriginalDecisionKind.Approved or GogOriginalDecisionKind.Consumed) ||
                !decision.DirectPlans.IsDefaultOrEmpty || group.Any(c => c.Link.Revision != decision.Revision ||
                    c.Link.Generation != decision.Generation)) continue;
            var owners = group.Select(c => receipts[c.Owner]).DistinctBy(r => r.GenerationId).ToArray();
            if (owners.Any(r => r.Pending != null || r.InstallCleanup is { IsOpen: true } ||
                UnsettledRemoval(r) || r.OriginalPublications().Any(p => p.Originals.Any(o =>
                    o.Progress != null && !IsCompletedOriginalRemoval(o.Progress, o))) ||
                HasRelevantCleanupIssue(overview, r.SourceDirectory, r.Assignment.RelativePath)))
                continue;
            var operations = group.Select(c => (c.Owner, c.Publication)).ToHashSet();
            if (owners.Any(r => r.OriginalPublications().Any(p => operations.Contains((r.GenerationId, p.Operation)) &&
                p.Completion is GogOriginalCompletion.QueuedInstallation or GogOriginalCompletion.QueuedDownload or
                    GogOriginalCompletion.PreparedInstallation && !p.QueueCompleted))) continue;
            var previous = decision.Generation == null ? null : receipts.GetValueOrDefault(decision.Generation);
            if (decision.Generation != null && (previous == null || !CompletedRemoval(previous))) continue;
            if (CompletedOriginalNames(original, group.Select(c => CompletedOriginalFiles(c.Link, previous, decision))) is not { } files ||
                !MatchesCompletedOriginalDecision(decision, files))
                continue;
            var affected = previous == null ? owners : owners.Append(previous).DistinctBy(r => r.GenerationId).ToArray();
            var keys = affected.Select(r => new ArchivePackageKey(DownloadStore.Gog, archive.Id, r.Assignment.ProductId,
                r.GenerationId, r.PackageRevision)).ToArray();
            using var reservation = reserveCleanup!(keys[0], [], [], null, null);
            if (reservation == null || keys.Any(k => archiveUse!(k) != ArchiveUse.None)) continue;
            var scope = affected.Select(r => r.Assignment.RelativePath).Distinct(StringComparer.Ordinal).ToArray();
            if (archive.FindDirectory(original.Installer.Directory) == null &&
                (previous == null || !CanHaveRemovedGenerationDirectory(previous))) continue;
            Verify();
            if (!RemovedFilesStillAbsent(archive, original.Installer.Directory, files)) continue;
            if (decision.Kind == GogOriginalDecisionKind.Consumed &&
                ResynchronizeRetiredDecision(archive, original.ProductId, decisionStamp, authorityStamp, VerifyMetadataWrite))
            {
                decisions = ReadDecisions(archive, out decisionStamp, out authorityStamp);
                TrackCleanupDirectory(archive, observations, ".");
            }
            // A consumed approval keeps its original revision and fingerprint. The
            // compact names are sufficient to recognize an absent historical binding,
            // while no saved stamp, digest or old queue claim can authorize removal.
            if (decision.Kind == GogOriginalDecisionKind.Approved)
            {
                if (decisions.Values.Any(d => d.AuthorityProtected)) continue;
                if (!SameDecisionFiles(archive, decisionStamp, authorityStamp)) throw new CleanupStateException();
                decisions[original] = ConsumeOriginalDecision(decision, files);
                WriteDecisions(archive, decisions, decisionStamp, VerifyMetadataWrite, establishAuthority: true);
                decisionStamp = archive.Directory.ObserveFile(OriginalsFile);
                authorityStamp = archive.Directory.ObserveFile(OriginalAuthorityFile);
                TrackCleanupDirectory(archive, observations, ".");
            }
            ConfirmOriginalDecisionStorage(archive, decisionStamp, authorityStamp);

            // A registered original is retired along with its package receipt below.
            // For an unregistered original the binding can be released while its
            // completed link is still present. Either side of the atomic manifest
            // exchange therefore retains evidence of the already removed files.
            if (previous == null)
            {
                var manifest = overview.Manifest.Document!;
                var assignment = manifest.Assignments.Single(a => a.ProductId == original.ProductId);
                if (assignment.BoundInstallers.Contains(original.Installer) &&
                    !receipts.Values.Any(r => r.SourceDirectory == original.Installer.Directory &&
                        r.Files.Any(f => f.RelativePath == original.Installer.FileName)))
                {
                    var next = ReleaseBindings(manifest, original.ProductId, [original.Installer]);
                    if (next.Assignments.All(a => a.ProductId != original.ProductId) ||
                        !(canEditManifest ??= CanReleaseHistoricalBindings(archive, overview, ct))) continue;
                    var stamp = PublishRetirementManifest(archive, next, null, overview.ManifestStamp!.Value, VerifyMetadataWrite);
                    overview = overview with { Manifest = Read(archive, verifyDirectories: false), ManifestStamp = stamp };
                    TrackCleanupDirectory(archive, observations, ".");
                    changedFolders.Add(original.Installer.Directory);
                }
            }
            foreach (var owner in owners)
            {
                Verify();
                if (!SameDecisionFiles(archive, decisionStamp, authorityStamp)) throw new CleanupStateException();
                var regular = Trim(owner.OriginalPublication, owner);
                var consent = owner.Replaces.IsEmpty && regular == null ? null : owner.CleanupConsent;
                var updated = owner with
                {
                    OriginalPublication = regular,
                    PreparedPublications = owner.PreparedPublications.IsDefault ? default :
                        [.. owner.PreparedPublications.Select(p => Trim(p, owner)).OfType<GogOriginalPublication>()],
                    CleanupConsent = consent,
                    ImportedCleanupConsent = consent == null ? null : owner.ImportedCleanupConsent,
                    InstallCleanup = consent == null ? null : owner.InstallCleanup,
                    DownloadCompletion = consent == null ? null : owner.DownloadCompletion
                };
                receipts[owner.GenerationId] = WriteCleanupReceipt(archive, overview, observations, updated, scope: scope);
                changedFolders.Add(owner.Assignment.RelativePath);
            }

            GogOriginalPublication? Trim(GogOriginalPublication? publication, GogArchivePackageReceipt owner)
            {
                if (publication == null) return null;
                var remaining = publication.Originals.RemoveAll(link => link.Revision == decision.Revision &&
                    link.Installer == original.Installer && link.Generation == decision.Generation);
                if (!remaining.IsEmpty) return publication with { Originals = remaining };
                // A surviving installer still proves the particular installation
                // or queue handoff. Preserve its compact neutral completion so a
                // replay of an older queue snapshot can acknowledge that operation.
                return owner.IsFullyRemoved ? null : publication with { Originals = [], CleanupAuthorityRetired = true };
            }

            void Verify()
            {
                archive.VerifyLease();
                if (!current() || keys.Any(k => archiveUse!(k) != ArchiveUse.None) ||
                    !MatchesOverview(archive, overview, ct, scope: scope)) throw new CleanupStateException();
            }

            void VerifyMetadataWrite()
            {
                TrackCleanupDirectory(archive, observations, ".");
                Verify();
            }
        }
        return overview with { Receipts = receipts.Values.ToArray() };
    }

    private static string[]? CompletedOriginalFiles(GogOriginalReplacement link,
        GogArchivePackageReceipt? previous, GogOriginalDecision? decision)
    {
        if (previous?.RemovalHistory != null && decision?.Kind == GogOriginalDecisionKind.Consumed)
            return previous.Files.Select(f => f.RelativePath).ToArray();
        var progress = previous?.Cleanup ?? link.Progress;
        if (!IsCompletedOriginalRemoval(progress, link) || progress!.Block != GogArchiveCleanupBlock.None ||
            progress.Steps.Any(s => s.Failure != GogArchiveCleanupFailure.None)) return null;
        return previous != null ? previous.Files.Select(f => f.RelativePath).ToArray() :
            progress.Steps.Select(s => s.OriginalFile!).ToArray();
    }

    private static string[]? CompletedOriginalNames(GogOriginalKey original, IEnumerable<string[]?> observations)
    {
        var names = observations.ToArray();
        if (names.Length == 0 || names[0] is not { } files || names.Any(n => n == null ||
            !files.ToHashSet(StringComparer.Ordinal).SetEquals(n)) ||
            files.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length ||
            !files.Contains(original.Installer.FileName, StringComparer.Ordinal)) return null;
        return files;
    }

    private static bool MatchesCompletedOriginalDecision(GogOriginalDecision decision, string[] files) =>
        decision.Kind == GogOriginalDecisionKind.Consumed ? files.ToHashSet(StringComparer.Ordinal).SetEquals(decision.CompletedFiles) :
        decision.Generation != null || files.ToHashSet(StringComparer.Ordinal).SetEquals(decision.LocalParts.Select(p => p.Name));

    private static GogOriginalDecision ConsumeOriginalDecision(GogOriginalDecision decision, IEnumerable<string> files) =>
        decision with { Kind = GogOriginalDecisionKind.Consumed, LocalParts = [],
            CompletedFiles = files.ToImmutableArray(), DirectPlans = default, AuthorityProtected = false };

    // The existing authority-first write can be interrupted between the two
    // documents. Confirm a provable consumed-approval transition or the exact
    // explicit withdrawal being resumed. Every unrelated entry must still agree.
    private bool ResynchronizeRetiredDecision(Archive archive, string product, FileStamp? decisionStamp,
        FileStamp? authorityStamp, Action verify, GogOriginalKey? explicitlyRevoked = null)
    {
        if (decisionStamp == null || authorityStamp == null) return false;
        var primary = ReadDecisionDocument(archive.Directory, archive.Id, OriginalsFile, out var current, out var primaryChecksum);
        var saved = ReadDecisionDocument(archive.Directory, archive.Id, OriginalAuthorityFile, out var authority, out var savedChecksum);
        if (current != decisionStamp || authority != authorityStamp || primaryChecksum == savedChecksum || primary.Count != saved.Count)
            return false;
        foreach (var item in saved.Values)
        {
            if (!primary.TryGetValue(item.Key, out var old)) return false;
            if (DecisionHash(item) == DecisionHash(old)) continue;
            if (item.Key == explicitlyRevoked && item.Kind == GogOriginalDecisionKind.Revoked &&
                old.Kind == GogOriginalDecisionKind.Approved && old.DirectPlans.IsDefaultOrEmpty &&
                DecisionHash(item with { Revision = old.Revision, Kind = old.Kind, Variant = old.Variant }) == DecisionHash(old))
                continue;
            if (item.Key.ProductId != product || item.Kind != GogOriginalDecisionKind.Consumed || old.Kind != GogOriginalDecisionKind.Approved ||
                !old.DirectPlans.IsDefaultOrEmpty || DecisionHash(item with { Kind = old.Kind, LocalParts = old.LocalParts,
                    CompletedFiles = default, DirectPlans = old.DirectPlans }) != DecisionHash(old)) return false;
        }
        ConfirmOriginalDecisionStorage(archive, decisionStamp, authorityStamp);
        Write(archive, OriginalsFile, decisionStamp.Value.Identity, SerializeDecisions(archive.Id, saved), () => { }, () =>
        {
            verify();
            if (!SameDecisionFiles(archive, decisionStamp, authorityStamp)) throw new CleanupStateException();
        });
        return true;
    }

    private static bool IsCompletedRetirement(GogRemovalJournal journal) =>
        journal.Receipt is { RemovalHistory: not null, IsFullyRemoved: true } &&
        journal.Receipt.RemovalHistory.Originals.All(o => o.IsComplete) &&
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
        using var reservation = reserveCleanup!(key, [], [], null, null);
        if (reservation == null) return false;
        var overview = ReadOverview(archive, ct, false, localDirectories: path => Overlaps(path, receipt.Assignment.RelativePath),
            showRemoval: true);
        if (overview.Manifest.Document?.Removal is not { } latest || DecisionHash(latest) != DecisionHash(journal) ||
            HasRelevantCleanupIssue(overview, receipt.SourceDirectory, receipt.Assignment.RelativePath) ||
            overview.Receipts.Any(r => r.GenerationId != receipt.GenerationId &&
                (r.Replaces.Any(p => p.GenerationId == receipt.GenerationId) || r.OriginalPublications().Any(p => p.Originals.Any(o =>
                    o.Generation == receipt.GenerationId || receipt.RemovalHistory!.Originals.Any(original => original.Installer == o.Installer))) ||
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
            !SameMetadata(snapshot.Decisions, archive.Directory.ObserveFile(OriginalsFile)) ||
            !SameMetadata(snapshot.Authority, archive.Directory.ObserveFile(OriginalAuthorityFile)))
            throw new CleanupStateException();
        var present = metadata.ObserveFile(receipt.FileName);
        if (present is { } recorded && (!new ArchiveFileEvidence(snapshot.Receipt, true).Matches(recorded, comparison) ||
            ReadPackage(archive, metadata, receipt.Assignment.RelativePath, receipt.FileName).Receipt is not { } stored ||
            DecisionHash(stored) != DecisionHash(receipt))) throw new CleanupStateException();
        var assignment = manifest.Assignments.Single(a => a.ProductId == receipt.Assignment.ProductId);
        var released = assignment.BoundInstallers.Where(r => r.Directory == receipt.SourceDirectory &&
            receipt.Files.Any(f => f.RelativePath == r.FileName) ||
            receipt.RemovalHistory!.Originals.Any(o => o.Installer == r)).ToArray();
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
