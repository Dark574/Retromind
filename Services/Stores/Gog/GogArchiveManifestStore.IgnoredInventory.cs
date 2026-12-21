using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveIgnoredState { Present, Partial, Missing, Changed, Unknown, Conflict }
internal enum GogArchiveIgnoredProblem { None, Missing, Permission, Unsafe, Unreadable, Changed, Hardlink }

internal sealed record GogArchiveIgnoredPart(string Name, GogArchiveIgnoredProblem Problem, FileStamp? Stamp = null, uint Links = 0);
internal sealed record GogArchiveIgnoredRow(GogArchiveIgnoredImport Entry, GogArchiveIgnoredPart[] Parts,
    bool Conflict, bool ReceiptUncertain, EntryIdentity? Directory, string? ProductTitle = null)
{
    internal bool HasUnassessableParts => ReceiptUncertain || Parts.Any(p =>
        p.Problem is GogArchiveIgnoredProblem.Permission or GogArchiveIgnoredProblem.Unsafe
            or GogArchiveIgnoredProblem.Unreadable or GogArchiveIgnoredProblem.Hardlink);
    internal GogArchiveIgnoredState State => Conflict ? GogArchiveIgnoredState.Conflict :
        HasUnassessableParts ? GogArchiveIgnoredState.Unknown :
        Parts.All(p => p.Problem == GogArchiveIgnoredProblem.Missing) ? GogArchiveIgnoredState.Missing :
        Parts.Any(p => p.Problem == GogArchiveIgnoredProblem.Missing) ? GogArchiveIgnoredState.Partial :
        Parts.Any(p => p.Problem == GogArchiveIgnoredProblem.Changed) ? GogArchiveIgnoredState.Changed : GogArchiveIgnoredState.Present;
    internal bool HasMissing => State is GogArchiveIgnoredState.Missing or GogArchiveIgnoredState.Partial;
}
internal sealed record GogArchiveIgnoredInventory(GogArchiveLocalStatus Status, GogArchiveManifestSnapshot? Manifest,
    GogArchiveIgnoredRow[] Rows);

internal sealed partial class GogArchiveManifestStore
{
    internal Task<GogArchiveIgnoredInventory> ReadIgnoredInventoryAsync(DownloadSettings selection,
        GogArchiveManifestSnapshot? expected, GogArchiveLocalObservation? previous, CancellationToken ct) => Task.Run<GogArchiveIgnoredInventory>(() =>
    {
        try
        {
            using var archive = Open(selection);
            using var lease = archive.TryExistingLease(false, out var exists);
            if (exists && lease == null)
                return new(GogArchiveLocalStatus.Busy, null, []);
            var current = Read(archive, verifyDirectories: false);
            if (current.Status != GogArchiveManifestStatus.Ready)
                return new(GogArchiveLocalStatus.Unavailable, current, []);
            if (expected != null)
            {
                if (!IsSameArchive(archive, expected) || !SameSnapshot(current, expected))
                    return new(GogArchiveLocalStatus.Changed, null, []);
                // The overview already owns this immutable snapshot. Keep the same
                // document while displaying observations instead of a second full manifest.
                current = expected;
            }
            var stamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
            if (stamp?.Identity != current.PrimaryIdentity) return new(GogArchiveLocalStatus.Changed, null, []);
            previous ??= checks?.ReadLocalObservation(GogArchiveTarget.Capture(selection));
            var binding = previous == null ? null : ObserveCheckBinding(archive);
            if (binding?.Continues(previous?.Binding) != true)
                previous = null;
            var rows = ReadIgnoredRows(archive, current, current.IgnoredImports, previous, binding, ct);
            archive.Verify();
            if (stamp == null || archive.Directory.ObserveFile(GogArchiveManifest.FileName) != stamp)
                return new(GogArchiveLocalStatus.Changed, null, []);
            return new(rows.Any(row => row.HasUnassessableParts)
                ? GogArchiveLocalStatus.Partial : GogArchiveLocalStatus.Complete, current, rows);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return new(GogArchiveLocalStatus.Unavailable, new(StatusFor(ex)), []);
        }
    }, ct);

