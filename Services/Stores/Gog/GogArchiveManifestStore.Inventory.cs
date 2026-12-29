using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    // Inventory is the only reader that can display the temporary removal schema.
    // Reuse observations outside the changed owner directories. Destructive commands
    // always revalidate the complete set of possible owners under their own lease.
    internal Task<GogArchiveCleanupPreview> InventoryAsync(DownloadSettings selection, CancellationToken ct,
        GogArchiveOverview? observed = null, GogArchiveCleanupPreview? previous = null, ArchiveRemovalPlan? changed = null,
        IReadOnlySet<string>? changedFolders = null) =>
        Task.Run(() =>
        {
            var clock = Stopwatch.StartNew();
            try
            {
                using var archive = Open(selection);
                if (previous?.Overview is { CompleteScope: true } before &&
                    (changed != null || changedFolders is { Count: > 0 }) &&
                    before.CheckBinding == ObserveCheckBinding(archive))
                {
                    bool Affected(string path) => changed != null ? ContainsDirectory(path, changed.Directory) :
                        changedFolders!.Any(folder => Overlaps(path, folder));
                    var current = ReadOverview(archive, ct, false, localDirectories: Affected, showRemoval: true);
                    if (current.Manifest.Status == GogArchiveManifestStatus.Ready &&
                        before.Manifest.Assignments.Where(a => !Affected(a.RelativePath))
                            .SequenceEqual(current.Manifest.Assignments.Where(a => !Affected(a.RelativePath))) &&
                        SameIgnoredImports(before.Manifest.IgnoredImports.Where(entry => !Affected(entry.Directory)),
                            current.Manifest.IgnoredImports.Where(entry => !Affected(entry.Directory))))
                    {
                        var products = before.Manifest.Assignments.Concat(current.Manifest.Assignments)
                            .Where(a => Affected(a.RelativePath)).Select(a => a.ProductId).ToHashSet(StringComparer.Ordinal);
                        var scoped = current with { Manifest = current.Manifest with
                        {
                            Document = current.Manifest.Document! with
                            { Assignments = [.. current.Manifest.Assignments.Where(a => Affected(a.RelativePath))] }
                        }};
                        var fresh = Present(archive,scoped);
                        var merged = current with
                        {
                            CompleteScope = true,
                            Receipts = [.. before.Receipts.Where(r => !products.Contains(r.Assignment.ProductId)), .. current.Receipts],
                            Issues = [.. before.Issues.Where(i => !Affected(i.Problem == GogArchiveReceiptProblem.MissingDirectory
                                ? i.RelativePath : ParentOf(i.RelativePath))), .. current.Issues],
                            Directories = before.Directories.Where(d => !Affected(d.Key)).Concat(current.Directories)
                                .ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal)
                        };
                        // Presence is local to the generation. Protection and the byte estimate depend on the whole archive.
                        var presence = previous.Rows.Where(r => !products.Contains(r.Previous.Assignment.ProductId))
                            .Concat(fresh.Rows).Where(r => r.Presence != null)
                            .ToDictionary(r => r.Previous.GenerationId, r => r.Presence);
                        var combined = Build(merged);
                        var sets = merged.Manifest.Assignments.SelectMany(a =>
                            (products.Contains(a.ProductId) ? fresh : previous).InstallerPresence[a.ProductId]);
                        return combined with
                        {
                            Rows = [.. combined.Rows.Select(r => presence.TryGetValue(r.Previous.GenerationId, out var observedParts)
                                ? r with { Presence = observedParts } : r)],
                            RemovedGenerations = previous.RemovedGenerations.Where(id => merged.Receipts.Any(r =>
                                r.GenerationId == id && !products.Contains(r.Assignment.ProductId))).Concat(fresh.RemovedGenerations).ToHashSet(),
                            InstallerPresence = new(merged, sets)
                        };
                    }
                }
                return Present(archive, observed is { CompleteScope: true } && MatchesOverview(archive, observed, ct)
                    ? observed : ReadOverview(archive, ct, false, showRemoval: true));
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                return Build(new(new(StatusFor(ex)), [], [], new Dictionary<string, GogArchiveDirectoryObservation>()));
            }

            GogArchiveCleanupPreview Build(GogArchiveOverview overview) => BuildCleanupPreview(selection, overview,
                clock, ct, ReadCleanupSuppressions(selection, overview));

            GogArchiveCleanupPreview Present(Archive archive, GogArchiveOverview overview)
            {
                var preview = Build(overview);
                if (overview.Manifest.Status != GogArchiveManifestStatus.Ready) return preview;
                var removed = overview.Receipts.Where(r => CompletedRemoval(r) && RemovedFilesStillAbsent(archive, r.SourceDirectory, r.Files.Select(f => f.RelativePath)))
                    .Select(r => r.GenerationId).ToHashSet(StringComparer.Ordinal);
                var canRebind = selection.GogCleanupFileSystem != null && selection.GogCleanupFileSystem == archive.Directory.ReadExtFileSystemBinding();
                return preview with { Rows = ObserveCurrentCleanupRows(archive, preview.Rows, canRebind), RemovedGenerations = removed, InstallerPresence = ReadInstallerPresence(archive, overview, removed, canRebind, ct) };
            }
        }, ct);
}
