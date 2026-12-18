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
        GogArchiveOverview? observed = null, GogArchiveCleanupPreview? previous = null, ArchiveRemovalPlan? changed = null) =>
        Task.Run(() =>
        {
            var clock = Stopwatch.StartNew();
            try
            {
                using var archive = Open(selection);
                if (previous?.Overview is { CompleteScope: true } before && changed != null &&
                    before.CheckBinding == ObserveCheckBinding(archive))
                {
                    bool Affected(string path) => ContainsDirectory(path, changed.Directory);
                    var current = ReadOverview(archive, ct, false, localDirectories: Affected, showRemoval: true);
                    if (current.Manifest.Status == GogArchiveManifestStatus.Ready &&
                        before.Manifest.Assignments.Where(a => !Affected(a.RelativePath))
                            .SequenceEqual(current.Manifest.Assignments.Where(a => !Affected(a.RelativePath))) &&
                        SameIgnoredImports(before.Manifest.IgnoredImports, current.Manifest.IgnoredImports))
                    {
                        var products = before.Manifest.Assignments.Concat(current.Manifest.Assignments)
                            .Where(a => Affected(a.RelativePath)).Select(a => a.ProductId).ToHashSet(StringComparer.Ordinal);
                        var scoped = current with { Manifest = current.Manifest with
                        {
                            Document = current.Manifest.Document! with
                            { Assignments = [.. current.Manifest.Assignments.Where(a => Affected(a.RelativePath))] }
                        }};
                        var fresh = Present(scoped);
                        var merged = current with
                        {
                            CompleteScope = true,
                            Receipts = [.. before.Receipts.Where(r => !products.Contains(r.Assignment.ProductId)), .. current.Receipts],
                            Issues = [.. before.Issues.Where(i => !Affected(i.Problem == GogArchiveReceiptProblem.MissingDirectory
                                ? i.RelativePath : ParentOf(i.RelativePath))), .. current.Issues],
                            Directories = before.Directories.Where(d => !Affected(d.Key)).Concat(current.Directories)
                                .ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal)
                        };
                        var rows = previous.Rows.Where(r => !products.Contains(r.Previous.Assignment.ProductId))
                            .Concat(fresh.Rows).ToDictionary(r => r.Previous.GenerationId);
                        var combined = Build(merged);
                        var sets = merged.Manifest.Assignments.SelectMany(a =>
                            (products.Contains(a.ProductId) ? fresh : previous).InstallerPresence[a.ProductId]);
                        return combined with
                        {
                            Rows = [.. combined.Rows.Select(r => rows.GetValueOrDefault(r.Previous.GenerationId, r))],
                            ManualRows = [.. previous.ManualRows.Where(r => !products.Contains(r.Assignment.ProductId)),
                                .. fresh.ManualRows.Where(r => products.Contains(r.Assignment.ProductId))],
                            OriginalSets = [.. previous.OriginalSets.Where(o => !products.Contains(o.Key.ProductId)),
                                .. fresh.OriginalSets.Where(o => products.Contains(o.Key.ProductId))],
                            Originals = [.. previous.Originals.Where(o => o.Key != null && !products.Contains(o.Key.ProductId)),
                                .. fresh.Originals.Where(o => o.Key == null || products.Contains(o.Key.ProductId))],
                            VerifiedReplacementOptions = [.. previous.VerifiedReplacementOptions
                                .Where(r => !products.Contains(r.Assignment.ProductId)), .. fresh.VerifiedReplacementOptions],
                            RemovedOriginals = previous.RemovedOriginals.Where(o => !products.Contains(o.ProductId))
                                .Concat(fresh.RemovedOriginals).ToHashSet(),
                            RemovedGenerations = previous.RemovedGenerations.Where(id => merged.Receipts.Any(r =>
                                r.GenerationId == id && !products.Contains(r.Assignment.ProductId))).Concat(fresh.RemovedGenerations).ToHashSet(),
                            InstallerPresence = new(merged, sets)
                        };
                    }
                }
                return Present(observed is { CompleteScope: true } && MatchesOverview(archive, observed, ct)
                    ? observed : ReadOverview(archive, ct, false, showRemoval: true));
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                return Build(new(new(StatusFor(ex)), [], [], new Dictionary<string, GogArchiveDirectoryObservation>()));
            }

            GogArchiveCleanupPreview Build(GogArchiveOverview overview) => BuildCleanupPreview(selection, overview,
                clock, ct, ReadImportedCleanupDecisions(selection, overview));

            GogArchiveCleanupPreview Present(GogArchiveOverview overview)
            {
                var preview = Build(overview);
                return overview.Manifest.Status != GogArchiveManifestStatus.Ready ? preview :
                    ReadOriginalCleanupStatus(selection, preview, ct, reviewPairs: false);
            }
        }, ct);
}
