using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Retromind.Models;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private sealed class CompletionHandoff(bool transferOnly,
        Action<GogStagingReceiptWrite>? stagingReceiptReplacing)
    {
        internal bool TransferOnly { get; } = transferOnly;
        internal Action<GogStagingReceiptWrite>? StagingReceiptReplacing { get; } = stagingReceiptReplacing;
        internal List<DownloadJob> Jobs { get; } = [];
    }

    private static void ApplyCompletionProofs(Archive archive, DownloadSettings settings, GogArchiveOverview overview,
        GogArchivePackageReceipt[] receipts, IReadOnlyList<DownloadJob> jobs, CompletionHandoff? handoff,
        Action requireCurrent, Action<string> confirmedFolder)
    {
        var target = GogArchiveTarget.Capture(settings);
        if (handoff == null) return;
        // These proofs existed solely to settle the old administrative lifecycle.
        // No installation is inferred, and no permission is created by accepting them.
        var byProduct = receipts.ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);
        foreach (var job in jobs.Where(job => job.HasCleanupCompletion && job.ArchiveTarget == target && job.StoreGameId != null))
        {
            requireCurrent();
            if (!job.CanRetryGogArchive) continue;

            // An actual staging handoff still needs a unique durable publication.
            // Compare package and payload identity, including historical receipt stamps,
            // without opening or hashing the installer contents.
            var matches = byProduct[job.StoreGameId!].Where(receipt =>
                receipt.Pending == null && !receipt.HasRemoval &&
                receipt.Cleanup is not { Steps.IsEmpty: false } &&
                IsManagedPublishedGeneration(receipt) && receipt.PackageRevision == job.Revision &&
                GogInstallerArchive.GetPlatformName(receipt.Platform) == job.Platform &&
                (job.PayloadRevision == receipt.PayloadRevision ||
                    receipt.Evidence == GogArchiveReceiptEvidence.Provider && job.PayloadRevision == receipt.PackageRevision) &&
                (job.InstalledArchiveGeneration == null || job.InstalledArchiveGeneration == receipt.GenerationId)).Take(2).ToArray();
            if (matches is not [var match] ||
                !MatchesOverview(archive, overview, CancellationToken.None, scope: [match.Assignment.RelativePath]))
                continue;
            using var folder = archive.OpenDirectory(match.Assignment.RelativePath) ?? throw new CleanupStateException();
            folder.Flush();
            requireCurrent();
            using var source = archive.OpenDirectory(match.SourceDirectory);
            if (source == null || !MatchesFiles(archive, source, match, historicalReceipt: true) ||
                !MatchesOverview(archive, overview, CancellationToken.None, scope: [match.Assignment.RelativePath]))
                continue;
            confirmedFolder(match.Assignment.RelativePath);
            handoff.Jobs.Add(job);
        }

    }
}
