using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using static Retromind.Services.Stores.Gog.GogArchiveInstallerParts;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveScanGapReason { AccessDenied, OtherVolume, UnsafeEntry, UnreadableEntry, UnreadableFolder, MissingFolder }
internal sealed record GogArchiveScanGap(string Path, GogArchiveScanGapReason Reason);

internal sealed record GogArchivePendingVerification(GogArchiveLocalStatus Status,
    ILookup<string, GogArchiveInstallerReference?> Installers, IReadOnlyList<GogArchivePackageReceipt> Unchanged,
    IReadOnlyList<GogArchiveInstallerReference> Sets, IReadOnlyList<GogArchiveScanGap> Unscanned);

public sealed partial class GogArchiveInventory
{
    internal Task<GogArchivePendingVerification> FindPendingVerificationAsync(GogArchiveManifestStore store,
        DownloadSettings settings, GogArchiveManifestSnapshot manifest, string? productId, CancellationToken ct) => Task.Run(() =>
        new Scan(auth, library, installer, new(FileSystemPathIdentity.Comparer), null, null, null, ct)
            .FindPendingVerification(this, store, settings, manifest, productId), ct);

    private sealed partial class Scan
    {
        private bool IsUnchangedVerificationGroup(string productId, GogInstallService.ArchiveProductMetadata product,
            GogInstallService.ArchiveGroup group)
        {
            if (adoption?.IsResuming != true || string.IsNullOrEmpty(group.Id) || !group.HasConsistentFileList ||
                group.Parts.Any(part => part.Size is not > 0) ||
                product.Groups.Count(other => other.Id == group.Id && other.Platform == group.Platform &&
                    other.Language == group.Language && other.Version == group.Version) != 1)
                return false;
            // A group with the same catalogue identity and sizes still needs resolving if it
            // could describe a pending local set. GOG may reuse group IDs or advertise rounded sizes.
            var matches = adoption.UnchangedProductReceipts(productId).Where(receipt =>
                receipt.Evidence == GogArchiveReceiptEvidence.Provider && receipt.GroupId == group.Id &&
                receipt.Platform == group.Platform && receipt.Language == group.Language && receipt.VersionLabel == group.Version &&
                receipt.Files.Length == group.Parts.Length && receipt.Files.Zip(group.Parts,
                    (file, part) => MatchesImportSize(part.Size, file.Size, allowRounded: true)).All(matches => matches)).Take(2).ToArray();
            if (matches is not [var unchanged])
                return false;

            var pending = adoption.PendingInstallers(productId).ToArray();
            return pending.Length > 0 && pending.All(reference =>
                (reference.Directory != unchanged.SourceDirectory || unchanged.Files.All(file => file.RelativePath != reference.FileName)) &&
                _folders.GetValueOrDefault(reference.Directory)?.Files.GetValueOrDefault(reference.FileName) is { } entry &&
                group.Parts.All(part => !MatchesImportSize(part.Size, entry.Size, allowRounded: true)));
        }