    private static GogArchiveIgnoredRow[] ReadIgnoredRows(Archive archive, GogArchiveManifestSnapshot manifest,
        IEnumerable<GogArchiveIgnoredImport> entries, GogArchiveLocalObservation? previous, GogArchiveCheckBinding? binding,
        CancellationToken ct)
    {
        var groups = entries.GroupBy(entry => entry.Directory, StringComparer.Ordinal).ToArray();
        var receipts = new List<GogArchivePackageReceipt>();
        var uncertain = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scope in groups.SelectMany(group => IgnoreReceiptDirectories(group.Key)).Distinct(StringComparer.Ordinal))
        {
            var issues = new List<GogArchiveReceiptIssue>();
            try { ReadPackagesInDirectory(archive, scope, receipts, issues, ct); }
            catch (Exception ex) when (IsFileError(ex)) { uncertain.Add(scope); }
            if (issues.Count != 0) uncertain.Add(scope);
        }
        var effective = EffectiveIgnoredImportFiles(manifest.Document, receipts);
        var owners = manifest.Assignments.SelectMany(assignment => assignment.BoundInstallers.Select(reference =>
                (Reference: reference, Assignment: assignment)))
            .Concat(receipts.SelectMany(receipt => receipt.Files.Select(file =>
                (Reference: new GogArchiveInstallerReference(receipt.SourceDirectory, file.RelativePath), Assignment: receipt.Assignment))))
            .ToLookup(item => item.Reference, item => item.Assignment);
        string? ProductTitle(GogArchiveIgnoredImport entry)
        {
            var products = entry.Files.SelectMany(name => owners[new(entry.Directory, name)])
                .DistinctBy(assignment => assignment.ProductId).Take(2).ToArray();
            return products is [var product] ? product.ProductTitle : null;
        }
        var rows = new List<GogArchiveIgnoredRow>();
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            var folder = group.Key;
            var effectiveNames = effective[folder].ToHashSet(StringComparer.Ordinal);
            var receiptUncertain = IgnoreReceiptDirectories(folder).Any(uncertain.Contains);
            var start = rows.Count;
            try
            {
                using var directory = archive.OpenDirectory(folder);
                var before = directory?.ObserveDirectory();
                if (before is { } mode && (!ReadableMode(mode) || (mode.Mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0))
                    throw new UnauthorizedAccessException("The ignored directory cannot be read.");
                foreach (var entry in group)
                {
                    ct.ThrowIfCancellationRequested();
                    var parts = entry.Files.Select(name => ObserveIgnoredPart(directory, folder, name, previous, binding)).ToArray();
                    var conflict = entry.Files.Any(name => !effectiveNames.Contains(name));
                    rows.Add(new(entry, parts, conflict, receiptUncertain, directory?.Identity,
                        conflict ? ProductTitle(entry) : null));
                }
                if (directory != null && (directory.ObserveDirectory() != before || archive.FindDirectory(folder) != directory.Identity))
                    throw new IOException("The ignored directory changed.");
                if (directory == null && archive.FindDirectory(folder) != null)
                    throw new IOException("The ignored directory appeared.");
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                rows.RemoveRange(start, rows.Count - start);
                foreach (var entry in group)
                {
                    var conflict = entry.Files.Any(name => !effectiveNames.Contains(name));
                    rows.Add(new(entry, entry.Files.Select(name => new GogArchiveIgnoredPart(name, IgnoredProblem(ex))).ToArray(),
                        conflict, true, null, conflict ? ProductTitle(entry) : null));
                }
            }
        }
        return rows.ToArray();
    }

    private static GogArchiveIgnoredPart ObserveIgnoredPart(DirectoryHandle? directory, string folder, string name,
        GogArchiveLocalObservation? previous, GogArchiveCheckBinding? binding)
    {
        if (directory == null) return new(name, GogArchiveIgnoredProblem.Missing);
        try
        {
            var entry = directory.ReadEntry(name, out var links);
            if (entry == null) return new(name, GogArchiveIgnoredProblem.Missing);
            if (!entry.Value.IsRegularFile || entry.Value.MountId != directory.Identity.MountId)
                return new(name, GogArchiveIgnoredProblem.Unsafe);
            if (directory.ObserveFileForDisplay(name) is not { } stamp || stamp.Identity != entry ||
                directory.ReadEntry(name, out var afterLinks) != entry || links != afterLinks)
                return new(name, GogArchiveIgnoredProblem.Unreadable);
            var problem = links != 1 ? GogArchiveIgnoredProblem.Hardlink : !ReadableMode(stamp)
                ? GogArchiveIgnoredProblem.Permission : GogArchiveIgnoredProblem.None;
            if (problem == GogArchiveIgnoredProblem.None && previous?.Directories.TryGetValue(folder, out var old) == true &&
                old.IgnoredFiles?.TryGetValue(name, out var saved) == true &&
                binding?.Continues(old.Binding ?? previous.Binding) == true &&
                !binding.Matches(stamp, saved, old.Binding ?? previous.Binding))
                problem = GogArchiveIgnoredProblem.Changed;
            return new(name, problem, stamp, links);
        }
        catch (Exception ex) when (IsFileError(ex)) { return new(name, IgnoredProblem(ex)); }
    }

    private static GogArchiveIgnoredProblem IgnoredProblem(Exception ex) =>
        ex is UnauthorizedAccessException || ex.Data["LinuxErrno"] is 13 or 1 || ex is IOException { HResult: 13 or 1 } ? GogArchiveIgnoredProblem.Permission :
        ex is IOException io && IsUnsafeEntry(io) ? GogArchiveIgnoredProblem.Unsafe : GogArchiveIgnoredProblem.Unreadable;

    private static IEnumerable<string> IgnoreReceiptDirectories(string directory)
    {
        while (directory != ".")
        {
            yield return directory;
            var separator = directory.LastIndexOf('/');
            directory = separator < 0 ? "." : directory[..separator];
        }
        yield return ".";
    }

    private static bool ReviewedIgnoresCurrent(Archive archive, GogArchiveManifestSnapshot manifest,
        IReadOnlyDictionary<GogArchiveInstallerReference, GogArchiveIgnoredRow> reviewed, CancellationToken ct)
    {
        var selected = manifest.IgnoredImports.Where(entry => reviewed.ContainsKey(entry.Reference)).ToArray();
        if (selected.Length != reviewed.Count) return false;
        return ReadIgnoredRows(archive, manifest, selected, null, null, ct).All(row =>
        {
            var old = reviewed[row.Entry.Reference];
            return row.Directory == old.Directory && row.Conflict == old.Conflict &&
                row.ReceiptUncertain == old.ReceiptUncertain && row.Parts.Length == old.Parts.Length &&
                row.Parts.Zip(old.Parts).All(pair => pair.First == pair.Second ||
                    pair.Second.Problem == GogArchiveIgnoredProblem.Changed &&
                    pair.First == (pair.Second with { Problem = GogArchiveIgnoredProblem.None }));
        });
    }

    internal Task<string?> ResolveIgnoredFolderAsync(DownloadSettings selection, GogArchiveManifestSnapshot expected,
        GogArchiveInstallerReference reference, CancellationToken ct) => Task.Run(() =>
    {
        try
        {
            using var archive = Open(selection);
            if (!IsSameArchive(archive, expected) || !SameSnapshot(Read(archive, verifyDirectories: false), expected) ||
                !expected.IgnoredImports.Any(entry => entry.Reference == reference) || archive.FindDirectory(reference.Directory) == null)
                return null;
            archive.Verify();
            return Path.GetFullPath(reference.Directory, archive.Root);
        }
        catch (Exception ex) when (IsFileError(ex)) { return null; }
    }, ct);
}
