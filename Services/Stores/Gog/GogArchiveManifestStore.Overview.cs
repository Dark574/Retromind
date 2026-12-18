using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveReceiptObservation(string Name, LinuxFileSystemHelper.FileStamp Stamp);
internal sealed record GogArchiveDirectoryObservation(LinuxFileSystemHelper.FileStamp? Stamp,
    IReadOnlyList<GogArchiveReceiptObservation> Metadata, IReadOnlyList<string>? InstallerNames = null);
internal sealed record GogArchiveOverview(GogArchiveManifestSnapshot Manifest,
    IReadOnlyList<GogArchivePackageReceipt> Receipts, IReadOnlyList<GogArchiveReceiptIssue> Issues,
    IReadOnlyDictionary<string, GogArchiveDirectoryObservation> Directories,
    LinuxFileSystemHelper.FileStamp? ManifestStamp = null, bool RequiresRecovery = false)
{
    internal bool CompleteScope { get; init; }
    internal GogArchiveCheckBinding? CheckBinding { get; init; }
    internal bool CanCompare => !RequiresRecovery &&
        Manifest.Status is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing;
    internal int ReceiptReads => Directories.Values.Sum(directory => directory.Metadata.Count);

    // Compare observations already obtained by the two reads. This is a presentation
    // check, separate from the handle-relative checks required for archive operations.
    internal bool SameObservedMetadata(GogArchiveOverview other, bool includeDirectoryStamps = true) =>
        Manifest.Status == other.Manifest.Status && Manifest.ArchiveId == other.Manifest.ArchiveId &&
        Manifest.DirectoryIdentity == other.Manifest.DirectoryIdentity && ManifestStamp == other.ManifestStamp &&
        RequiresRecovery == other.RequiresRecovery && Directories.Count == other.Directories.Count &&
        Directories.All(pair => other.Directories.TryGetValue(pair.Key, out var observed) &&
            (!includeDirectoryStamps || pair.Value.Stamp == observed.Stamp) &&
            pair.Value.Metadata.OrderBy(entry => entry.Name, StringComparer.Ordinal)
                .SequenceEqual(observed.Metadata.OrderBy(entry => entry.Name, StringComparer.Ordinal)));
}

internal sealed partial class GogArchiveManifestStore
{
    internal Task<GogArchiveOverview> LoadOverviewAsync(DownloadSettings selection, CancellationToken ct = default,
        bool checkMissingReceipts = true) =>
        Task.Run(() =>
        {
            try
            {
                using var archive = Open(selection);
                return ReadOverview(archive, ct, checkMissingReceipts);
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                return new GogArchiveOverview(new(StatusFor(ex)), [], [],
                    new Dictionary<string, GogArchiveDirectoryObservation>());
            }
        }, ct);

