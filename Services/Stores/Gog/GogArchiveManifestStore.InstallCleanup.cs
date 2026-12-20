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
    private sealed class CompletionHandoff(IReadOnlyList<GogArchiveLibraryCompletion> pending, bool transferOnly,
        Action<GogStagingReceiptWrite>? stagingReceiptReplacing)
    {
        internal IReadOnlyList<GogArchiveLibraryCompletion> PendingInstalls { get; } = pending;
        internal bool TransferOnly { get; } = transferOnly;
        internal Action<GogStagingReceiptWrite>? StagingReceiptReplacing { get; } = stagingReceiptReplacing;
        internal List<DownloadJob> Jobs { get; } = [];
        internal List<GogArchiveLibraryCompletion> Installations { get; } = [];
    }

    private static void ApplyCompletionProofs(Archive archive, DownloadSettings settings, GogArchiveOverview overview,
        GogArchivePackageReceipt[] receipts, IReadOnlyList<DownloadJob> jobs, CompletionHandoff? handoff,
        Action<GogArchivePackageReceipt> save, Action requireCurrent, Action<string> confirmedFolder)
    {
        var target = GogArchiveTarget.Capture(settings);
        var physicalReplacements = CleanupProtectedReplacements(receipts);
        var byGeneration = receipts.ToDictionary(receipt => receipt.GenerationId, StringComparer.Ordinal);

        foreach (var receipt in receipts)
        {
            if (receipt.Pending != null || receipt.HasRemoval && !receipt.IsFullyRemoved ||
                physicalReplacements.Contains(receipt.GenerationId))
                continue;

            // Keep original journals that actually recorded a physical operation.
            // A mere reviewed or captured claim does not make a new operation eligible.
            var regular = PhysicalPublication(receipt.OriginalPublication);
            var prepared = receipt.PreparedPublications.IsDefaultOrEmpty ? default :
                receipt.PreparedPublications.Select(PhysicalPublication).OfType<GogOriginalPublication>().ToImmutableArray();
            if (prepared.IsDefaultOrEmpty) prepared = default;
            else if (prepared.SequenceEqual(receipt.PreparedPublications)) prepared = receipt.PreparedPublications;
            var historicalAuthority = !receipt.UsesPublicationCleanup && receipt.CleanupConsent != null ||
                receipt.InstallCleanup != null || receipt.OriginalPublication != null;
            if (!historicalAuthority && receipt.PreparedByInstallation == null &&
                (receipt.PreparedPublications.IsDefaultOrEmpty || !prepared.IsDefault && prepared.SequenceEqual(receipt.PreparedPublications)))
                continue;

            // A remaining physical journal still requires its precise old
            // operation and consent. The compact compatibility representation
            // drops unrelated claims; no new work is created from this record.
            var keepRegular = regular != null;
            var updated = receipt with
            {
                InstallCleanup = keepRegular ? receipt.InstallCleanup : null,
                PreparedByInstallation = null,
                OriginalPublication = regular,
                PreparedPublications = prepared,
                CleanupConsent = historicalAuthority && !keepRegular ? null : receipt.CleanupConsent,
                DownloadCompletion = historicalAuthority && !keepRegular ? null : receipt.DownloadCompletion,
                ImportedCleanupConsent = historicalAuthority && !keepRegular ? null : receipt.ImportedCleanupConsent,
                CleanupAuthorityRetired = historicalAuthority && !keepRegular || receipt.CleanupAuthorityRetired
            };
            if (updated != receipt)
            {
                requireCurrent();
                save(updated);
            }
        }

        GogOriginalPublication? PhysicalPublication(GogOriginalPublication? publication)
        {
            if (publication == null) return null;
            var remaining = publication.Originals.Where(link => link.Progress?.HasRemoval == true ||
                link.Generation != null && byGeneration.TryGetValue(link.Generation, out var owner) &&
                owner.Cleanup is { HasRemoval: true } progress && progress.OriginalRevision == link.Revision &&
                progress.JobId == publication.Operation).ToImmutableArray();
            return remaining.IsEmpty ? null : remaining.Length == publication.Originals.Length
                ? publication : publication with { Originals = remaining };
        }

        if (handoff == null) return;
        // These proofs existed solely to settle the old administrative lifecycle.
        // No installation is inferred, and no permission is created by accepting them.
        var byProduct = receipts.ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);
        var synchronized = new HashSet<string>(StringComparer.Ordinal);
        if (overview.CompleteScope)
        {
            foreach (var proof in handoff.PendingInstalls.Where(proof => proof.Archive.Target == target))
            {
                ConfirmNeutralMetadata(proof.Archive.ProductId);
                handoff.Installations.Add(proof);
            }
        }

        foreach (var job in jobs.Where(job => job.HasCleanupCompletion && job.ArchiveTarget == target && job.StoreGameId != null))
        {
            requireCurrent();
            if (!job.CanRetryGogArchive)
            {
                if (overview.CompleteScope)
                {
                    ConfirmNeutralMetadata(job.StoreGameId!);
                    handoff.Jobs.Add(job);
                }
                continue;
            }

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

        void ConfirmNeutralMetadata(string product)
        {
            // A preceding process may have replaced a receipt and stopped
            // before syncing its parent. Acknowledgement also refreshes the
            // affected local check observations, without checking payload bytes.
            foreach (var path in byProduct[product].Select(receipt => receipt.Assignment.RelativePath).Distinct(StringComparer.Ordinal))
            {
                if (!synchronized.Add(path)) continue;
                using var folder = archive.OpenDirectory(path) ?? throw new CleanupStateException();
                folder.Flush();
                requireCurrent();
                if (!MatchesOverview(archive, overview, CancellationToken.None, scope: [path]))
                    throw new CleanupStateException();
                confirmedFolder(path);
            }
        }
    }
}