        internal GogArchivePendingVerification FindPendingVerification(GogArchiveInventory inventory, GogArchiveManifestStore store,
            DownloadSettings settings, GogArchiveManifestSnapshot manifest, string? productId)
        {
            var pending = new HashSet<(string Product, GogArchiveInstallerReference Reference)>();
            var unchanged = new List<GogArchivePackageReceipt>();
            var gaps = new List<GogArchiveScanGap>();
            try
            {
                var (status, receipts, matched, retired, removedOriginals, issues) =
                    store.ReadImportVerificationEvidence(settings, manifest, productId, ct);
                if (status != GogArchiveLocalStatus.Complete)
                    return Result(status);
                unchanged.AddRange(matched);
                var assignments = manifest.Assignments.Where(assignment => productId == null || productId == assignment.ProductId).ToArray();
                if (assignments.Length == 0)
                    return Result(GogArchiveLocalStatus.Complete);
                var current = unchanged.ToLookup(receipt => (receipt.Assignment.ProductId, receipt.SourceDirectory));
                var coveredGenerations = unchanged.Select(receipt => receipt.GenerationId).ToHashSet(StringComparer.Ordinal);
                var recorded = receipts.ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);
                var removedFiles = retired.SelectMany(receipt => receipt.RemovedPartIndices
                    .Select(index => (receipt.Assignment.ProductId, receipt.SourceDirectory, receipt.Files[index].RelativePath))).ToHashSet();
                var bindings = manifest.Assignments.SelectMany(assignment => assignment.BoundInstallers)
                    .ToLookup(reference => reference.Directory, FileSystemPathIdentity.Comparer);
                var folderScopes = assignments.Where(assignment => assignment.HasDirectoryScope)
                    .Select(assignment => assignment.RelativePath).Distinct(StringComparer.Ordinal).ToArray();
                var sources = assignments.Select(assignment => assignment.RelativePath)
                    .Concat(assignments.SelectMany(assignment => assignment.BoundInstallers.Select(reference => reference.Directory)))
                    .Concat(assignments.SelectMany(assignment => recorded[assignment.ProductId].Select(receipt => receipt.SourceDirectory)))
                    .ToHashSet(StringComparer.Ordinal);
                var paths = new HashSet<string>(StringComparer.Ordinal) { "." };
                foreach (var target in sources)
                {
                    var path = target;
                    while (paths.Add(path))
                        path = ParentOf(path);
                }
                EnumerateArchive(settings, path => paths.Contains(path) || folderScopes.Any(scope =>
                    GogArchiveManifestStore.ContainsDirectory(scope, path)), gaps);
                if (_root.Entry != manifest.DirectoryIdentity || !FileSystemPathIdentity.Equals(_root.Path, manifest.Root))
                    return Result(GogArchiveLocalStatus.Changed);
                foreach (var receipt in receipts)
                    if (_folders.TryGetValue(receipt.SourceDirectory, out var folder))
                        foreach (var file in receipt.ActiveParts())
                            folder.AddReceiptPart(file.RelativePath, receipt.Assignment.ProductId);
                ExcludeUnpublishedFiles(issues);
                var receiptOwners = receipts.SelectMany(receipt => receipt.ActiveParts().Select(file =>
                    (receipt.SourceDirectory, Name: file.RelativePath, receipt.Assignment.ProductId)))
                    .ToLookup(item => (item.SourceDirectory, item.Name), item => item.ProductId);
                ApplyIgnoredImports(manifest, receipts);
                gaps.RemoveAll(gap => IsIgnoredImport(ParentOf(gap.Path), [Path.GetFileName(gap.Path)]) ||
                    !paths.Contains(gap.Path) && !folderScopes.Any(scope => GogArchiveManifestStore.ContainsDirectory(scope, gap.Path)) &&
                    !(LooksLikeInstaller(gap.Path) && sources.Contains(ParentOf(gap.Path))));
                foreach (var source in sources.OrderBy(path => path.Length))
                    if (!_folders.ContainsKey(source) && !gaps.Any(gap => GogArchiveManifestStore.ContainsDirectory(gap.Path, source)))
                        gaps.Add(new(source, GogArchiveScanGapReason.MissingFolder));
                var unreadable = gaps.Select(gap => gap.Path).ToHashSet(StringComparer.Ordinal);

                var sets = _folders.Values.ToDictionary(folder => folder.RelativePath,
                    folder => ImportSets(folder, bindings).Select(set => set.Installer).OfType<GogArchiveLocalInstallerSet>().ToArray(),
                    StringComparer.Ordinal);
                foreach (var assignment in assignments)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var reference in assignment.BoundInstallers)
                    {
                        var local = sets.GetValueOrDefault(reference.Directory)?.FirstOrDefault(set => set.Reference == reference);
                        if (local == null && (removedOriginals.Contains(new(assignment.ProductId, reference)) ||
                            removedFiles.Contains((assignment.ProductId, reference.Directory, reference.FileName))))
                            continue;
                        if (CanCheck(reference) && !Covered(assignment.ProductId, reference, local?.Files ?? [reference.FileName]))
                            pending.Add((assignment.ProductId, reference));
                    }
                    foreach (var receipt in recorded[assignment.ProductId])
                    {
                        if (coveredGenerations.Contains(receipt.GenerationId))
                            continue;
                        var names = receipt.Files.Select(file => file.RelativePath).ToArray();
                        var reference = assignment.BoundInstallers.FirstOrDefault(reference => reference.Directory == receipt.SourceDirectory &&
                            names.Contains(reference.FileName, StringComparer.Ordinal)) ??
                            new(receipt.SourceDirectory, names.FirstOrDefault(name => LooksLikeInstaller(name) && !IsPart(name)) ?? names[0]);
                        if (CanCheck(reference) && !Covered(assignment.ProductId, reference, names))
                            pending.Add((assignment.ProductId, reference));
                    }
                }

