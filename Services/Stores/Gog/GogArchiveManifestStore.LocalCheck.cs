using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveLocalStatus { Complete, Partial, Busy, Changed, Unavailable, Cancelled }
internal enum GogArchiveLocalFindingKind
{
    MissingDirectory, MissingInstaller, ChangedInstaller, InstallerCandidate, UnassignedDirectory, Unreadable
}

internal sealed record GogArchiveLocalFinding(GogArchiveLocalFindingKind Kind, string Path,
    GogArchiveAssignment? Assignment = null, long? Size = null, bool NeedsAssignment = false);

internal sealed record GogArchiveLocalCheck(GogArchiveTarget Target, GogArchiveLocalStatus Status,
    DateTimeOffset CheckedAt, IReadOnlyList<GogArchiveLocalFinding> Findings, int ProductCount = 0,
    GogArchiveManifestStatus? ManifestStatus = null);

internal sealed partial class GogArchiveManifestStore
{
    // Called by the library check on its background thread. Only the manifest and receipt
    // documents are opened for reading. Installer observations use handle-relative statx.
    internal GogArchiveLocalCheck CheckLocalInventory(DownloadSettings selection, CancellationToken ct)
    {
        var target = GogArchiveTarget.Capture(selection);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var archive = Open(selection);
            if (!WriterIdle(archive))
                return Result(GogArchiveLocalStatus.Busy);
            var overview = ReadOverview(archive, ct, checkMissingReceipts: false);
            if (!overview.CanCompare)
                return Result(GogArchiveLocalStatus.Unavailable, manifest: overview.Manifest.Status);

            var assignments = overview.Manifest.Assignments.ToLookup(entry => entry.RelativePath, StringComparer.Ordinal);
            var explicitlyBound = overview.Manifest.Assignments.SelectMany(assignment =>
                assignment.BoundInstallers.Select(reference => (reference, assignment)))
                .ToLookup(item => item.reference.Directory, StringComparer.Ordinal);
            var receipts = overview.Receipts.ToLookup(receipt => receipt.SourceDirectory, StringComparer.Ordinal);
            var removedOriginals = JournaledOriginalRemovals(overview).ToLookup(removed => removed.Key, removed => removed.Files);
            var findings = new List<GogArchiveLocalFinding>();
            var directories = new Dictionary<string, LinuxFileSystemHelper.FileStamp>(StringComparer.Ordinal);
            var unreadable = new HashSet<string>(StringComparer.Ordinal);
            foreach (var issue in overview.Issues.Where(item => item.Problem != GogArchiveReceiptProblem.MissingDirectory))
                AddUnreadable(issue.RelativePath);

            var pending = new Stack<string>();
            pending.Push(".");
            while (pending.TryPop(out var path))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var directory = archive.OpenDirectory(path);
                    if (directory == null)
                        return Result(GogArchiveLocalStatus.Changed);
                    var before = directory.ObserveDirectory();
                    directories.Add(path, before);
                    var recorded = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var receipt in receipts[path])
                    {
                        foreach (var part in ActiveParts(receipt))
                        {
                            ct.ThrowIfCancellationRequested();
                            recorded.Add(part.RelativePath);
                            CheckPart(directory, receipt, part);
                        }
                    }

