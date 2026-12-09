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
    LinuxFileSystemHelper.FileStamp? ManifestStamp = null)
{
    internal bool CanCompare => Manifest.Status is GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing;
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
                var stamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
                var manifest = Read(archive);
                var directories = new Dictionary<string, GogArchiveDirectoryObservation>(StringComparer.Ordinal);
                var receipts = new List<GogArchivePackageReceipt>();
                var issues = new List<GogArchiveReceiptIssue>();
                var result = new GogArchiveOverview(manifest, receipts, issues, directories, stamp);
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
            catch (Exception ex) when (IsFileError(ex))
            {
                return new GogArchiveOverview(new(StatusFor(ex)), [], [],
                    new Dictionary<string, GogArchiveDirectoryObservation>());
            }
        }, ct);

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
