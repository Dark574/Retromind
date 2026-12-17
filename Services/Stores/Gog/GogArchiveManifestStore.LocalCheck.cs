using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveLocalStatus { Complete, Partial, Busy, Changed, Unavailable, Cancelled, Running }
internal enum GogArchiveLocalFindingKind
{
    MissingDirectory, MissingInstaller, ChangedInstaller, InstallerCandidate, UnassignedDirectory, Unreadable, PublicationPending
}

internal sealed record GogArchiveLocalFinding(GogArchiveLocalFindingKind Kind, string Path,
    GogArchiveAssignment? Assignment = null, long? Size = null, bool NeedsAssignment = false, GogArchiveLocalSet? Installer = null,
    string? ScopeDirectory = null);

internal sealed record GogArchiveLocalSet(IReadOnlyList<string> Parts, bool HasExplicitBinding, bool AdditionalPart, bool HasNumberingGap);

internal readonly record struct GogArchiveLocalProgress(bool CheckingFiles, int Directories = 0, string? ProductTitle = null);

internal sealed record GogArchiveLocalCheck(GogArchiveTarget Target, GogArchiveLocalStatus Status,
    DateTimeOffset CheckedAt, IReadOnlyList<GogArchiveLocalFinding> Findings, int ProductCount = 0,
    GogArchiveManifestStatus? ManifestStatus = null, GogArchiveOverview? Overview = null)
{
    internal GogArchiveLocalObservation? Observation { get; init; }
    internal IReadOnlySet<string>? SkippedChildren { get; init; }
}

internal sealed partial class GogArchiveManifestStore
{
    // Called by the library check on its background thread. Only the manifest and receipt
    // documents are opened for reading. Installer observations use handle-relative statx.
    internal GogArchiveLocalCheck CheckLocalInventory(DownloadSettings selection, CancellationToken ct, bool captureObservation = false,
        IProgress<GogArchiveLocalProgress>? progress = null) =>
        CheckLocalInventory(selection, ct, captureObservation, progress, null, null);

