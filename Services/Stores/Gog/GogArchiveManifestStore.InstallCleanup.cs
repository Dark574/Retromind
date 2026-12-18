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
        foreach (var proof in handoff?.PendingInstalls ?? [])
        {
            if (!proof.Published || !proof.IsValid || proof.Archive.Target != target || proof.Archive.Consent != consent ||
                FindOne(receipt => proof.Archive.Matches(receipt) && proof.IsDlc == (receipt.Assignment.BaseProductId != null)) is not { } receipt)
                continue;
            requireCurrent();
            if (receipt.InstallCleanup is { Completed: false } installation)
                save(receipt = receipt with { InstallCleanup = installation with { Completed = true } });
            ConfirmDurable(receipt);
            handoff!.Installations.Add(proof);
        }

        foreach (var job in jobs.Where(job => job.HasCleanupCompletion && job.ArchiveTarget == target))
        {
            requireCurrent();
            var received = false;
            var awaiting = false;
            if (job.HasArchiveInstallCompletion && job.ArchiveInstallConsent == consent &&
                FindOne(receipt => JobMatchesInstallation(job, receipt, consent)) is { } installed)
            {
                if (installed.InstallCleanup is { Completed: false } installation)
                    installed = installed with { InstallCleanup = installation with { Completed = true } };
                RecordQueuePublication(job, installed);
                received = true;
            }
            else if (handoff != null && job.HasArchiveInstallCompletion && job.ArchiveInstallConsent == consent &&
                job is { InstalledArchiveGeneration: null, PublishedArchiveGeneration: null, OriginalScope: null,
                    PreparedOriginals: null, GogArchivePendingAfterInstall: false } &&
                overview.CompleteScope && !receipts.Any(r => r.InstallCleanup?.Operation == job.Id) &&
                FindOne(r => r.Assignment.ProductId == job.StoreGameId && r.PackageRevision == job.Revision &&
                    GogInstallerArchive.GetPlatformName(r.Platform) == job.Platform) is
                    { InstallCleanup: null, OriginalPublication: null, Pending: null, IsFullyRemoved: false } existing)
            {
                // A pre-existing package can be reused without creating a cleanup operation.
                // Acknowledge only this redundant handoff, never invent a cleanup authorization.
                ConfirmDurable(existing);
                received = true;
            }
            if (job.PublishedArchiveGeneration is { } generation &&
                FindOne(receipt => MatchesQueuedDownload(job, receipt, generation)) is { } downloaded)
            {
                if (job.ArchiveDownload is { Reason: GogArchiveDownloadReason.UpdateVariant, CleanupInstallation: null } plan &&
                    plan.CleanupConsent == consent && downloaded.CleanupConsent == consent && downloaded.InstallCleanup == null &&
                    downloaded.DownloadCompletion == null && !downloaded.Replaces.IsEmpty &&
                    downloaded.Replaces.All(link => plan.Generations.Contains(link.GenerationId)))
                    downloaded = downloaded with { DownloadCompletion = new(job.Id, plan.Generations) };
                RecordQueuePublication(job, downloaded);
                received = true;
            }
            if (job.HasPreparedOriginalCompletion && job.PreparedOriginals is { } prepared && prepared.Consent == consent)
            {
                var match = FindOne(receipt => receipt.Assignment.ProductId == job.StoreGameId &&
                    receipt.PackageRevision == job.Revision && GogInstallerArchive.GetPlatformName(receipt.Platform) == job.Platform &&
                    (prepared.Generation != null ? receipt.GenerationId == prepared.Generation && receipt.VerifiedUtc == prepared.VerifiedUtc
                        : receipt.PreparedByInstallation == prepared.Scope.Operation));
                var preparedResolved = false;
                if (match != null && RecordPreparedOriginals(archive, overview, receipts, match, job, consent, out preparedResolved) is { } recorded)
                {
                    save(recorded);
                    match = recorded;
                }
                if (match != null && (preparedResolved || match.OriginalPublications().Any(publication =>
                    publication.Completion == GogOriginalCompletion.PreparedInstallation && publication.Operation == prepared.Scope.Operation &&
                    publication.QueueCompleted && publication.PreparedConsent == consent)))
                {
                    ConfirmDurable(match);
                    received = true;
                }
                else awaiting = true;
            }
            if (received && !awaiting)
                handoff?.Jobs.Add(job);
        }

        GogArchivePackageReceipt? FindOne(Func<GogArchivePackageReceipt, bool> predicate)
        {
            var matches = receipts.Where(predicate).Take(2).ToArray();
            return matches is [var match] && IsCurrentReceiptAssignment(archive, overview.Manifest, match) ? match : null;
        }

        void RecordQueuePublication(DownloadJob job, GogArchivePackageReceipt receipt)
        {
            if (receipt.OriginalPublication is { QueueCompleted: false } publication && ProvesOriginalCompletion(job, receipt, target, consent))
                receipt = receipt with { OriginalPublication = publication with { QueueCompleted = true } };
            if (receipt != receipts.First(previous => previous.GenerationId == receipt.GenerationId))
                save(receipt);
            ConfirmDurable(receipt);
        }

        void ConfirmDurable(GogArchivePackageReceipt receipt)
        {
            if (handoff == null) return;
            // A restart may see the receipt after its rename but before the directory sync.
            using var folder = archive.OpenDirectory(receipt.Assignment.RelativePath) ?? throw new CleanupStateException();
            folder.Flush();
            requireCurrent();
            if (!MatchesOverview(archive, overview, CancellationToken.None))
                throw new CleanupStateException();
            confirmedFolder(receipt.Assignment.RelativePath);
        }
    }

    private static bool JobMatchesInstallation(DownloadJob job, GogArchivePackageReceipt receipt, Guid consent) =>
        receipt.OriginalPublication?.Completion != GogOriginalCompletion.ReappliedDlc &&
        receipt.InstallCleanup?.Operation == job.Id && receipt.CleanupConsent == consent &&
        receipt.Assignment.ProductId == job.StoreGameId && GogInstallerArchive.GetPlatformName(receipt.Platform) == job.Platform &&
        receipt.PackageRevision == job.Revision &&
        (job.InstalledArchiveGeneration == null || job.InstalledArchiveGeneration == receipt.GenerationId);

    private static bool MatchesQueuedDownload(DownloadJob job, GogArchivePackageReceipt receipt, string generation) =>
        job.State == DownloadState.Completed && job.Reason == DownloadReason.None && receipt.GenerationId == generation &&
        receipt.Assignment.ProductId == job.StoreGameId && GogInstallerArchive.GetPlatformName(receipt.Platform) == job.Platform &&
        receipt.PackageRevision == (job.ArchiveDownload?.ProviderRevision ?? job.Revision) &&
        (job.ArchiveDownload is not { } plan || plan.Language == receipt.Language && plan.GroupId == receipt.GroupId);
}
