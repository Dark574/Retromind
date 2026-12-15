using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    // History suppresses a missing binding only when the journal accounts for the complete original.
    private static Dictionary<GogOriginalKey, IReadOnlyList<string>> CompletedOriginalRemovals(
        IReadOnlyList<GogArchivePackageReceipt> receipts)
    {
        var unresolved = receipts.SelectMany(receipt => receipt.OriginalPublications().SelectMany(publication => publication.Originals)
                .Where(link => link.Generation == null && link.Progress is { } progress &&
                    (progress.Block != GogArchiveCleanupBlock.None || !IsCompletedOriginalRemoval(progress, link)))
                .Select(link => new GogOriginalKey(receipt.Assignment.ProductId, link.Installer))
                .Concat((receipt.RemovalHistory?.Originals ?? []).Where(original => !original.IsComplete)
                    .Select(original => new GogOriginalKey(receipt.Assignment.ProductId, original.Installer))))
            .ToHashSet();
        return JournaledOriginalRemovals(receipts).Where(item => !unresolved.Contains(item.Key))
            .GroupBy(item => item.Key)
            .Where(group =>
            {
                var names = group.First().Files.ToHashSet(StringComparer.Ordinal);
                return names.Contains(group.Key.Installer.FileName) && group.All(item => names.SetEquals(item.Files));
            })
            .ToDictionary(group => group.Key, group => group.First().Files);
    }

    private static IReadOnlyDictionary<GogOriginalKey, IReadOnlyList<string>> ImportOriginalRemovals(
        GogArchiveManifestSnapshot manifest, IReadOnlyList<GogArchivePackageReceipt> receipts, IReadOnlyList<GogArchiveReceiptIssue> issues)
    {
        var assignments = manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
        var bindingIndex = new GogArchiveInstallerBindingIndex(manifest);
        var applicable = receipts.Where(receipt =>
            assignments.TryGetValue(receipt.Assignment.ProductId, out var assignment) && SameBinding(assignment, receipt.Assignment) &&
            bindingIndex.Includes(assignment, receipt.SourceDirectory, receipt.Files.Select(part => part.RelativePath))).ToArray();
        var uncertain = issues.Select(issue => Path.GetDirectoryName(issue.RelativePath) is { Length: > 0 } dir ? dir : ".").ToArray();
        return CompletedOriginalRemovals(applicable)
            .Where(item => assignments[item.Key.ProductId].BoundInstallers.Contains(item.Key.Installer) &&
                !uncertain.Any(dir => Overlaps(dir, assignments[item.Key.ProductId].RelativePath) || Overlaps(dir, item.Key.Installer.Directory)))
            .ToDictionary(item => item.Key, item => item.Value);
    }

    internal IReadOnlySet<GogOriginalKey> CheckAbsentImportOriginals(DownloadSettings selection, GogArchiveManifestSnapshot expected,
        IReadOnlyDictionary<GogOriginalKey, IReadOnlyList<string>> completed, CancellationToken ct)
    {
        var absent = new HashSet<GogOriginalKey>();
        if (completed.Count == 0)
            return absent;
        using var archive = Open(selection);
        if (!IsSameArchive(archive, expected) || !SameSnapshot(Read(archive), expected))
            throw new IOException("The archive manifest changed during the import preview.");
        foreach (var (key, files) in completed)
        {
            ct.ThrowIfCancellationRequested();
            if (RemovedFilesStillAbsent(archive, key.Installer.Directory, files))
                absent.Add(key);
        }
        archive.Verify();
        return absent;
    }
}
