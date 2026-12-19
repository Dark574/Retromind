using System;
using System.Collections.Generic;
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
        GogArchivePackageReceipt[] receipts, IReadOnlyList<DownloadJob> jobs, CompletionHandoff? handoff, Guid consent,
        Action<GogArchivePackageReceipt> save, Action requireCurrent, Action<string> confirmedFolder)
    {
        var target = GogArchiveTarget.Capture(settings);
        var byProduct = receipts.Select((receipt, index) => (receipt.Assignment.ProductId, index))
            .ToLookup(entry => entry.ProductId, entry => entry.index, StringComparer.Ordinal);
        var installationOperations = receipts.Select(r => r.InstallCleanup?.Operation).OfType<Guid>().ToHashSet();
        // An installation intent must not be retired while another receipt
        // still needs its replacement to recover actual physical removal.
        var protectedReplacements = new Lazy<HashSet<string>>(() => CleanupProtectedReplacements(receipts));
        foreach (var proof in handoff?.PendingInstalls ?? [])
        {
            if (!proof.Published || !proof.IsValid || proof.Archive.Target != target ||
                FindOne(proof.Archive.ProductId, receipt => proof.Archive.Matches(receipt) && proof.IsDlc == (receipt.Assignment.BaseProductId != null)) is not { } receipt)
                continue;
            requireCurrent();
            GogArchivePackageReceipt updated;
            if (proof.Archive.Supersedes)
            {
                if (receipt.InstallCleanup is { IsOpen: true })
                {
                    if (!receipt.CanRetireInstallationIntent || protectedReplacements.Value.Contains(receipt.GenerationId)) continue;
                    // Like a normal installation confirmation, this changes
                    // only the archive's metadata. A source reservation or a
                    // staging handoff can coexist with the neutral completion;
                    // both continue to protect the exact generation from removal.
                    updated = receipt.RetireInstallationIntent(Guid.ParseExact(proof.Installation.Token, "N"));
                    save(updated);
                    ConfirmDurable(updated);
                    handoff!.Installations.Add(proof);
                    continue;
                }
                // Another durable handoff may already have settled this exact
                // operation. A later successful use is then redundant. Preserve
                // the first settlement and acknowledge the verified publication.
                if (receipt.InstallCleanup is not { IsOpen: false }) continue;
                updated = receipt;
            }
            else updated = CompleteInstallation(receipt, proof.Archive.Consent);
            if (updated != receipt) save(updated);
            ConfirmDurable(updated);
            handoff!.Installations.Add(proof);
        }

        foreach (var job in jobs.Where(job => job.HasCleanupCompletion && job.ArchiveTarget == target && job.StoreGameId != null))
        {
            requireCurrent();
            if (job.HasArchiveAbandonment)
            {
                if (handoff == null) continue;
                bool MatchesAbandonment(GogArchivePackageReceipt r) =>
                    r.InstallCleanup?.Operation == job.Id && r.CleanupConsent == job.ArchiveInstallConsent &&
                    r.PackageRevision == job.Revision && GogInstallerArchive.GetPlatformName(r.Platform) == job.Platform &&
                    MatchesCompletionPayload(job, r) &&
                    (job.InstalledArchiveGeneration == null || job.InstalledArchiveGeneration == r.GenerationId);
                if (FindOne(job.StoreGameId!, MatchesAbandonment) is { } abandoned)
                {
                    if (abandoned.InstallCleanup is { IsOpen: true })
                    {
                        if (!abandoned.CanRetireInstallationIntent || protectedReplacements.Value.Contains(abandoned.GenerationId)) continue;
                        abandoned = abandoned.RetireInstallationIntent();
                        save(abandoned);
                        ConfirmDurable(abandoned);
                    }
                    else ConfirmDurable(abandoned);
                    handoff.Jobs.Add(job);
                }
                else if (overview.CompleteScope && !byProduct[job.StoreGameId!].Any(index => MatchesAbandonment(receipts[index])))
                    handoff.Jobs.Add(job);
                continue;
            }
            var received = false;
            var awaiting = false;
            var historicalConsent = job.ArchiveDownload?.CleanupConsent ?? job.ArchiveInstallConsent;
            if (job.PublicationBased && job.GogArchivePendingAfterInstall && handoff != null &&
                FindOne(job.StoreGameId!, receipt => receipt.UsesPublicationCleanup &&
                    receipt.PackageRevision == job.Revision && GogInstallerArchive.GetPlatformName(receipt.Platform) == job.Platform &&
                    MatchesCompletionPayload(job, receipt) &&
                    (job.InstalledArchiveGeneration == null || job.InstalledArchiveGeneration == receipt.GenerationId)) is { } published)
            {
                ConfirmDurable(published);
                received = true;
            }
            else if (job.HasArchiveInstallCompletion && (handoff != null || historicalConsent == consent) &&
                FindOne(job.StoreGameId!, receipt => JobMatchesInstallation(job, receipt)) is { } installed)
            {
                received = RecordQueuePublication(job, installed, CompleteInstallation(installed, historicalConsent!.Value));
            }
            else if (handoff != null && job.HasArchiveInstallCompletion &&
                job is { InstalledArchiveGeneration: null, PublishedArchiveGeneration: null, OriginalScope: null,
                    PreparedOriginals: null, GogArchivePendingAfterInstall: false, PayloadReady: true } &&
                overview.CompleteScope && !installationOperations.Contains(job.Id) &&
                FindOne(job.StoreGameId!, r => r.PackageRevision == job.Revision &&
                    GogInstallerArchive.GetPlatformName(r.Platform) == job.Platform && MatchesCompletionPayload(job, r)) is
                    { InstallCleanup: null, OriginalPublication: null, Evidence: GogArchiveReceiptEvidence.Provider } existing)
            {
                // A pre-existing package can be reused without creating a cleanup operation.
                // Acknowledge only this redundant handoff, never invent a cleanup authorization.
                ConfirmDurable(existing);
                received = true;
            }
            if (job.PublishedArchiveGeneration is { } generation &&
                FindOne(job.StoreGameId!, receipt => MatchesQueuedDownload(job, receipt, generation)) is { } downloaded)
            {
                var updated = downloaded;
                if (historicalConsent != null && downloaded.CleanupConsent == historicalConsent &&
                    historicalConsent != consent && handoff != null)
                    updated = updated with { CleanupAuthorityRetired = true };
                if (!updated.UsesPublicationCleanup && job.ArchiveDownload is { Reason: GogArchiveDownloadReason.UpdateVariant, CleanupInstallation: null } plan &&
                    plan.CleanupConsent == consent && updated.EffectiveCleanupConsent == consent && updated.InstallCleanup == null &&
                    updated.DownloadCompletion == null && !updated.Replaces.IsEmpty &&
                    updated.Replaces.All(link => plan.Generations.Contains(link.GenerationId)))
                    updated = updated with { DownloadCompletion = new(job.Id, plan.Generations) };
                received = RecordQueuePublication(job, downloaded, updated);
            }
            if (job.HasPreparedOriginalCompletion && job.PreparedOriginals is { } prepared &&
                (handoff != null || prepared.Consent == consent))
            {
                var match = FindOne(job.StoreGameId!, receipt => receipt.PackageRevision == job.Revision &&
                    GogInstallerArchive.GetPlatformName(receipt.Platform) == job.Platform && MatchesCompletionPayload(job, receipt) &&
                    (prepared.Generation != null ? receipt.GenerationId == prepared.Generation && receipt.VerifiedUtc == prepared.VerifiedUtc
                        : receipt.PreparedByInstallation == prepared.Scope.Operation));
                if (match == null && handoff != null && prepared.Generation == null)
                    match = FindOne(job.StoreGameId!, receipt => receipt.UsesPublicationCleanup &&
                        receipt.PackageRevision == job.Revision && GogInstallerArchive.GetPlatformName(receipt.Platform) == job.Platform &&
                        MatchesCompletionPayload(job, receipt));
                var preparedResolved = match?.UsesPublicationCleanup == true;
                if (match != null && !preparedResolved)
                {
                    var existing = match.OriginalPublications().FirstOrDefault(p => p.Operation == prepared.Scope.Operation);
                    if (existing != null)
                    {
                        var variant = new GogOriginalVariant(match.Platform, match.Language!, match.GroupId!);
                        preparedResolved = existing is { Completion: GogOriginalCompletion.PreparedInstallation, QueueCompleted: true } &&
                            existing.PreparedConsent == prepared.Consent && prepared.Scope.For(match.Assignment.ProductId, variant) is { } applicable &&
                            existing.Originals.All(link => applicable.Claims.Any(claim => claim.Revision == link.Revision));
                        if (preparedResolved && prepared.Consent != consent && !existing.CleanupAuthorityRetired)
                        {
                            save(match = match.WithOriginalPublication(existing with { CleanupAuthorityRetired = true }));
                        }
                    }
                    else if (!match.UsesPublicationCleanup && RecordPreparedOriginals(archive, overview, receipts, match, job, prepared.Consent,
                        out preparedResolved, retireAuthority: prepared.Consent != consent) is { } recorded)
                        save(match = recorded);
                }
                if (match != null && preparedResolved)
                {
                    ConfirmDurable(match);
                    received = true;
                }
                else awaiting = true;
            }
            if (received && !awaiting)
                handoff?.Jobs.Add(job);
        }

        GogArchivePackageReceipt CompleteInstallation(GogArchivePackageReceipt receipt, Guid historicalConsent) =>
            receipt.InstallCleanup is { Abandoned: true } ? receipt : receipt with
            {
                InstallCleanup = receipt.InstallCleanup! with { Completed = true },
                CleanupAuthorityRetired = receipt.CleanupAuthorityRetired || historicalConsent != consent
            };

        GogArchivePackageReceipt? FindOne(string product, Func<GogArchivePackageReceipt, bool> predicate)
        {
            var matches = byProduct[product].Select(index => receipts[index]).Where(predicate).Take(2).ToArray();
            // ReadOverview has already validated each receipt against the full immutable
            // manifest binding index. Recheck that manifest and the exact receipt folder.
            if (matches is not [var match] || match.Pending != null || match.HasRemoval ||
                match.Cleanup is { Steps.IsEmpty: false } ||
                !MatchesOverview(archive, overview, CancellationToken.None, scope: [match.Assignment.RelativePath]))
                return null;
            // Revalidate the actual set without opening the installer contents. The
            // receipt already contains its verified content evidence, including V2/V3 stamps.
            using var source = archive.OpenDirectory(match.SourceDirectory);
            return source != null && MatchesFiles(archive, source, match, historicalReceipt: true) ? match : null;
        }

        bool RecordQueuePublication(DownloadJob job, GogArchivePackageReceipt previous, GogArchivePackageReceipt receipt)
        {
            if (receipt.OriginalPublication is { QueueCompleted: false } publication &&
                (job.ArchiveDownload?.CleanupConsent ?? job.ArchiveInstallConsent) is { } originalConsent)
            {
                if (ProvesOriginalCompletion(job, receipt, target, originalConsent))
                    receipt = receipt with { OriginalPublication = publication with { QueueCompleted = true } };
                else if (publication.Operation == job.Id)
                    return false;
            }
            if (receipt != previous) save(receipt);
            ConfirmDurable(receipt);
            return true;
        }

        void ConfirmDurable(GogArchivePackageReceipt receipt)
        {
            if (handoff == null) return;
            // A restart may see the receipt after its rename but before the directory sync.
            using var folder = archive.OpenDirectory(receipt.Assignment.RelativePath) ?? throw new CleanupStateException();
            folder.Flush();
            requireCurrent();
            using var source = archive.OpenDirectory(receipt.SourceDirectory);
            if (source == null || !MatchesFiles(archive, source, receipt, historicalReceipt: true) ||
                !MatchesOverview(archive, overview, CancellationToken.None, scope: [receipt.Assignment.RelativePath]))
                throw new CleanupStateException();
            confirmedFolder(receipt.Assignment.RelativePath);
        }
    }

    private static bool JobMatchesInstallation(DownloadJob job, GogArchivePackageReceipt receipt) =>
        receipt.OriginalPublication?.Completion != GogOriginalCompletion.ReappliedDlc &&
        receipt.InstallCleanup?.Operation == job.Id && receipt.CleanupConsent == job.ArchiveInstallConsent &&
        receipt.Assignment.ProductId == job.StoreGameId && GogInstallerArchive.GetPlatformName(receipt.Platform) == job.Platform &&
        receipt.PackageRevision == job.Revision && (job.PayloadRevision == null || MatchesCompletionPayload(job, receipt)) &&
        (job.InstalledArchiveGeneration == null || job.InstalledArchiveGeneration == receipt.GenerationId);

    private static bool MatchesCompletionPayload(DownloadJob job, GogArchivePackageReceipt receipt) =>
        job.PayloadRevision == receipt.PayloadRevision ||
        receipt.Evidence == GogArchiveReceiptEvidence.Provider && job.PayloadRevision == receipt.PackageRevision;

    private static bool MatchesQueuedDownload(DownloadJob job, GogArchivePackageReceipt receipt, string generation) =>
        job.State == DownloadState.Completed && job.Reason == DownloadReason.None && receipt.GenerationId == generation &&
        receipt.Assignment.ProductId == job.StoreGameId && GogInstallerArchive.GetPlatformName(receipt.Platform) == job.Platform &&
        receipt.PackageRevision == (job.ArchiveDownload?.ProviderRevision ?? job.Revision) &&
        (job.PayloadRevision == null || MatchesCompletionPayload(job, receipt)) &&
        (job.ArchiveDownload is not { } plan || plan.Language == receipt.Language && plan.GroupId == receipt.GroupId);
}
