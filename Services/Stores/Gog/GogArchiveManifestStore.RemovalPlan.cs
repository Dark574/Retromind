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
        private readonly ILookup<string, (GogArchiveInstallerReference Reference, string Product)> _bindings;
        private readonly ILookup<string, GogArchivePackageReceipt> _sourcePackages;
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
            _bindings = _assignments.Values.SelectMany(a => a.BoundInstallers.Select(r => (Reference: r, Product: a.ProductId)))
                .ToLookup(pair => pair.Reference.Directory, StringComparer.OrdinalIgnoreCase);
            _sourcePackages = overview.Receipts.ToLookup(r => r.SourceDirectory, StringComparer.Ordinal);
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
                    if (link.Progress == null || IsPreflightOnly(link.Progress) || IsCompletedOriginalRemoval(link.Progress, link)) continue;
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

        // A missing file observed before any physical intent is not a recorded removal.
        // Failed, pending and uncertain steps may require physical recovery.
        private static bool CanSupersedeCleanup(GogArchivePackageReceipt receipt) =>
            !receipt.HasRemoval && receipt.RemovalHistory == null && receipt.Pending == null &&
            receipt.Cleanup is { } cleanup && IsPreflightOnly(cleanup);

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

            foreach (var owner in cleanups.Concat(installs).DistinctBy(r => r.GenerationId))
            {
                ct.ThrowIfCancellationRequested();
                bool removal = cleanups.Contains(owner);
                var other = usage(KeyFor(owner));
                if (other != ArchiveUse.None)
                    return plan with { Block = removal ? PendingRemoval : PendingPublication,
                        Use = other, ProtectionVersion = owner.VersionLabel, ProtectionTitle = owner.Assignment.ProductTitle ?? owner.Assignment.ProductId };
                if (_busy.Contains(owner.GenerationId) || !removal && !CanAbandonForRemoval(owner))
                    return Protect(plan, removal ? PendingRemoval : PendingPublication, owner);
                // Only the metadata is being retired. The former content and
                // file mode are irrelevant to the new, independently confirmed selection.
                if (journal?.Package != owner.GenerationId &&
                    !MatchesOverview(archive, _overview, ct, scope: [owner.Assignment.RelativePath]))
                    return plan with { Block = StaleMetadata };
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
            var selected = receipt == null && assignment != null ? FindUnregistered(assignment, generation) : null;
            var plan = new ArchiveRemovalPlan(key, manifest.Root ?? "", receipt?.SourceDirectory ?? selected?.Directory ?? "",
                assignment?.ProductTitle ?? product, receipt?.VersionLabel ?? (selected == null ? null :
                    GogArchiveImportNames.ReadImportName(selected.FileName, assignment?.ProductTitle).DisplayVersion), receipt == null ?
                    (selected != null && GogArchiveInstallerParts.IsWindowsEntry(selected.FileName) ? "windows" : "linux") :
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
            if (assignment == null || receipt == null && selected == null || receipt != null &&
                (!SameBinding(assignment, receipt.Assignment) || receipt.ArchiveId != key.Archive)) return plan;
            if (journal != null && (journal.Package != generation || journal.Product != product))
                return journal.Receipt is { } protectedReceipt ? Protect(plan, PendingRemoval, protectedReceipt) : plan with { Block = PendingRemoval };
            if (journal != null && IsCompletedRetirement(journal))
                return InspectCompletedRetirement(selection, plan, journal, usage, ct);
            var path = plan.Directory;
            if (!IsRelativeDirectory(path) || !ContainsDirectory(assignment.RelativePath, path) ||
                receipt?.Files.Any(p => !IsReceiptPart(p.RelativePath)) == true) return plan with { Block = UnsafePath };
            if (receipt?.IsFullyRemoved == true) return plan with { Block = AlreadyRemoved };
            if (_manifestBoundReview != null || _busy.Contains(generation))
                return Protect(plan, PendingRemoval, _manifestBoundReview ?? _blockingCleanup.GetValueOrDefault(generation) ?? receipt!);
            if (receipt?.Pending != null) return plan with { Block = PendingPublication };
            foreach (var owner in PendingInstallations(generation))
            {
                var pendingUse = usage(KeyFor(owner));
                if (owner.GenerationId == generation && pendingUse == ArchiveUse.SavePending)
                    return plan with { Block = InUse, Use = pendingUse };
                if (!CanAbandonForRemoval(owner) || pendingUse != ArchiveUse.None)
                    return plan with { Block = PendingPublication, Use = pendingUse,
                        ProtectionVersion = owner.VersionLabel, ProtectionTitle = owner.Assignment.ProductTitle ?? owner.Assignment.ProductId };
            }
            var entry = selected?.FileName ?? LocalInstallEntry(receipt!);
            if (entry == null || receipt?.Files.Any(p => p.RelativePath != entry && !GogArchiveInstallerParts.IsPart(p.RelativePath)) == true)
                return plan with { Block = ConflictingAssignment };
            var installer = new GogArchiveInstallerReference(path, entry);
            if (_openOriginalFolders.TryGetValue(path, out var originalOwner)) return Protect(plan, PendingRemoval, originalOwner);
            var issues = _overview.Issues.Where(issue => ContainsDirectory(
                issue.Problem == GogArchiveReceiptProblem.MissingDirectory ? issue.RelativePath : ParentOf(issue.RelativePath), path)).ToArray();
            if (issues.Any(issue => issue.Problem == GogArchiveReceiptProblem.PublicationPending))
                return plan with { Block = PendingPublication };
            var damagedIssue = issues is [{ Problem: GogArchiveReceiptProblem.Damaged or GogArchiveReceiptProblem.Conflicting }]
                ? issues[0] : null;
            if (issues.Any(issue => issue.Problem != GogArchiveReceiptProblem.MissingDirectory) &&
                (receipt != null || damagedIssue == null))
                return plan with { Block = ConflictingAssignment };
            var use = usage(key);
            if (use != ArchiveUse.None) return plan with { Block = InUse, Use = use };
            try
            {
                using var archive = Open(selection);
                var binding = ObserveCheckBinding(archive);
                if (!IsSameArchive(archive, manifest) || binding != _overview.CheckBinding ||
                    binding.Mount is not { } mount)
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
                using var opened = archive.OpenDirectory(path);
                var missingDirectory = opened == null;
                if (missingDirectory && (journal != null && !journal.Snapshot.SourceMissing ||
                    receipt == null && !assignment.BoundInstallers.Contains(installer))) return plan with { Block = DirectoryUnavailable };
                using var source = opened?.Duplicate() ?? archive.Directory.Duplicate();
                var parent = source.ObserveDirectory();
                var comparison = binding.FileSystem != null ? ArchiveBinding.Remounted : ArchiveBinding.Exact;
                // Legacy configurations bind only the volume marker. A copied marker
                // cannot identify the original directory on its own. Where available,
                // retain the directory binding until an explicit shared root is confirmed.
                if (!missingDirectory && selection.GameArchiveRoot == null && receipt?.SourceIdentity is { } legacyParent &&
                    !ArchiveFileEvidence.SameEntry(legacyParent, source.Identity, comparison))
                    return plan with { Block = VolumeMismatch };
                var names = (missingDirectory ? [] : source.EnumerateNames()).ToLookup(n => n, StringComparer.OrdinalIgnoreCase);
                var damaged = journal?.Binding?.DamagedReceipt ?? (damagedIssue == null ? null : Path.GetFileName(damagedIssue.RelativePath));
                GogArchivePackageReceipt? damagedReceipt = null;
                FileStamp? metadata;
                if (damaged != null)
                {
                    using var owner = archive.OpenDirectory(assignment.RelativePath);
                    if (owner == null || issues.Any(i => i.RelativePath != FromDirectory(assignment.RelativePath, damaged)))
                        return plan with { Block = ConflictingAssignment };
                    if (owner.ObserveFile(damaged) is { } observed)
                    {
                        damagedReceipt = ReadDamagedSelection(archive, owner, assignment, installer, damaged, observed);
                        if (damagedReceipt == null || _linked.Contains(damagedReceipt.GenerationId) || _busy.Contains(damagedReceipt.GenerationId) ||
                            _pendingPublications.ContainsKey(damagedReceipt.GenerationId)) return plan with { Block = ConflictingAssignment };
                        var actualUse = usage(KeyFor(damagedReceipt));
                        if (actualUse != ArchiveUse.None) return plan with { Block = InUse, Use = actualUse };
                        metadata = observed;
                    }
                    else if (journal?.Progress.Phase == RemovalPhase.Metadata) metadata = journal.Snapshot.Receipt;
                    else return plan with { Block = StaleMetadata };
                }
                else metadata = receipt == null ? journal?.Snapshot.Receipt ?? manifestStamp :
                    ReceiptStamp(_overview, receipt) ?? (journal?.Progress.Phase == RemovalPhase.Metadata ? journal.Snapshot.Receipt : null);
                if ((!missingDirectory ? !OwnersCurrent(archive, source, path, names, ct) :
                        !MatchesOverview(archive, _overview, ct, scope: [assignment.RelativePath])) || metadata == null)
                    return plan with { Block = StaleMetadata };
                if (CheckSupersession(archive, plan, journal, usage, ct) is { } blocked)
                    return blocked;
                var decisions = ReadDecisions(archive, out var decisionStamp, out var authority);
                var decision = decisions.GetValueOrDefault(new(product, installer));
                // Historical DirectPlans are not live users. The queue reservation and
                // the archive reader lease protect actual direct installations.
                var members = journal?.Selection.Select(file => file.Name) ?? (receipt ?? damagedReceipt)?.Files.Select(file => file.RelativePath) ??
                    UnregisteredNames(installer, names.SelectMany(group => group), decision);
                var parts = ImmutableArray.CreateBuilder<ArchiveRemovalFile>();
                var block = None;
                foreach (var name in members.OrderBy(name => name == entry))
                {
                    ct.ThrowIfCancellationRequested();
                    if (names[name].Any(other => other != name)) return plan with { Block = ConflictingAssignment };
                    var recorded = (receipt ?? damagedReceipt)?.Files.FirstOrDefault(part => part.RelativePath == name)?.RecordedFileIdentity.Evidence;
                    var file = missingDirectory
                        ? new ArchiveRemovalFile(name, recorded ?? new(default, false), null, ArchiveFileState.Missing, 0, name == entry)
                        : ArchiveRemovalFile.Observe(source, name, recorded, comparison, 0, name == entry);
                    if (receipt?.SourceIdentity is { } owner && file.Current != null &&
                        !ArchiveFileEvidence.SameEntry(owner, source.Identity, comparison)) file = file with { State = ArchiveFileState.Changed };
                    var owners = _files.OtherOwners(generation, FromDirectory(path, name), file.Current?.Identity, receipt == null);
                    if (owners == null) return plan with { Block = ConflictingAssignment };
                    // A distinct explicit assignment is an active claim, even without a receipt.
                    var otherBinding = _bindings[path].Any(b => b.Reference.FileName.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                        (b.Product != product || b.Reference != installer));
                    // Existing ignore decisions are retained. Unselected ignored companions stay untouched.
                    file = file with { OtherOwners = owners.Value + (otherBinding || name != entry && _ignored.Contains((path, name)) ? 1 : 0) };
                    if (block == None)
                        block = file.State switch
                        {
                            ArchiveFileState.Unsafe => UnsafePath,
                            ArchiveFileState.Inaccessible => ReadFailure,
                            _ => file.Current.HasValue == names.Contains(name) ? None : StaleMetadata
                        };
                    parts.Add(file);
                }
                archive.VerifyLease();
                if (parent != source.ObserveDirectory() || archive.FindDirectory(path) != (missingDirectory ? (EntryIdentity?)null : source.Identity) ||
                    archive.Directory.ObserveFile(GogArchiveManifest.FileName) != manifestStamp ||
                    !SameDecisionFiles(archive, decisionStamp, authority)) return plan with { Block = StaleMetadata };
                var work = ArchiveMetadataWork.InvalidateChecks;
                if (receipt != null || damaged != null) work |= ArchiveMetadataWork.RetirePackage;
                if (assignment.BoundInstallers.Contains(installer) && !parts.Single(p => p.EntryPoint).Shared)
                    work |= ArchiveMetadataWork.ReleaseEntryBinding;
                if (_linked.Contains(generation) || receipt != null && (!receipt.Replaces.IsEmpty || receipt.OriginalPublications().Any()))
                    work |= ArchiveMetadataWork.DetachRelationships;
                if (decision?.Kind == GogOriginalDecisionKind.Approved &&
                    (decision.Generation == null || decision.Generation == generation)) work |= ArchiveMetadataWork.RetireApproval;
                plan = plan with
                {
                    Block = block, Files = parts.ToImmutable(), Metadata = work,
                    SupersedesCleanup = UnstartedCleanups(generation).Any(),
                    AbandonsInstallation = PendingInstallations(generation).Any(),
                    Registration = damaged != null ? FromDirectory(assignment.RelativePath, damaged) :
                        receipt == null ? FromDirectory(path, entry) : FromDirectory(assignment.RelativePath, receipt.FileName),
                    Snapshot = new(binding.Directory, mount, binding.FileSystem, parent, manifestStamp, metadata.Value,
                        decisionStamp, authority, missingDirectory)
                };
                if (journal != null)
                {
                    if (block != None) return plan with { Block = Uncertain };
                    (plan, journal) = Resume(archive, source, plan, receipt, journal);
                }
                if (plan.CanPlan || plan.CanReturn)
                {
                    var history = plan.CanReturn || receipt == null ? [] : PlanHistoricalOriginalClosure(archive, _overview, receipt, decisions, usage);
                    if (history == null) return Protect(plan, PendingRemoval, receipt!);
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

        private static GogArchivePackageReceipt? ReadDamagedSelection(Archive archive, DirectoryHandle metadata,
            GogArchiveAssignment assignment, GogArchiveInstallerReference installer, string name, FileStamp stamp)
        {
            // A digest or old evidence field can be damaged while the exact registration
            // is still readable. Never guess a corrupted document's package or paths.
            if (!assignment.BoundInstallers.Contains(installer) || !IsReceiptName(name)) return null;
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(ReadStableMetadata(metadata, name, MaxReceiptBytes, stamp),
                    new System.Text.Json.JsonDocumentOptions { AllowDuplicateProperties = false });
                var receipt = System.Text.Json.JsonSerializer.Deserialize<GogArchivePackageReceipt>(document.RootElement.GetRawText(), JsonOptions);
                if (receipt == null || !GogArchivePackageReceipt.SupportsSchema(receipt.SchemaVersion) ||
                    receipt.ArchiveId != archive.Id || receipt.Assignment == null || !SameBinding(assignment, receipt.Assignment) ||
                    !IsHex(receipt.GenerationId, 64) || receipt.FileName != name || receipt.SourceDirectory != installer.Directory ||
                    receipt.Files.IsDefaultOrEmpty || receipt.Files.Any(file => file == null || !IsReceiptPart(file.RelativePath)) ||
                    receipt.Files.Select(file => file.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != receipt.Files.Length ||
                    LocalInstallEntry(receipt) != installer.FileName ||
                    receipt.Files.Any(file => file.RelativePath != installer.FileName &&
                        (!GogArchiveInstallerParts.IsWindowsEntry(installer.FileName) || !GogArchiveInstallerParts.IsPart(file.RelativePath) ||
                            GogArchiveInstallerParts.NameOwners(GogArchiveInstallerParts.IndexEntryPoints([installer.FileName]),
                                file.RelativePath).Length != 1)) ||
                    receipt.HasRemoval || receipt.Pending != null ||
                    receipt.Cleanup != null && !IsPreflightOnly(receipt.Cleanup) || receipt.OriginalPublications().Any()) return null;
                return receipt;
            }
            catch (Exception ex) when (IsFileError(ex) || ex is System.Text.Json.JsonException or InvalidDataException or ArgumentException) { return null; }
        }

        private GogArchiveInstallerReference? FindUnregistered(GogArchiveAssignment assignment, string key)
        {
            var prefix = assignment.ProductId + "/";
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var relative = key[prefix.Length..];
            var name = Path.GetFileName(relative);
            var directory = Path.GetDirectoryName(relative) ?? ".";
            var reference = new GogArchiveInstallerReference(directory, name);
            if (new GogRemovalBinding(assignment.ProductId, reference).Key != key ||
                !IsRelativeDirectory(directory) || !IsReceiptPart(name) || !IsInstallerEntry(name) ||
                !ContainsDirectory(assignment.RelativePath, directory)) return null;
            if (!assignment.BoundInstallers.Contains(reference) && (!assignment.HasDirectoryScope ||
                _assignments.Values.Any(other => other.ProductId != assignment.ProductId &&
                    other.HasDirectoryScope && ContainsDirectory(other.RelativePath, directory)))) return null;
            if (_bindings[directory].Any(b => b.Reference.FileName.Equals(name, StringComparison.OrdinalIgnoreCase) && b.Product != assignment.ProductId))
                return null;
            return reference;
        }

        private IEnumerable<string> UnregisteredNames(GogArchiveInstallerReference installer,
            IEnumerable<string> names, GogOriginalDecision? decision)
        {
            // Include the selected entry even when missing. A companion must match
            // uniquely, including other explicitly registered but missing entrypoints.
            var entries = GogArchiveInstallerParts.IndexEntryPoints(names.Append(installer.FileName)
                .Concat(_bindings[installer.Directory].Select(b => b.Reference.FileName))
                .Concat(_sourcePackages[installer.Directory]
                    .SelectMany(r => r.Files.Select(f => f.RelativePath))));
            var parts = GogArchiveInstallerParts.IsWindowsEntry(installer.FileName) ? names.Concat(decision?.LocalParts.Select(p => p.Name) ?? [])
                .Where(GogArchiveInstallerParts.IsPart)
                .Where(name => GogArchiveInstallerParts.NameOwners(entries, name) is [var owner] && owner == installer.FileName &&
                    !_ignored.Contains((installer.Directory, name))) : [];
            return parts.Append(installer.FileName).Distinct(StringComparer.Ordinal);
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
                using var metadata = archive.OpenDirectory(journal.Receipt!.Assignment.RelativePath);
                if (metadata == null) return plan with { Block = DirectoryUnavailable };
                return plan with
                {
                    Block = None, Files = journal.Selection, Operation = journal.Progress.Operation,
                    Registration = FromDirectory(journal.Receipt!.Assignment.RelativePath, journal.Receipt.FileName),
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
    private static bool IsPreflightOnly(GogArchiveCleanupProgress cleanup) => cleanup.Workspace == null &&
        cleanup.Steps.All(step => step.State is GogArchiveCleanupStepState.Changed or GogArchiveCleanupStepState.Shared or GogArchiveCleanupStepState.Missing &&
            step.Failure == GogArchiveCleanupFailure.None);

    private static bool CanAbandonForRemoval(GogArchivePackageReceipt receipt) =>
        receipt.Pending == null && !receipt.HasRemoval && (receipt.Cleanup == null || IsPreflightOnly(receipt.Cleanup)) &&
        receipt.OriginalPublications().All(p => p.Originals.All(link => link.Progress == null || IsPreflightOnly(link.Progress)));

}
