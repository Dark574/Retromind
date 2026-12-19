using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    // One in-memory index per complete, validated overview. A filtered product scan is
    // insufficient because a second product can own a companion in the same directory.
    internal sealed partial class RemovalIndex
    {
        private readonly GogArchiveOverview _overview;
        private readonly ArchiveFileReferences _files;
        private readonly HashSet<(string Directory, string File)> _ignored;
        private readonly Dictionary<string, GogArchiveAssignment> _assignments;
        private readonly HashSet<string> _folders;
        private readonly Dictionary<string, GogArchivePackageReceipt> _packages = new(StringComparer.Ordinal);
        private readonly HashSet<string> _busy;
        private readonly Dictionary<string, GogArchivePackageReceipt> _blockingCleanup = new(StringComparer.Ordinal);
        private readonly HashSet<string> _linked = new(StringComparer.Ordinal);
        private readonly Dictionary<string, GogArchivePackageReceipt> _openOriginalFolders = new(StringComparer.OrdinalIgnoreCase);
        private readonly GogArchivePackageReceipt? _manifestBoundReview;
        private readonly Dictionary<string, List<GogArchivePackageReceipt>> _pendingPublications = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<GogArchivePackageReceipt>> _unstartedCleanups = new(StringComparer.Ordinal);
        private readonly HashSet<string> _knownWorkspaces = new(StringComparer.Ordinal);

        internal RemovalIndex(GogArchiveCleanupPreview preview) : this(preview.Overview, preview.References) { }

        internal RemovalIndex(GogArchiveOverview overview) : this(overview, IndexFiles(overview)) { }

        private RemovalIndex(GogArchiveOverview overview, ArchiveFileReferences references)
        {
            _overview = overview;
            _files = references;
            _ignored = IgnoredPaths(overview);
            _assignments = overview.Manifest.Assignments.ToDictionary(a => a.ProductId, StringComparer.Ordinal);
            _folders = _assignments.Values.Select(a => a.RelativePath).ToHashSet(StringComparer.Ordinal);
            _busy = CleanupProtectedReplacements(overview.Receipts);
            foreach (var receipt in overview.Receipts)
            {
                var id = receipt.GenerationId;
                if (!_packages.TryAdd(id, receipt))
                    _busy.Add(id);
                if (receipt.InstallCleanup is { IsOpen: true })
                    AddOperation(_pendingPublications, id, receipt);
                foreach (var predecessor in receipt.Replaces)
                {
                    _linked.Add(predecessor.GenerationId);
                    if (receipt.InstallCleanup is { IsOpen: true })
                        AddOperation(_pendingPublications, predecessor.GenerationId, receipt);
                }
                if (receipt.Cleanup?.Workspace is { } workspace)
                    _knownWorkspaces.Add(workspace.Progress.Folder);
                if (receipt.RemovalHistory is { } history)
                    foreach (var original in history.Originals.Where(o => !o.IsComplete))
                        _openOriginalFolders.TryAdd(original.Installer.Directory, receipt);
                if (!receipt.IsFullyRemoved && (receipt.HasRemoval || receipt.Cleanup is
                    { Steps.IsEmpty: false } or { OriginalApproved: true } or { Block: not GogArchiveCleanupBlock.None }))
                {
                    if (CanSupersedeCleanup(receipt))
                    {
                        AddOperation(_unstartedCleanups, id, receipt);
                        AddOperation(_unstartedCleanups, receipt.Cleanup!.Replacement, receipt);
                    }
                    else
                    {
                        _busy.Add(id);
                        _blockingCleanup.TryAdd(id, receipt);
                        if (receipt.Cleanup != null)
                        {
                            _busy.Add(receipt.Cleanup.Replacement);
                            _blockingCleanup.TryAdd(receipt.Cleanup.Replacement, receipt);
                        }
                    }
                }
                foreach (var publication in receipt.OriginalPublications())
                foreach (var link in publication.Originals)
                {
                    if (link.Generation != null) _linked.Add(link.Generation);
                    if (link.Progress?.Workspace is { } originalWorkspace)
                        _knownWorkspaces.Add(originalWorkspace.Progress.Folder);
                    if (link.Progress == null || IsCompletedOriginalRemoval(link.Progress, link)) continue;
                    // A legacy review may pin the manifest stamp across the entire archive.
                    if (link.Reviewed != null) _manifestBoundReview = receipt;
                    _busy.Add(id);
                    _blockingCleanup.TryAdd(id, receipt);
                    // An unregistered original may have additional parts without a receipt.
                    _openOriginalFolders.TryAdd(link.Installer.Directory, receipt);
                }
            }
        }

        private static void AddOperation(Dictionary<string, List<GogArchivePackageReceipt>> index,
            string generation, GogArchivePackageReceipt owner)
        {
            if (!index.TryGetValue(generation, out var entries))
                index.Add(generation, entries = []);
            entries.Add(owner);
        }

        // A Failed/Missing/Pending step can be the result of an earlier physical
        // operation. Only the preflight states with no workspace are eligible.
        private static bool CanSupersedeCleanup(GogArchivePackageReceipt receipt) =>
            !receipt.HasRemoval && receipt.RemovalHistory == null && receipt.Pending == null &&
            receipt.SourceIdentity != null && receipt.Cleanup is
            { Workspace: null, OriginalRevision: null, OriginalApproved: false, ReviewedOriginal: false, ImportedConsent: null } cleanup &&
            cleanup.Steps.All(s => s is { State: GogArchiveCleanupStepState.Changed or GogArchiveCleanupStepState.Shared,
                Failure: GogArchiveCleanupFailure.None, ReviewedStamp: null });

        private IEnumerable<GogArchivePackageReceipt> UnstartedCleanups(string generation) =>
            _unstartedCleanups.GetValueOrDefault(generation) ?? [];

        private IEnumerable<GogArchivePackageReceipt> PendingInstallations(string generation) =>
            _pendingPublications.GetValueOrDefault(generation) ?? [];

        private static ArchiveRemovalPlan Protect(ArchiveRemovalPlan plan, ArchiveRemovalBlock block, GogArchivePackageReceipt owner) =>
            plan with { Block = block, ProtectionTitle = owner.Assignment.ProductTitle ?? owner.Assignment.ProductId,
                ProtectionVersion = owner.VersionLabel };

        private static ArchivePackageKey KeyFor(GogArchivePackageReceipt receipt) =>
            new(DownloadStore.Gog, receipt.ArchiveId, receipt.Assignment.ProductId, receipt.GenerationId, receipt.PackageRevision);

        private ArchiveRemovalPlan? CheckSupersession(Archive archive, ArchiveRemovalPlan plan,
            GogRemovalJournal? journal, Func<ArchivePackageKey, ArchiveUse> usage, CancellationToken ct)
        {
            var cleanups = UnstartedCleanups(plan.Key.Package).ToArray();
            var installs = PendingInstallations(plan.Key.Package).ToArray();
            if (cleanups.Length == 0 && installs.Length == 0) return null;
            // An unreferenced workspace is ambiguous, including a crash before
            // the workspace could be recorded. Never infer safety from a file name.
            if (archive.Directory.EnumerateNames().Any(name =>
                name.StartsWith(".retromind-removal-", StringComparison.Ordinal) &&
                name != journal?.Progress.Folder && !_knownWorkspaces.Contains(name)))
                return plan with { Block = Uncertain };

            foreach (var counterpart in cleanups.Select(r => _packages.GetValueOrDefault(r.Cleanup!.Replacement)).OfType<GogArchivePackageReceipt>()
                .Where(r => r.GenerationId != plan.Key.Package))
            {
                var inUse = usage(KeyFor(counterpart));
                if (inUse != ArchiveUse.None)
                    return plan with { Block = PendingRemoval, Use = inUse,
                        ProtectionTitle = counterpart.Assignment.ProductTitle ?? counterpart.Assignment.ProductId,
                        ProtectionVersion = counterpart.VersionLabel };
            }
            foreach (var owner in cleanups.Concat(installs).DistinctBy(r => r.GenerationId))
            {
                ct.ThrowIfCancellationRequested();
                bool removal = cleanups.Contains(owner);
                var other = usage(KeyFor(owner));
                if (other != ArchiveUse.None)
                    return plan with { Block = removal ? PendingRemoval : PendingPublication,
                        Use = other, ProtectionVersion = owner.VersionLabel, ProtectionTitle = owner.Assignment.ProductTitle ?? owner.Assignment.ProductId };
                if (_busy.Contains(owner.GenerationId) || !removal && !owner.CanRetireInstallationIntent)
                    return plan with { Block = removal ? PendingRemoval : PendingPublication,
                        ProtectionVersion = owner.VersionLabel, ProtectionTitle = owner.Assignment.ProductTitle ?? owner.Assignment.ProductId };
                // On resumption the durable manual journal already records the
                // complete initial observation, before the first physical step.
                if (journal?.Receipt.GenerationId == owner.GenerationId) continue;
                if (!MatchesOverview(archive, _overview, ct, scope: [owner.Assignment.RelativePath]))
                    return plan with { Block = StaleMetadata };
                using var source = archive.OpenDirectory(owner.SourceDirectory);
                if (source == null || !MatchesFiles(archive, source, owner, historicalReceipt: true))
                    return plan with { Block = UnprovenIdentity,
                        ProtectionVersion = owner.VersionLabel, ProtectionTitle = owner.Assignment.ProductTitle ?? owner.Assignment.ProductId };
            }
            return null;
        }

        internal Task<ArchiveRemovalPlan> PrepareAsync(DownloadSettings selection, string product, string generation,
            Func<ArchivePackageKey, ArchiveUse> usage, CancellationToken ct = default) =>
            Task.Run(() => Prepare(selection, product, generation, usage, ct), ct);

        internal ArchiveRemovalPlan Prepare(DownloadSettings selection, string product, string generation,
            Func<ArchivePackageKey, ArchiveUse> usage, CancellationToken ct = default)
        {
            return Inspect(selection, product, generation, usage, ct, null);
        }

        private ArchiveRemovalPlan Inspect(DownloadSettings selection, string product, string generation,
            Func<ArchivePackageKey, ArchiveUse> usage, CancellationToken ct,
            Action<Archive, DirectoryHandle, ArchiveRemovalPlan, GogRemovalJournal?, HistoricalOriginalClosure[]>? execute)
        {
            ct.ThrowIfCancellationRequested();
            var manifest = _overview.Manifest;
            var journal = manifest.Document?.Removal;
            var receipt = _packages.GetValueOrDefault(generation);
            var key = new ArchivePackageKey(DownloadStore.Gog, manifest.ArchiveId ?? "", product, generation, receipt?.PackageRevision);
            var assignment = _assignments.GetValueOrDefault(product);
            var plan = new ArchiveRemovalPlan(key, manifest.Root ?? "", receipt?.SourceDirectory ?? "",
                assignment?.ProductTitle ?? product, receipt?.VersionLabel, receipt == null ? "" :
                GogInstallerArchive.GetPlatformName(receipt.Platform), receipt?.Language, receipt?.PackageRevision ?? "",
                UnknownPackage, ArchiveUse.None, [], null, BaseProduct: assignment?.BaseProductId);
            if (manifest.Status != GogArchiveManifestStatus.Ready)
                return plan with { Block = manifest.Status switch
                {
                    GogArchiveManifestStatus.VolumeMissing => VolumeUnavailable,
                    GogArchiveManifestStatus.VolumeDifferent or GogArchiveManifestStatus.Unconfirmed => VolumeMismatch,
                    GogArchiveManifestStatus.Unavailable => ReadFailure,
                    _ => ConflictingAssignment
                }};
            if (!_overview.CompleteScope || _overview.RequiresRecovery || _overview.ManifestStamp is not { } manifestStamp)
                return plan with { Block = StaleMetadata };
            if (receipt == null || assignment == null || !SameBinding(assignment, receipt.Assignment) ||
                receipt.ArchiveId != key.Archive) return plan;
            if (journal != null && journal.Receipt.GenerationId != generation)
                return Protect(plan, PendingRemoval, journal.Receipt);
            if (journal != null && IsCompletedRetirement(journal))
                return InspectCompletedRetirement(selection, plan, journal, usage, ct);
            var path = receipt.SourceDirectory;
            if (!IsRelativeDirectory(path) || !ContainsDirectory(assignment.RelativePath, path) ||
                receipt.Files.Any(p => !IsReceiptPart(p.RelativePath))) return plan with { Block = UnsafePath };
            if (receipt.IsFullyRemoved) return plan with { Block = AlreadyRemoved };
            if (_manifestBoundReview != null || _busy.Contains(generation))
                return Protect(plan, PendingRemoval, _manifestBoundReview ?? _blockingCleanup.GetValueOrDefault(generation) ?? receipt);
            if (receipt.Pending != null)
                return plan with { Block = PendingPublication };
            foreach (var owner in PendingInstallations(generation))
            {
                var pendingUse = usage(KeyFor(owner));
                if (owner.GenerationId == generation && pendingUse == ArchiveUse.SavePending)
                    return plan with { Block = InUse, Use = pendingUse };
                if (!owner.CanRetireInstallationIntent || pendingUse != ArchiveUse.None)
                    return plan with { Block = PendingPublication, Use = pendingUse,
                        ProtectionVersion = owner.VersionLabel, ProtectionTitle = owner.Assignment.ProductTitle ?? owner.Assignment.ProductId };
            }
            if (LocalInstallEntry(receipt) is not { } entry ||
                receipt.Files.Any(p => p.RelativePath != entry && !GogArchiveInstallerParts.IsPart(p.RelativePath) ||
                    _ignored.Contains((path, p.RelativePath)))) return plan with { Block = ConflictingAssignment };
            var installer = new GogArchiveInstallerReference(path, entry);
            if (_openOriginalFolders.TryGetValue(path, out var originalOwner)) return Protect(plan, PendingRemoval, originalOwner);
            foreach (var issue in _overview.Issues)
            {
                var folder = issue.Problem == GogArchiveReceiptProblem.MissingDirectory ? issue.RelativePath :
                    Path.GetDirectoryName(issue.RelativePath) is { Length: > 0 } parent ? parent : ".";
                if (ContainsDirectory(folder, path))
                    return plan with { Block = issue.Problem == GogArchiveReceiptProblem.PublicationPending
                        ? PendingPublication : ConflictingAssignment };
            }
            var use = usage(key);
            if (use != ArchiveUse.None) return plan with { Block = InUse, Use = use };
            try
            {
                using var archive = Open(selection);
                var binding = ObserveCheckBinding(archive);
                if (!IsSameArchive(archive, manifest) || binding != _overview.CheckBinding ||
                    binding.Mount is not { } mount || selection.GogCleanupFileSystem is { } fs && fs != binding.FileSystem)
                    return plan with { Block = VolumeMismatch };
                // Probe the existing lock without creating it. A reader running an installer
                // holds a shared lease. Never carry this short lock across a dialog.
                using var lease = archive.TryExistingLease(exclusive: true, out var exists);
                if (lease == null) return plan with { Block = exists ? ArchiveBusy : MissingLease };
                if (execute != null)
                {
                    var currentUse = usage(key);
                    if (currentUse != ArchiveUse.None) return plan with { Block = InUse, Use = currentUse };
                }
                if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != manifestStamp)
                    return plan with { Block = StaleMetadata };
                using var source = archive.OpenDirectory(path);
                if (source == null) return plan with { Block = DirectoryUnavailable };
                var parent = source.ObserveDirectory();
                var comparison = binding.FileSystem != null ? ArchiveBinding.Remounted : ArchiveBinding.Exact;
                if (receipt.SourceIdentity is { } owner && !ArchiveFileEvidence.SameEntry(owner, source.Identity, comparison))
                    return plan with { Block = UnprovenIdentity };
                var names = source.EnumerateNames().ToLookup(n => n, StringComparer.OrdinalIgnoreCase);
                if (!OwnersCurrent(archive, source, path, names, ct) ||
                    (ReceiptStamp(_overview, receipt) ?? (journal?.Progress.Phase == RemovalPhase.Metadata ? journal.Snapshot.Receipt : null)) is not { } metadata)
                    return plan with { Block = StaleMetadata };
                if (CheckSupersession(archive, plan, journal, usage, ct) is { } blocked)
                    return blocked;
                var decisions = ReadDecisions(archive, out var decisionStamp, out var authority);
                var decision = decisions.GetValueOrDefault(new(product, installer));
                if (decisions.Values.Any(d => !d.DirectPlans.IsDefaultOrEmpty &&
                    (d.Generation == generation || d.Key.Installer.Directory == path &&
                        (d.Key.Installer == installer || d.LocalParts.Any(p => receipt.Files.Any(f => f.RelativePath == p.Name))))))
                    return plan with { Block = InUse, Use = ArchiveUse.Installation };
                var parts = ImmutableArray.CreateBuilder<ArchiveRemovalFile>(receipt.Files.Length);
                var block = None;
                foreach (var part in receipt.Files.OrderBy(part => part.RelativePath == entry))
                {
                    ct.ThrowIfCancellationRequested();
                    var name = part.RelativePath;
                    var owners = _files.OtherOwners(generation, FromDirectory(path, name), part.FileIdentity.Identity);
                    if (owners == null || names[name].Any(other => other != name))
                        return plan with { Block = ConflictingAssignment };
                    var file = ArchiveRemovalFile.Observe(source, name, part.RecordedFileIdentity.Evidence, comparison,
                        receipt.SourceIdentity != null && binding.FileSystem != null, owners.Value, name == entry);
                    if (block == None)
                        block = file.State switch
                        {
                            ArchiveFileState.Unsafe => UnsafePath,
                            ArchiveFileState.Inaccessible => ReadFailure,
                            ArchiveFileState.Replaced => ReplacedFile,
                            ArchiveFileState.Unproven => UnprovenIdentity,
                            _ => file.Current.HasValue == names.Contains(name) ? None : StaleMetadata
                        };
                    parts.Add(file);
                }
                archive.VerifyLease();
                if (parent != source.ObserveDirectory() || archive.FindDirectory(path) != source.Identity ||
                    archive.Directory.ObserveFile(GogArchiveManifest.FileName) != manifestStamp ||
                    !SameDecisionFiles(archive, decisionStamp, authority)) return plan with { Block = StaleMetadata };
                if (block == None && parts.All(p => p.State == ArchiveFileState.Missing)) block = Orphaned;
                var work = ArchiveMetadataWork.RetirePackage | ArchiveMetadataWork.InvalidateChecks;
                if (assignment.BoundInstallers.Contains(installer) && !parts.Single(p => p.EntryPoint).Shared)
                    work |= ArchiveMetadataWork.ReleaseEntryBinding;
                if (_linked.Contains(generation) || !receipt.Replaces.IsEmpty || receipt.OriginalPublications().Any())
                    work |= ArchiveMetadataWork.DetachRelationships;
                if (decision?.Kind == GogOriginalDecisionKind.Approved &&
                    (decision.Generation == null || decision.Generation == generation)) work |= ArchiveMetadataWork.RetireApproval;
                plan = plan with
                {
                    Block = block, Files = parts.MoveToImmutable(), Metadata = work,
                    SupersedesCleanup = UnstartedCleanups(generation).Any(),
                    AbandonsInstallation = PendingInstallations(generation).Any(),
                    Registration = FromDirectory(assignment.RelativePath, receipt.FileName),
                    Snapshot = new(binding.Directory, mount, binding.FileSystem, parent, manifestStamp, metadata,
                        decisionStamp, authority)
                };
                if (journal != null)
                {
                    if (block is not (None or Orphaned)) return plan with { Block = Uncertain };
                    (plan, journal) = Resume(archive, source, plan, receipt, journal);
                }
                if (plan.CanPlan || plan.CanReturn)
                {
                    var history = plan.CanReturn ? [] : PlanHistoricalOriginalClosure(archive, _overview, receipt, decisions, usage);
                    if (history == null) return Protect(plan, PendingRemoval, receipt);
                    execute?.Invoke(archive, source, plan, journal, history);
                }
                return plan;
            }
            catch (GogArchiveVolumeException ex)
            {
                return plan with { Block = ex.Reason == DownloadReason.ArchiveVolumeMissing ? VolumeUnavailable : VolumeMismatch };
            }
            catch (IOException ex) when (IsUnsafeEntry(ex)) { return plan with { Block = UnsafePath }; }
            catch (InvalidDataException) { return plan with { Block = journal == null ? ConflictingAssignment : Uncertain }; }
            catch (Exception ex) when (IsFileError(ex))
            {
                return plan with { Block = ex is UnauthorizedAccessException or IOException { HResult: 1 or 13 }
                    ? AccessDenied : ReadFailure };
            }
        }

        private ArchiveRemovalPlan InspectCompletedRetirement(DownloadSettings settings, ArchiveRemovalPlan plan,
            GogRemovalJournal journal, Func<ArchivePackageKey, ArchiveUse> usage, CancellationToken ct)
        {
            var use = usage(plan.Key);
            if (use != ArchiveUse.None) return plan with { Block = InUse, Use = use };
            try
            {
                using var archive = Open(settings);
                using var lease = archive.TryExistingLease(exclusive: true, out var exists);
                if (lease == null) return plan with { Block = exists ? ArchiveBusy : MissingLease };
                var binding = ObserveCheckBinding(archive);
                if (binding != _overview.CheckBinding || binding.Mount == null || !MatchesOverview(archive, _overview, ct))
                    return plan with { Block = StaleMetadata };
                using var metadata = archive.OpenDirectory(journal.Receipt.Assignment.RelativePath);
                if (metadata == null) return plan with { Block = DirectoryUnavailable };
                return plan with
                {
                    Block = None, Files = journal.Selection, Operation = journal.Progress.Operation,
                    Registration = FromDirectory(journal.Receipt.Assignment.RelativePath, journal.Receipt.FileName),
                    Metadata = ArchiveMetadataWork.RetirePackage | ArchiveMetadataWork.ReleaseEntryBinding | ArchiveMetadataWork.InvalidateChecks,
                    Snapshot = new(binding.Directory, binding.Mount.Value, binding.FileSystem, metadata.ObserveDirectory(),
                        _overview.ManifestStamp!.Value, metadata.ObserveFile(journal.Receipt.FileName) ?? journal.Snapshot.Receipt,
                        archive.Directory.ObserveFile(OriginalsFile), archive.Directory.ObserveFile(OriginalAuthorityFile))
                };
            }
            catch (Exception ex) when (IsFileError(ex)) { return plan with { Block = ReadFailure }; }
        }

        // ValidateReceipt requires every owner to store its receipt in an assigned
        // ancestor of the payload. Check those names AND stamps, including in-place edits.
        private bool OwnersCurrent(Archive archive, DirectoryHandle source, string path,
            ILookup<string, string> names, CancellationToken ct)
        {
            for (var folder = path; ; folder = Path.GetDirectoryName(folder) is { Length: > 0 } p ? p : ".")
            {
                ct.ThrowIfCancellationRequested();
                if (_folders.Contains(folder))
                {
                    using var ancestor = folder == path ? null : archive.OpenDirectory(folder);
                    var directory = folder == path ? source : ancestor;
                    if (directory == null || !_overview.Directories.TryGetValue(folder, out var recorded) ||
                        directory.Identity != recorded.Stamp?.Identity) return false;
                    var listing = folder == path ? names.SelectMany(group => group) : directory.EnumerateNames();
                    if (listing.Count(IsReceiptName) != recorded.Metadata.Count ||
                        recorded.Metadata.Any(m => directory.ObserveFile(m.Name) != m.Stamp)) return false;
                }
                if (folder == ".") return true;
            }
        }
    }
}