                var directoryAssignments = manifest.Assignments.Where(assignment => assignment.HasDirectoryScope)
                    .ToLookup(assignment => assignment.RelativePath, StringComparer.Ordinal);
                var installerBindings = new GogArchiveInstallerBindingIndex(manifest);
                foreach (var (path, installers) in sets)
                {
                    ct.ThrowIfCancellationRequested();
                    if (installers.Length == 0)
                        continue;
                    var scope = path;
                    // For nested sets, use the nearest confirmed folder assignment.
                    while (scope != "." && !directoryAssignments.Contains(scope))
                        scope = Path.GetDirectoryName(scope) is { Length: > 0 } parent ? parent : ".";
                    foreach (var assignment in directoryAssignments[scope].Where(assignment => productId == null || productId == assignment.ProductId))
                        foreach (var set in installers)
                        {
                            if (!IsIgnoredImport(path, set.Files) && !Covered(assignment.ProductId, set.Reference, set.Files) &&
                                !receiptOwners[(path, set.Reference.FileName)].Any(owner => owner != assignment.ProductId) &&
                                installerBindings.Includes(assignment, path, set.Files))
                                pending.Add((assignment.ProductId, set.Reference));
                        }
                }
                VerifyArchive(session: null);
                inventory.DropDisappearedImportIssues(settings, manifest, productId, item => _folders.TryGetValue(item.Source, out var folder) &&
                    !unreadable.Contains(item.Source) && Names(item).All(name =>
                        !folder.Files.ContainsKey(name) && !folder.Skipped.Contains(name) &&
                        !bindings[item.Source].Contains(new(item.Source, name))));
                return Result(gaps.Count == 0 && _readStatus != GogArchiveReadStatus.Partial
                    ? GogArchiveLocalStatus.Complete : GogArchiveLocalStatus.Partial);

                bool CanCheck(GogArchiveInstallerReference reference) =>
                    _folders.TryGetValue(reference.Directory, out var folder) &&
                    (folder.ImportReceiptFiles.ContainsKey(reference.FileName) ||
                        !GogArchiveManifestStore.IsUnpublishedArchivePath(issues, reference.Directory, [reference.FileName])) &&
                    !unreadable.Contains(reference.Directory == "." ? reference.FileName :
                        Path.Combine(reference.Directory, reference.FileName)) &&
                    (!unreadable.Contains(reference.Directory) || folder.Files.ContainsKey(reference.FileName));

                bool Covered(string id, GogArchiveInstallerReference reference, IReadOnlyList<string> names) =>
                    current[(id, reference.Directory)].Any(receipt =>
                        receipt.Files.Any(file => file.RelativePath == reference.FileName) &&
                        names.All(name => receipt.Files.Any(file => file.RelativePath == name)));
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                return Result(GogArchiveLocalStatus.Unavailable);
            }

            GogArchivePendingVerification Result(GogArchiveLocalStatus status) => new(status,
                pending.ToLookup(item => item.Product, item => (GogArchiveInstallerReference?)item.Reference, StringComparer.Ordinal),
                unchanged, pending.Select(item => item.Reference).Distinct().OrderBy(reference => reference.Directory, StringComparer.Ordinal)
                    .ThenBy(reference => reference.FileName, StringComparer.Ordinal).ToArray(),
                gaps.Distinct().OrderBy(gap => gap.Path, StringComparer.Ordinal).ToArray());

            static string ParentOf(string path) => Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent : ".";
        }
    }
}