    private GogArchiveLocalCheck CheckLocalInventory(DownloadSettings selection, CancellationToken ct,
        bool captureObservation, IProgress<GogArchiveLocalProgress>? progress, IReadOnlySet<string>? roots, Archive? held)
    {
        var target = GogArchiveTarget.Capture(selection);
        GogArchiveOverview? overview = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var opened = held == null ? Open(selection) : null;
            var archive = held ?? opened!;
            if (held == null && !WriterIdle(archive))
                return Result(GogArchiveLocalStatus.Busy);
            var ancestors = new HashSet<string>(StringComparer.Ordinal);
            if (roots != null)
                foreach (var root in roots)
                    for (var path = root; path != "."; path = Parent(path))
                        ancestors.Add(Parent(path));
            bool InScope(string path) => roots == null || roots.Contains(path) || roots.Any(root => root != "." && ContainsDirectory(root, path));
            bool Inspect(string path) => InScope(path) || ancestors.Contains(path);
            var directoryEntries = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            overview = ReadOverview(archive, ct, checkMissingReceipts: false, directoryEntries: directoryEntries,
                localDirectories: roots == null ? null : Inspect);
            if (!overview.CanCompare)
                return Result(GogArchiveLocalStatus.Unavailable, manifest: overview.Manifest.Status);
            var prior = captureObservation ? checks?.ReadLocalObservation(target) : null;
            var checkBinding = overview.CheckBinding;
            if (checkBinding?.Continues(prior?.Binding) != true)
                prior = null;
            var previousCandidates = (prior?.Findings ?? []).Where(finding => finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate)
                .SelectMany(finding => finding.Installer?.Parts ?? [finding.Path])
                .ToLookup(Parent, Path.GetFileName, StringComparer.Ordinal);

            var assignments = overview.Manifest.Assignments.ToLookup(entry => entry.RelativePath, StringComparer.Ordinal);
            var explicitlyBound = overview.Manifest.Assignments.SelectMany(assignment =>
                assignment.BoundInstallers.Select(reference => (reference, assignment)))
                .ToLookup(item => item.reference.Directory, StringComparer.Ordinal);
            var receipts = overview.Receipts.ToLookup(receipt => receipt.SourceDirectory, StringComparer.Ordinal);
            var removedOriginals = CompletedOriginalRemovals(overview.Receipts);
            var ignoredFiles = EffectiveIgnoredImportFiles(overview.Manifest.Document, overview.Receipts);
            var findings = new List<GogArchiveLocalFinding>();
            var directories = new Dictionary<string, LinuxFileSystemHelper.FileStamp>(StringComparer.Ordinal);
            var observedFiles = new Dictionary<string, Dictionary<string, LinuxFileSystemHelper.FileStamp?>>(StringComparer.Ordinal);
            var otherFiles = new Dictionary<string, (Dictionary<string, LinuxFileSystemHelper.FileStamp?> Ignored,
                Dictionary<string, LinuxFileSystemHelper.FileStamp?>? Unmanaged, bool Unconfirmed, string[]? UnconfirmedCandidates)>(StringComparer.Ordinal);
            var unreadable = new HashSet<string>(StringComparer.Ordinal);
            var unpublishedNames = PendingParts(overview.Issues);
            var unreadableReceipts = overview.Issues.Where(MayBeDamagedPublication).ToArray();
            foreach (var issue in overview.Issues.Where(item => item.Problem != GogArchiveReceiptProblem.MissingDirectory))
            {
                if (issue.Pending is { } publication)
                    findings.Add(new(GogArchiveLocalFindingKind.PublicationPending, publication.SourceDirectory, publication.Assignment));
                else
                    AddUnreadable(issue.RelativePath);
            }

            var hasOrphanedReceipts = false;
            var checkedDirectories = 0;
            var reportedProduct = false;
            var lastProgress = Stopwatch.GetTimestamp();
            progress?.Report(new(true));
            var pending = new Stack<string>();
            pending.Push(".");
            var skippedChildren = new HashSet<string>(StringComparer.Ordinal);
            while (pending.TryPop(out var path))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var directory = archive.OpenDirectory(path);
                    if (directory == null)
                        return Result(GogArchiveLocalStatus.Changed);
                    var before = directory.ObserveDirectory();
                    if (overview.Directories.TryGetValue(path, out var initial) && before != initial.Stamp)
                        return Result(GogArchiveLocalStatus.Changed);
                    directories.Add(path, before);
                    var scope = FindDirectoryScope(path);
                    if (progress != null && (!reportedProduct || Stopwatch.GetElapsedTime(lastProgress).TotalMilliseconds >= 125))
                    {
                        var product = assignments[path].FirstOrDefault() ?? explicitlyBound[path].FirstOrDefault().assignment ??
                            receipts[path].FirstOrDefault()?.Assignment ?? scope.FirstOrDefault();
                        if (product != null || reportedProduct)
                        {
                            progress.Report(new(true, checkedDirectories, product?.ProductTitle ?? product?.ProductId));
                            reportedProduct = true;
                            lastProgress = Stopwatch.GetTimestamp();
                        }
                    }
                    var recorded = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var receipt in receipts[path])
                    {
                        foreach (var part in receipt.ActiveParts())
                        {
                            ct.ThrowIfCancellationRequested();
                            recorded.Add(part.RelativePath);
                            CheckPart(directory, receipt, part);
                        }
                    }

