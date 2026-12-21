using System;
using System.Collections.Generic;
using System.Linq;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

internal sealed partial class DesktopDownloadWorkflow
{
    // Product outcomes are mutually exclusive. Updates count installer variants,
    // and queued counts only jobs actually accepted by the download manager.
    internal sealed class ArchiveUpdateCounts
    {
        private readonly HashSet<string> _products = new(StringComparer.Ordinal);
        internal int Processed => _products.Count;
        internal int Successful { get; private set; }
        internal int NotComparable { get; private set; }
        internal int Failed { get; private set; }
        internal int Skipped { get; private set; }
        internal int Found { get; private set; }
        internal int Queued { get; set; }

        internal void Record(IReadOnlyList<GogArchiveVariantComparison> rows)
        {
            foreach (var group in rows.GroupBy(row => row.ProductId))
            {
                if (!_products.Add(group.Key)) continue;
                var variants = group.DistinctBy(row => (row.Platform, row.Language)).ToArray();
                Found += variants.Count(row => row.Status == GogArchiveUpdateStatus.UpdateAvailable);
                var problems = variants.Select(row => row.Problem ?? GogArchiveCheckProblem.Legacy(row.Status, hasReceipt: row.Platform != null)).ToArray();
                if (problems.Any(problem => problem?.IsFailure == true)) Failed++;
                else if (problems.Any(problem => problem is { IsFailure: false, IsSkipped: false })) NotComparable++;
                else if (problems.Any(problem => problem?.IsSkipped == true)) Skipped++;
                else Successful++;
            }
        }

        internal string Describe(int total, bool running)
        {
            string Count(string key, int count) => string.Format(GogArchiveStrings.Get("Updates.Count." + key +
                (count == 1 ? "One" : "Many"), "{0}"), count);
            var parts = new List<string>
            {
                running ? string.Format(GogArchiveStrings.Get("Updates.Count.Progress", "{0} of {1} products"), Processed, total)
                    : Count("Processed", Processed),
                Count("Found", Found)
            };
            if (Found != 0 || Queued != 0) parts.Add(Count("Queued", Queued));
            if (Failed != 0 || NotComparable != 0 || Skipped != 0)
            {
                parts.Add(Count("Successful", Successful));
                if (NotComparable != 0) parts.Add(Count("NotComparable", NotComparable));
                if (Failed != 0) parts.Add(Count("Failed", Failed));
                if (Skipped != 0) parts.Add(Count("Skipped", Skipped));
            }
            if (!running && total > Processed) parts.Add(Count("NotReached", total - Processed));
            return string.Join(" · ", parts);
        }
    }
}