                    var bindings = explicitlyBound[path].ToDictionary(item => item.reference.FileName, item => item.assignment,
                        StringComparer.Ordinal);
                    CheckBindings(path, directory);
                    var scope = FindDirectoryScope(path);
                    var unassigned = false;
                    foreach (var name in directory.EnumerateNames())
                    {
                        ct.ThrowIfCancellationRequested();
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
                                    pending.Push(relative);
                                else
                                    AddUnreadable(relative);
                            }
                            else if (GogArchiveInventory.LooksLikeInstaller(name))
                            {
                                if (!entry.Value.IsRegularFile || links != 1 || entry.Value.MountId != directory.Identity.MountId ||
                                    !IsReceiptPart(name))
                                {
                                    AddUnreadable(relative);
                                    continue;
                                }
                                var stamp = directory.ObserveFile(name);
                                if (stamp == null || stamp.Value.Identity != entry.Value)
                                    return Result(GogArchiveLocalStatus.Changed);
                                var binding = bindings.GetValueOrDefault(name);
                                var needsAssignment = binding == null && scope.Length == 0;
                                unassigned |= needsAssignment;
                                findings.Add(new(GogArchiveLocalFindingKind.InstallerCandidate, relative,
                                    binding ?? (scope.Length == 1 ? scope[0] : null), stamp.Value.Size, needsAssignment));
                            }
                        }
                        catch (Exception ex) when (IsFileError(ex)) { AddUnreadable(relative); }
                    }
                    if (unassigned && !assignments.Contains(path))
                        findings.Add(new(GogArchiveLocalFindingKind.UnassignedDirectory, path));
                    if (directory.ObserveDirectory() != before)
                        return Result(GogArchiveLocalStatus.Changed);
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException) { AddUnreadable(path); }
            }

            foreach (var assignment in overview.Manifest.Assignments)
            {
                ct.ThrowIfCancellationRequested();
                if (overview.Directories[assignment.RelativePath].Stamp == null &&
                    !unreadable.Contains(assignment.RelativePath))
                    findings.Add(new(GogArchiveLocalFindingKind.MissingDirectory, assignment.RelativePath, assignment));
            }
            foreach (var path in receipts.Select(group => group.Key).Concat(explicitlyBound.Select(group => group.Key))
                .Distinct(StringComparer.Ordinal).Where(path => !directories.ContainsKey(path)))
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
                        foreach (var part in ActiveParts(receipt))
                        {
                            ct.ThrowIfCancellationRequested();
                            findings.Add(new(GogArchiveLocalFindingKind.MissingInstaller,
                                FromDirectory(receipt.SourceDirectory, part.RelativePath), receipt.Assignment, part.Size));
                        }
                    CheckBindings(path, null);
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException) { AddUnreadable(path); }
            }

            // Do not hold a read lease during the potentially long walk. Detect active
            // publishers and changes to the manifest, receipts or visited directory entries.
            if (!WriterIdle(archive))
                return Result(GogArchiveLocalStatus.Busy);
            if (!MatchesOverview(archive, overview, ct))
                return Result(GogArchiveLocalStatus.Changed);
            foreach (var (path, stamp) in directories)
            {
                ct.ThrowIfCancellationRequested();
                using var directory = archive.OpenDirectory(path);
                if (directory?.ObserveDirectory() != stamp)
                    return Result(GogArchiveLocalStatus.Changed);
            }
            archive.Verify();
            if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != overview.ManifestStamp)
                return Result(GogArchiveLocalStatus.Changed);
            if (!WriterIdle(archive))
                return Result(GogArchiveLocalStatus.Busy);

            return Result(unreadable.Count == 0 ? GogArchiveLocalStatus.Complete : GogArchiveLocalStatus.Partial,
                findings.DistinctBy(item => (item.Kind, item.Path, item.Assignment?.ProductId))
                    .OrderBy(item => item.Kind).ThenBy(item => item.Path, StringComparer.Ordinal).ToArray(),
                overview.Manifest.Assignments.Length);

            void CheckPart(LinuxFileSystemHelper.DirectoryHandle directory, GogArchivePackageReceipt receipt, GogArchiveReceiptPart part)
            {
                var relative = FromDirectory(receipt.SourceDirectory, part.RelativePath);
                try
                {
                    var entry = directory.ReadEntry(part.RelativePath, out var links);
                    if (entry == null)
                        findings.Add(new(GogArchiveLocalFindingKind.MissingInstaller, relative, receipt.Assignment, part.Size));
                    else if (!entry.Value.IsRegularFile || links != 1 || entry.Value.MountId != directory.Identity.MountId ||
                        directory.ObserveFile(part.RelativePath) is not { } current ||
                        !SameLocalIdentity(part.FileIdentity.Identity, current.Identity) ||
                        part.FileIdentity with { Identity = current.Identity } != current ||
                        receipt.SourceIdentity is { } source && !SameLocalIdentity(source, directory.Identity))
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
                    if (receipts[path].Any(receipt => receipt.Files.Any(part => part.RelativePath == name)))
                        continue;
                    var relative = FromDirectory(path, name);
                    try
                    {
                        if (directory?.ReadEntry(name, out _) == null &&
                            !removedOriginals[new(assignment.ProductId, reference)].Any(files =>
                                directory == null || files.All(file => directory.ReadEntry(file, out _) == null)))
                            findings.Add(new(GogArchiveLocalFindingKind.MissingInstaller, relative, assignment));
                    }
                    catch (Exception ex) when (IsFileError(ex)) { AddUnreadable(relative); }
                }
            }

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

            void AddUnreadable(string path)
            {
                if (unreadable.Add(path))
                    findings.Add(new(GogArchiveLocalFindingKind.Unreadable, path));
            }
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return Result(GogArchiveLocalStatus.Unavailable, manifest: StatusFor(ex));
        }

        GogArchiveLocalCheck Result(GogArchiveLocalStatus status, IReadOnlyList<GogArchiveLocalFinding>? findings = null,
            int count = 0, GogArchiveManifestStatus? manifest = null) =>
            new(target, status, DateTimeOffset.Now, findings ?? [], count, manifest);
    }

    private static bool WriterIdle(Archive archive)
    {
        using var shared = archive.TryExistingLease(exclusive: false, out var exists);
        return shared != null || !exists;
    }

    private static bool SameLocalIdentity(LinuxFileSystemHelper.EntryIdentity recorded, LinuxFileSystemHelper.EntryIdentity current)
        => recorded with { MountId = current.MountId } == current;

    private static IEnumerable<GogArchiveReceiptPart> ActiveParts(GogArchivePackageReceipt receipt)
    {
        var removed = receipt.Cleanup?.Steps
            .Where(step => step.State == GogArchiveCleanupStepState.Removed).Select(step => step.Index).ToHashSet();
        for (var index = 0; index < receipt.Files.Length; index++)
            if (removed?.Contains(index) != true)
                yield return receipt.Files[index];
    }
}