                    var bindings = explicitlyBound[path].ToDictionary(item => item.reference.FileName, item => item.assignment,
                        StringComparer.Ordinal);
                    var ignoredHere = ignoredFiles.Contains(path)
                        ? ignoredFiles[path].ToHashSet(FileSystemPathIdentity.Comparer) : null;
                    var previous = prior?.Directories.GetValueOrDefault(path);
                    var previousBinding = previous?.Binding ?? prior?.Binding;
                    var ignored = new Dictionary<string, LinuxFileSystemHelper.FileStamp?>(FileSystemPathIdentity.Comparer);
                    var unmanaged = new Dictionary<string, LinuxFileSystemHelper.FileStamp?>(StringComparer.Ordinal);
                    var unconfirmed = false;
                    CheckBindings(path, directory);
                    var candidates = new Dictionary<string, long>(StringComparer.Ordinal);
                    var unsafeInstallers = new List<string>();
                    foreach (var name in directoryEntries.Remove(path, out var cached) ? cached : directory.EnumerateNames())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (overview.Manifest.Status == GogArchiveManifestStatus.Missing && IsReceiptName(name))
                            hasOrphanedReceipts = true;
                        if (IsReserved(name) || recorded.Contains(name))
                            continue;
                        var relative = FromDirectory(path, name);
                        try
                        {
                            var entry = directory.ReadEntry(name, out var links);
                            if (entry == null)
                                return Result(GogArchiveLocalStatus.Changed);
                            if (entry.Value.IsDirectory)
                            {
                                if (entry.Value.MountId == directory.Identity.MountId && IsRelativeDirectory(relative))
                                {
                                    if (Inspect(relative))
                                        pending.Push(relative);
                                    else
                                        skippedChildren.Add(relative);
                                }
                                else
                                    AddUnreadable(relative);
                            }
                            else if (GogArchiveInventory.LooksLikeInstaller(name))
                            {
                                if (!entry.Value.IsRegularFile || links != 1 || entry.Value.MountId != directory.Identity.MountId ||
                                    !IsReceiptPart(name))
                                {
                                    unsafeInstallers.Add(name);
                                    AddUnreadable(relative);
                                    continue;
                                }
                                var stamp = directory.ObserveFile(name);
                                if (stamp == null || stamp.Value.Identity != entry.Value)
                                    return Result(GogArchiveLocalStatus.Changed);
                                if (IsUnpublished(path, name))
                                    continue;
                                if (ignoredHere?.Contains(name) == true)
                                {
                                    if (previous?.IgnoredFiles?.TryGetValue(name, out var saved) == true)
                                    {
                                        if (!MatchesPrior(stamp, saved))
                                        {
                                            ignored[name] = saved is { } old && previousBinding != null && checkBinding != null
                                                ? old with { Identity = previousBinding.InPreviousMount(old.Identity, checkBinding) ?? old.Identity }
                                                : saved;
                                            Observe(path, name, stamp);
                                            candidates.Add(name, stamp.Value.Size);
                                            continue;
                                        }
                                    }
                                    else if (roots != null)
                                    {
                                        unconfirmed = true;
                                        Observe(path, name, stamp);
                                        continue;
                                    }
                                    ignored[name] = stamp;
                                    Observe(path, name, stamp);
                                    continue;
                                }
                                Observe(path, name, stamp);
                                candidates.Add(name, stamp.Value.Size);
                            }
                            else if (captureObservation)
                            {
                                if (entry.Value.IsRegularFile && links == 1 && entry.Value.MountId == directory.Identity.MountId &&
                                    IsReceiptPart(name))
                                    unmanaged[name] = directory.ObserveFile(name);
                                else if (roots != null)
                                    unconfirmed = true;
                            }
                        }
                        catch (Exception ex) when (IsFileError(ex))
                        {
                            if (GogArchiveInventory.LooksLikeInstaller(name))
                                unsafeInstallers.Add(name);
                            AddUnreadable(relative);
                        }
                    }
                    if (captureObservation)
                    {
                        foreach (var name in ignoredHere ?? [])
                            if (!ignored.ContainsKey(name) && !candidates.ContainsKey(name) &&
                                directory.ReadEntry(name, out _) == null)
                            {
                                ignored[name] = previous?.IgnoredFiles?.GetValueOrDefault(name);
                                Observe(path, name, null);
                                unconfirmed |= ignored[name] != null && roots != null;
                            }
                        var lastUnmanaged = previous?.UnmanagedFiles;
                        var unmanagedChanged = roots != null && (lastUnmanaged == null ? unmanaged.Count > 0 :
                            unmanaged.Count != lastUnmanaged.Count || unmanaged.Any(file =>
                                !lastUnmanaged.TryGetValue(file.Key, out var old) || !MatchesPrior(file.Value, old)));
                        var missingCandidates = roots == null ? [] : previousCandidates[path].Concat(previous?.UnconfirmedCandidates ?? [])
                            .OfType<string>().Distinct(StringComparer.Ordinal)
                            .Where(name => !recorded.Contains(name) && !candidates.ContainsKey(name) &&
                                ignoredHere?.Contains(name) != true && !IsUnpublished(path, name)).ToArray();
                        otherFiles[path] = (ignored, unmanagedChanged ? lastUnmanaged : unmanaged,
                            unconfirmed || unmanagedChanged || missingCandidates.Length > 0, missingCandidates);
                    }

                    bool MatchesPrior(LinuxFileSystemHelper.FileStamp? actual, LinuxFileSystemHelper.FileStamp? saved) =>
                        previousBinding != null && checkBinding?.Matches(actual, saved, previousBinding) == true;

                    var entryPoints = GogArchiveInstallerParts.IndexEntryPoints(candidates.Keys.Concat(bindings.Keys)
                        .Concat(recorded).Concat(unsafeInstallers).Concat(ignoredHere ?? []));
                    var attached = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var part in candidates.Keys.Where(GogArchiveInstallerParts.IsPart))
                    {
                        if (!bindings.ContainsKey(part) &&
                            GogArchiveInstallerParts.NameOwners(entryPoints, part) is [var owner] &&
                            GogArchiveInstallerParts.IsWindowsEntry(owner) && candidates.ContainsKey(owner))
                            attached.Add(part, owner);
                    }
                    var members = attached.ToLookup(entry => entry.Value, entry => entry.Key, StringComparer.Ordinal);
                    var unassigned = false;
                    foreach (var (name, size) in candidates)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (attached.ContainsKey(name))
                            continue;
                        var binding = bindings.GetValueOrDefault(name);
                        var additionalPart = binding == null && GogArchiveInstallerParts.IsPart(name);
                        var assignment = binding ?? (!additionalPart && scope.Length == 1 ? scope[0] : null);
                        var needsAssignment = additionalPart || binding == null && scope.Length == 0;
                        var parts = members[name].Order(StringComparer.Ordinal).ToArray();
                        var installer = new GogArchiveLocalSet([FromDirectory(path, name), .. parts.Select(part => FromDirectory(path, part))],
                            binding != null, additionalPart, GogArchiveInstallerParts.HasNumberingGap(name, parts));
                        unassigned |= needsAssignment;
                        findings.Add(new(GogArchiveLocalFindingKind.InstallerCandidate, FromDirectory(path, name),
                            assignment, size, needsAssignment, installer));
                    }
                    if (unassigned && !assignments.Contains(path))
                        findings.Add(new(GogArchiveLocalFindingKind.UnassignedDirectory, path));
                    if (directory.ObserveDirectory() != before)
                        return Result(GogArchiveLocalStatus.Changed);
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.LocalCheckDirectoryListed, path);
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException) { AddUnreadable(path, path); }
                checkedDirectories++;
            }
            if (hasOrphanedReceipts)
                overview = overview with { RequiresRecovery = true };
            progress?.Report(new(true, checkedDirectories));

            foreach (var assignment in overview.Manifest.Assignments.Where(assignment => Inspect(assignment.RelativePath)))
            {
                ct.ThrowIfCancellationRequested();
                if (overview.Directories[assignment.RelativePath].Stamp == null &&
                    !unreadable.Contains(assignment.RelativePath))
                    findings.Add(new(GogArchiveLocalFindingKind.MissingDirectory, assignment.RelativePath, assignment));
            }
            foreach (var path in receipts.Select(group => group.Key).Concat(explicitlyBound.Select(group => group.Key))
                .Distinct(StringComparer.Ordinal).Where(path => Inspect(path) && !directories.ContainsKey(path)))
            {
                ct.ThrowIfCancellationRequested();
                // Confirm absence through the same safe path traversal. A path we could not
                // inspect cannot be reported as missing.
                try
                {
                    using var source = archive.OpenDirectory(path);
                    if (source != null)
                    {
                        if (unreadable.Contains(path))
                            continue;
                        return Result(GogArchiveLocalStatus.Changed);
                    }
                    foreach (var receipt in receipts[path])
                        foreach (var part in receipt.ActiveParts())
                        {
                            ct.ThrowIfCancellationRequested();
                            findings.Add(new(GogArchiveLocalFindingKind.MissingInstaller,
                                FromDirectory(receipt.SourceDirectory, part.RelativePath), receipt.Assignment, part.Size));
                        }
                    CheckBindings(path, null);
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException) { AddUnreadable(path, path); }
            }

            // Do not hold a read lease during the potentially long walk. Detect active
            // publishers and changes to the manifest, receipts or visited directory entries.
            if (held == null && !WriterIdle(archive))
                return Result(GogArchiveLocalStatus.Busy);
            if (!MatchesOverview(archive, overview, ct, directories))
                return Result(GogArchiveLocalStatus.Changed);
            foreach (var (path, stamp) in directories)
            {
                ct.ThrowIfCancellationRequested();
                if (overview.Directories.ContainsKey(path))
                    continue;
                using var directory = archive.OpenDirectory(path);
                if (directory?.ObserveDirectory() != stamp)
                    return Result(GogArchiveLocalStatus.Changed);
            }
            archive.Verify();
            if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != overview.ManifestStamp)
                return Result(GogArchiveLocalStatus.Changed);
            if (held == null && !WriterIdle(archive))
                return Result(GogArchiveLocalStatus.Busy);

            var result = Result(unreadable.Count == 0 && !findings.Any(finding => finding.Kind == GogArchiveLocalFindingKind.PublicationPending)
                    ? GogArchiveLocalStatus.Complete : GogArchiveLocalStatus.Partial,
                findings.DistinctBy(item => (item.Kind, item.Path, item.Assignment?.ProductId))
                    .OrderBy(item => item.Kind).ThenBy(item => item.Path, StringComparer.Ordinal).ToArray(),
                overview.Manifest.Assignments.Length);
            if (captureObservation && checkBinding != null)
            {
                var context = new LocalCheckScope(overview);
                var unreadableScopes = roots == null ? [] : findings.Where(finding => finding.Kind == GogArchiveLocalFindingKind.Unreadable)
                    .Select(FindingDirectory).Where(Inspect).ToHashSet(StringComparer.Ordinal);
                var observations = directories.Keys.Concat(overview.Directories.Keys)
                    .Concat(explicitlyBound.Select(group => group.Key).Where(Inspect))
                    .Concat(receipts.Select(group => group.Key).Where(Inspect)).Concat(unreadableScopes)
                    .Distinct(StringComparer.Ordinal).ToDictionary(path => path, path => new GogArchiveLocalDirectory(
                        directories.TryGetValue(path, out var stamp) ? stamp : null, context.Key(path), context.Products(path),
                        observedFiles.GetValueOrDefault(path) ?? new(StringComparer.Ordinal),
                        IgnoredFiles: otherFiles.GetValueOrDefault(path).Ignored, UnmanagedFiles: otherFiles.GetValueOrDefault(path).Unmanaged,
                        UnconfirmedExternalChanges: otherFiles.GetValueOrDefault(path).Unconfirmed || unreadableScopes.Contains(path),
                        UnconfirmedCandidates: otherFiles.GetValueOrDefault(path).UnconfirmedCandidates), StringComparer.Ordinal);
                result = result with { Observation = new(checkBinding, result.CheckedAt, result.Status,
                    overview.Manifest.Assignments.Where(assignment => InScope(assignment.RelativePath) &&
                        (roots == null || assignment.RelativePath != "."))
                        .Select(assignment => assignment.ProductId).ToArray(), observations, result.Findings.ToArray()),
                    SkippedChildren = skippedChildren };
            }
            return result;

            void CheckPart(LinuxFileSystemHelper.DirectoryHandle directory, GogArchivePackageReceipt receipt, GogArchiveReceiptPart part)
            {
                var relative = FromDirectory(receipt.SourceDirectory, part.RelativePath);
                try
                {
                    var entry = directory.ReadEntry(part.RelativePath, out var links);
                    var current = entry is { IsRegularFile: true } && links == 1 && entry.Value.MountId == directory.Identity.MountId
                        ? directory.ObserveFile(part.RelativePath) : null;
                    Observe(receipt.SourceDirectory, part.RelativePath, current);
                    if (entry == null)
                        findings.Add(new(GogArchiveLocalFindingKind.MissingInstaller, relative, receipt.Assignment, part.Size));
                    else if (!entry.Value.IsRegularFile || links != 1 || entry.Value.MountId != directory.Identity.MountId ||
                        current is not { } stamp || !part.RecordedFileIdentity.MatchesLocalObservation(stamp) ||
                        receipt.SourceIdentity is { } source && !GogArchiveRecordedFileStamp.SameLocalIdentity(source, directory.Identity))
                        findings.Add(new(GogArchiveLocalFindingKind.ChangedInstaller, relative, receipt.Assignment, part.Size));
                }
                catch (Exception ex) when (IsFileError(ex)) { AddUnreadable(relative); }
            }

            void CheckBindings(string path, LinuxFileSystemHelper.DirectoryHandle? directory)
            {
                foreach (var (reference, assignment) in explicitlyBound[path])
                {
                    ct.ThrowIfCancellationRequested();
                    var name = reference.FileName;
                    if (receipts[path].Any(receipt => receipt.Files.Any(part => part.RelativePath == name)) ||
                        IsUnpublished(path, name))
                        continue;
                    var relative = FromDirectory(path, name);
                    try
                    {
                        if (captureObservation)
                            Observe(path, name, directory?.ObserveFile(name));
                        if (directory?.ReadEntry(name, out _) == null &&
                            (!removedOriginals.TryGetValue(new(assignment.ProductId, reference), out var files) ||
                                directory != null && files.Any(file => directory.ReadEntry(file, out _) != null)))
                            findings.Add(new(GogArchiveLocalFindingKind.MissingInstaller, relative, assignment));
                    }
                    catch (Exception ex) when (IsFileError(ex)) { AddUnreadable(relative); }
                }
            }

            void Observe(string directory, string name, LinuxFileSystemHelper.FileStamp? stamp)
            {
                if (!captureObservation)
                    return;
                if (!observedFiles.TryGetValue(directory, out var files))
                    observedFiles.Add(directory, files = new(StringComparer.Ordinal));
                files[name] = stamp;
            }

            bool IsUnpublished(string path, string name) =>
                unpublishedNames[path].Contains(name, StringComparer.OrdinalIgnoreCase) ||
                IsUnpublishedArchivePath(unreadableReceipts, path, [name]);

            GogArchiveAssignment[] FindDirectoryScope(string path)
            {
                // A verified directory-wide binding applies to nested installer folders as well.
                while (true)
                {
                    var scope = assignments[path].Where(assignment => assignment.HasDirectoryScope).ToArray();
                    if (scope.Length != 0 || path == ".")
                        return scope;
                    path = Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent : ".";
                }
            }

            void AddUnreadable(string path, string? scope = null)
            {
                if (unreadable.Add(path))
                    findings.Add(new(GogArchiveLocalFindingKind.Unreadable, path, ScopeDirectory: scope));
            }
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return Result(GogArchiveLocalStatus.Unavailable, manifest: StatusFor(ex));
        }

        GogArchiveLocalCheck Result(GogArchiveLocalStatus status, IReadOnlyList<GogArchiveLocalFinding>? findings = null,
            int count = 0, GogArchiveManifestStatus? manifest = null) =>
            new(target, status, DateTimeOffset.Now, findings ?? [], count, manifest, overview);
    }

    private static bool WriterIdle(Archive archive)
    {
        using var shared = archive.TryExistingLease(exclusive: false, out var exists);
        return shared != null || !exists;
    }
}