    private static GogArchiveOverview ReadOverview(Archive archive, CancellationToken ct, bool checkMissingReceipts = true,
        IReadOnlySet<string>? integrityProducts = null, Dictionary<string, List<string>>? directoryEntries = null,
        Func<string, bool>? localDirectories = null, bool showRemoval = false)
    {
        var stamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
        // A targeted presentation scan checks directory identities in its own scope below.
        // Operational readers still validate all assignments.
        var manifest = Read(archive, verifyDirectories: localDirectories == null, showRemoval);
        var directories = new Dictionary<string, GogArchiveDirectoryObservation>(StringComparer.Ordinal);
        var receipts = new List<GogArchivePackageReceipt>();
        var issues = new List<GogArchiveReceiptIssue>();
        var result = new GogArchiveOverview(manifest, receipts, issues, directories, stamp,
            checkMissingReceipts && manifest.Status == GogArchiveManifestStatus.Missing && HasOrphanedArchiveReceipts(archive, ct))
        {
            CompleteScope = integrityProducts == null && localDirectories == null,
            CheckBinding = manifest.ArchiveId != null ? ObserveCheckBinding(archive) : null
        };
        if (!result.CanCompare)
            return result;

        var selected = manifest.Assignments.Where(entry => integrityProducts is not { Count: > 0 } ||
            integrityProducts.Contains(entry.ProductId));
        foreach (var path in selected.Select(entry => entry.RelativePath).Distinct(StringComparer.Ordinal)
            .Where(path => localDirectories?.Invoke(path) != false))
        {
            ct.ThrowIfCancellationRequested();
            List<string>? names = directoryEntries == null ? null : [];
            ReadPackagesInDirectory(archive, path, receipts, issues, ct, directories, names);
            if (names != null && directories[path].Stamp != null)
                directoryEntries!.Add(path, names);
        }
        var assignments = manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
        var bindings = integrityProducts == null ? new GogArchiveInstallerBindingIndex(manifest) : null;
        receipts.RemoveAll(receipt =>
        {
            var recorded = receipt.Assignment;
            if (integrityProducts is { Count: > 0 } && !integrityProducts.Contains(recorded.ProductId))
                return true;
            if (assignments.TryGetValue(recorded.ProductId, out var current) &&
                (integrityProducts != null ? current.RelativePath == recorded.RelativePath :
                    SameBinding(current, recorded) && bindings!.Includes(current, receipt.SourceDirectory,
                        receipt.Files.Select(file => file.RelativePath))))
                return false;
            issues.Add(new(FromDirectory(recorded.RelativePath, receipt.FileName),
                GogArchiveReceiptProblem.PreviousAssignment, recorded.ProductId));
            return true;
        });
        // Keep a selectable recovery row even across the receipt-unlink / final-manifest gap.
        if (manifest.Document?.Removal is { Progress.Phase: ArchiveRemoval.RemovalPhase.Metadata } pending &&
            receipts.All(r => r.GenerationId != pending.Receipt.GenerationId))
            receipts.Add(pending.Receipt);
        if (!MatchesOverview(archive, result, ct))
            throw new IOException("The archive metadata changed while the overview was read.");
        return result;
    }

    private static bool HasOrphanedArchiveReceipts(Archive archive, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(".");
        while (pending.TryPop(out var path))
        {
            ct.ThrowIfCancellationRequested();
            using var directory = archive.OpenDirectory(path) ?? throw new IOException("An archive directory changed.");
            foreach (var name in directory.EnumerateNames())
            {
                ct.ThrowIfCancellationRequested();
                if (IsReceiptName(name))
                    return true;
                if (!IsReserved(name) && directory.ReadEntry(name, out _) is { IsDirectory: true } child &&
                    child.MountId == directory.Identity.MountId && IsRelativeDirectory(FromDirectory(path, name)))
                    pending.Push(FromDirectory(path, name));
            }
        }
        archive.Verify();
        return false;
    }

    internal bool IsCurrentOverview(DownloadSettings selection, GogArchiveOverview overview, CancellationToken ct)
    {
        try
        {
            using var archive = Open(selection);
            return MatchesOverview(archive, overview, ct);
        }
        catch (Exception ex) when (IsFileError(ex)) { return false; }
    }

    private static bool MatchesOverview(Archive archive, GogArchiveOverview overview, CancellationToken ct,
        IReadOnlyDictionary<string, LinuxFileSystemHelper.FileStamp>? scannedDirectories = null,
        IReadOnlyCollection<string>? scope = null)
    {
        archive.Verify();
        if (!IsSameArchive(archive, overview.Manifest) ||
            archive.Directory.ObserveFile(GogArchiveManifest.FileName) != overview.ManifestStamp)
            return false;
        foreach (var (path, observed) in scope == null ? overview.Directories : scope.Select(path =>
            new KeyValuePair<string, GogArchiveDirectoryObservation>(path, overview.Directories[path])))
        {
            ct.ThrowIfCancellationRequested();
            using var directory = archive.OpenDirectory(path);
            var actual = directory?.ObserveDirectory();
            if (actual != observed.Stamp ||
                scannedDirectories != null && scannedDirectories.TryGetValue(path, out var scanned) && actual != scanned)
                return false;
            if (directory != null && observed.Metadata.Any(entry => directory.ObserveFile(entry.Name) != entry.Stamp))
                return false;
        }
        archive.Verify();
        return archive.Directory.ObserveFile(GogArchiveManifest.FileName) == overview.ManifestStamp;
    }
}
