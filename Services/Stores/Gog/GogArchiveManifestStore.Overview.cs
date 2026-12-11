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
    IReadOnlyList<GogArchiveReceiptObservation> Metadata);
internal sealed record GogArchiveOverview(GogArchiveManifestSnapshot Manifest,
    IReadOnlyList<GogArchivePackageReceipt> Receipts, IReadOnlyList<GogArchiveReceiptIssue> Issues,
    IReadOnlyDictionary<string, GogArchiveDirectoryObservation> Directories,
    LinuxFileSystemHelper.FileStamp? ManifestStamp = null, bool RequiresRecovery = false)
{
    internal bool CanCompare => !RequiresRecovery &&
        Manifest.Status is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing;
    internal int ReceiptReads => Directories.Values.Sum(directory => directory.Metadata.Count);
}

internal sealed partial class GogArchiveManifestStore
{
    internal Task<GogArchiveOverview> LoadOverviewAsync(DownloadSettings selection, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            try
            {
                using var archive = Open(selection);
                return ReadOverview(archive, ct);
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                return new GogArchiveOverview(new(StatusFor(ex)), [], [],
                    new Dictionary<string, GogArchiveDirectoryObservation>());
            }
        }, ct);

    private static GogArchiveOverview ReadOverview(Archive archive, CancellationToken ct, bool checkMissingReceipts = true)
    {
        var stamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
        var manifest = Read(archive);
        var directories = new Dictionary<string, GogArchiveDirectoryObservation>(StringComparer.Ordinal);
        var receipts = new List<GogArchivePackageReceipt>();
        var issues = new List<GogArchiveReceiptIssue>();
        var result = new GogArchiveOverview(manifest, receipts, issues, directories, stamp,
            checkMissingReceipts && manifest.Status == GogArchiveManifestStatus.Missing && HasOrphanedArchiveReceipts(archive, ct));
        if (!result.CanCompare)
            return result;

        foreach (var path in manifest.Assignments.Select(entry => entry.RelativePath).Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            ReadPackagesInDirectory(archive, path, receipts, issues, ct, directories);
        }
        var assignments = manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
        receipts.RemoveAll(receipt =>
        {
            var recorded = receipt.Assignment;
            if (assignments.TryGetValue(recorded.ProductId, out var current) &&
                SameBinding(current, recorded) && IncludesInstaller(manifest.Assignments, current, receipt.SourceDirectory,
                    receipt.Files.Select(file => file.RelativePath)))
                return false;
            issues.Add(new(FromDirectory(recorded.RelativePath, receipt.FileName),
                GogArchiveReceiptProblem.PreviousAssignment, recorded.ProductId));
            return true;
        });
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

    private static bool MatchesOverview(Archive archive, GogArchiveOverview overview, CancellationToken ct)
    {
        archive.Verify();
        if (!IsSameArchive(archive, overview.Manifest) ||
            archive.Directory.ObserveFile(GogArchiveManifest.FileName) != overview.ManifestStamp)
            return false;
        foreach (var (path, observed) in overview.Directories)
        {
            ct.ThrowIfCancellationRequested();
            using var directory = archive.OpenDirectory(path);
            if (directory?.ObserveDirectory() != observed.Stamp)
                return false;
            if (directory != null && observed.Metadata.Any(entry => directory.ObserveFile(entry.Name) != entry.Stamp))
                return false;
        }
        archive.Verify();
        return archive.Directory.ObserveFile(GogArchiveManifest.FileName) == overview.ManifestStamp;
    }
}
