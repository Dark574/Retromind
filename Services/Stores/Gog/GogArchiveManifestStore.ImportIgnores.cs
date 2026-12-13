using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private sealed record ImportIgnoreChange(IReadOnlySet<GogArchiveInstallerReference> References, bool Remove,
        GogArchiveImportPreview? Preview);

    internal Task<GogArchiveManifestWriteResult> ChangeImportIgnoresAsync(DownloadSettings selection,
        GogArchiveManifestSnapshot expected, IEnumerable<GogArchiveInstallerReference> references, bool remove,
        GogArchiveImportPreview? preview, CancellationToken ct)
    {
        var change = new ImportIgnoreChange(references.ToHashSet(), remove, preview);
        return Task.Run(() => Change(selection, expected, null, null, restore: false, ct: ct, ignore: change), ct);
    }

    private static (GogArchiveManifestWriteStatus Status, ImmutableArray<GogArchiveIgnoredImport> Entries) ApplyIgnoreChange(
        Archive archive, GogArchiveManifestSnapshot current, ImportIgnoreChange change, CancellationToken ct)
    {
        if (change.References.Count == 0)
            return (GogArchiveManifestWriteStatus.InvalidAssignment, default);
        if (change.Remove)
        {
            var remaining = current.IgnoredImports.Where(entry => !change.References.Contains(entry.Reference)).ToImmutableArray();
            return current.IgnoredImports.Length - remaining.Length == change.References.Count
                ? (GogArchiveManifestWriteStatus.Saved, remaining) : (GogArchiveManifestWriteStatus.Stale, default);
        }

        if (change.Preview is not { } preview || !SameSnapshot(preview.Manifest, current) ||
            preview.ReadStatus is not (GogArchiveReadStatus.Available or GogArchiveReadStatus.Partial))
            return (GogArchiveManifestWriteStatus.Stale, default);
        var selected = IgnoreRows(change).ToArray();
        if (selected.Length != change.References.Count || selected.Any(row => !CanIgnoreImportRow(row)))
            return (GogArchiveManifestWriteStatus.Blocked, default);
        var additions = selected.Select(row => new GogArchiveIgnoredImport(row.Installer!.Reference.Directory,
            row.Installer.Files.ToImmutableArray())).ToArray();
        var entries = current.IgnoredImports.Concat(additions).OrderBy(entry => entry.RelativePath, StringComparer.Ordinal).ToImmutableArray();
        if (!ValidIgnoredImports(entries))
            return (GogArchiveManifestWriteStatus.InvalidAssignment, default);
        if (!IgnoreFilesCurrent(archive, change, ct))
            return (GogArchiveManifestWriteStatus.Stale, default);
        var paths = additions.SelectMany(entry => entry.Files.Select(name => new GogArchiveInstallerReference(entry.Directory, name))).ToHashSet();
        if (current.Assignments.SelectMany(assignment => assignment.BoundInstallers).Any(paths.Contains))
            return (GogArchiveManifestWriteStatus.Blocked, default);

        var receipts = new List<GogArchivePackageReceipt>();
        var issues = new List<GogArchiveReceiptIssue>();
        foreach (var directory in additions.SelectMany(entry => ReceiptDirectories(entry.Directory)).Distinct(StringComparer.Ordinal))
            ReadPackagesInDirectory(archive, directory, receipts, issues, ct);
        if (issues.Count > 0 || receipts.Any(receipt => receipt.Files.Any(file => paths.Contains(new(receipt.SourceDirectory, file.RelativePath)))))
            return (GogArchiveManifestWriteStatus.Blocked, default);
        return (GogArchiveManifestWriteStatus.Saved, entries);

        static IEnumerable<string> ReceiptDirectories(string directory)
        {
            while (directory != ".")
            {
                yield return directory;
                var separator = directory.LastIndexOf('/');
                directory = separator < 0 ? "." : directory[..separator];
            }
            yield return ".";
        }
    }

    internal static bool CanIgnoreImportRow(GogArchiveImportRow row) =>
        row.Installer is { PrimaryIdentity: not null } && row.Status != GogArchiveImportStatus.Confirmed &&
        !row.Hints.HasFlag(GogArchiveImportHint.Receipt) && !row.IsRegisteredInstaller;

    internal static ILookup<string, string> EffectiveIgnoredImportFiles(GogArchiveManifest? manifest,
        IReadOnlyList<GogArchivePackageReceipt> receipts)
    {
        if (manifest is not { IgnoredImports.IsDefaultOrEmpty: false })
            return Enumerable.Empty<string>().ToLookup(name => name);

        // A confirmed set binding or an existing package receipt takes precedence, even
        // if a restored manifest contains both that evidence and an older ignore entry.
        var protectedFiles = manifest.Assignments.SelectMany(assignment => assignment.BoundInstallers)
            .Concat(receipts.SelectMany(receipt => receipt.Files.Select(file =>
                new GogArchiveInstallerReference(receipt.SourceDirectory, file.RelativePath)))).ToHashSet();
        return manifest.IgnoredImports
            .Where(entry => !entry.Files.Any(name => protectedFiles.Contains(new(entry.Directory, name))))
            .SelectMany(entry => entry.Files.Select(name => (entry.Directory, Name: name)))
            .ToLookup(file => file.Directory, file => file.Name, FileSystemPathIdentity.Comparer);
    }

    private static IEnumerable<GogArchiveImportRow> IgnoreRows(ImportIgnoreChange change) =>
        change.Preview?.Rows.Where(row => row.Installer is { } installer &&
            change.References.Contains(installer.Reference)) ?? [];

    private static bool IgnoreFilesCurrent(Archive archive, ImportIgnoreChange change, CancellationToken ct)
    {
        if (change.Remove)
            return true;
        foreach (var row in IgnoreRows(change))
        {
            ct.ThrowIfCancellationRequested();
            var installer = row.Installer!;
            var path = installer.Reference.Directory;
            using var directory = archive.OpenDirectory(path);
            if (directory == null || !change.Preview!.Directories.TryGetValue(path, out var identity) || directory.Identity != identity)
                return false;
            foreach (var file in installer.Files)
                if (directory.ReadEntry(file, out var links) is not { IsRegularFile: true } actual || links != 1 ||
                    actual.MountId != directory.Identity.MountId ||
                    file == installer.Reference.FileName && actual != installer.PrimaryIdentity)
                    return false;
        }
        return true;
    }

    private static bool ValidIgnoredImports(IEnumerable<GogArchiveIgnoredImport> entries)
    {
        var paths = new HashSet<GogArchiveInstallerReference>();
        return entries.All(entry => entry != null && IsRelativeDirectory(entry.Directory) &&
            !entry.Files.IsDefaultOrEmpty && entry.Files.All(name => IsReceiptPart(name) && paths.Add(new(entry.Directory, name))));
    }

    private static bool SameIgnoredImports(IEnumerable<GogArchiveIgnoredImport> first,
        IEnumerable<GogArchiveIgnoredImport> second) =>
        first.SequenceEqual(second, IgnoredImportComparer.Instance);

    private sealed class IgnoredImportComparer : IEqualityComparer<GogArchiveIgnoredImport>
    {
        internal static readonly IgnoredImportComparer Instance = new();
        public bool Equals(GogArchiveIgnoredImport? x, GogArchiveIgnoredImport? y) =>
            ReferenceEquals(x, y) || x != null && y != null && x.Directory == y.Directory && x.Files.SequenceEqual(y.Files);
        public int GetHashCode(GogArchiveIgnoredImport obj) => obj.Reference.GetHashCode();
    }
}
