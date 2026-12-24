using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    // A provider receipt can recover the variant of an already recorded installation
    // fingerprint. Legacy filename/size hashes cannot establish that relationship.
    internal static string? FindInstalledInstallerLanguage(DownloadSettings selection, GogInstalledSnapshot installed, CancellationToken ct)
    {
        if (selection.GameArchiveDisabled || !GogArchiveTarget.Capture(selection).IsConfirmed ||
            !GogInstallerFingerprint.IsProviderSignature(installed.InstalledSignature))
            return null;

        try
        {
            using var archive = Open(selection);
            using var lease = archive.TryExistingLease(exclusive: false, out _);
            if (lease == null) return null;
            var manifest = Read(archive, verifyDirectories: false);
            if (manifest.Status != GogArchiveManifestStatus.Ready ||
                manifest.Assignments.FirstOrDefault(entry => entry.ProductId == installed.StoreGameId) is not { } assignment)
                return null;

            var receipts = new List<GogArchivePackageReceipt>();
            ReadPackagesInDirectory(archive, assignment.RelativePath, receipts, [], ct);
            foreach (var receipt in receipts)
            {
                ct.ThrowIfCancellationRequested();
                if (!SameBinding(receipt.Assignment, assignment) || receipt.Platform != installed.Platform ||
                    receipt.Evidence != GogArchiveReceiptEvidence.Provider || receipt.Pending != null || receipt.HasRemoval ||
                    receipt.Files.Any(file => file.ProviderSize != file.Size) ||
                    !IncludesInstaller(manifest.Assignments, assignment, receipt.SourceDirectory,
                        receipt.Files.Select(file => file.RelativePath)))
                    continue;

                var package = LocalArchivePackage(receipt);
                if (string.Equals(GogInstallerFingerprint.BuildSignature(package), installed.InstalledSignature,
                    StringComparison.OrdinalIgnoreCase))
                {
                    archive.VerifyLease();
                    return GogInstallerFingerprint.NormalizeOptionalLanguage(receipt.Language);
                }
            }
        }
        catch (Exception ex) when (IsFileError(ex) || ex is System.Text.Json.JsonException or InvalidDataException)
        {
            // An unavailable or damaged archive does not prevent an independent online check.
        }
        return null;
    }

    internal GogQueuedStagingRelease? RecoverCompletedStagingRelease(DownloadSettings selection, DownloadJob job, CancellationToken ct)
    {
        var binding = job.GogPlan?.Base.Staging;
        var stage = binding == null ? GogInstallerArchive.GetKnownStagingDirectory(job) :
            GogInstallerArchive.GetQueuedStagingDirectory(job.StoreGameId!, job.Platform!, job.Revision, binding.Owner, binding.Attempt);
        if (stage == null || !System.IO.Directory.Exists(stage))
            return null;
        try
        {
            var volume = GogArchiveVolume.Validate(selection);
            var receipt = FindCompletedInstallationArchive(selection, volume, job, ct);
            if (receipt == null || job.PayloadRevision == null)
                return null;
            var package = PackageFromPreparedReceipt(receipt);
            if (GogInstallerArchive.GetRevision(package) != job.Revision)
                return null;
            var proof = CaptureCompletedStagingProof(selection, volume, receipt, job.PayloadRevision, ct);
            return GogQueuedStagingRelease.Capture(package, binding?.Owner ?? job.Id, binding?.Attempt ?? job.GogRecoveryAttempt,
                binding?.Evidence, job.PayloadRevision, proof, selection);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal GogStagingArchiveProof CaptureCompletedStagingProof(DownloadSettings selection, GogArchiveVolume volume,
        GogArchivePackageReceipt receipt, string payload, CancellationToken ct)
    {
        using var lease = ReadSource(selection, receipt, ct);
        return lease.CapturePublicationProof(volume, receipt, payload, ct);
    }

    internal GogArchivePackageReceipt? FindCompletedInstallationArchive(DownloadSettings selection, GogArchiveVolume volume,
        DownloadJob job, CancellationToken ct, bool requirePresent = false)
    {
        if (job.ArchiveTarget != GogArchiveTarget.Capture(selection) || volume.ArchiveId == null)
            throw new GogArchiveVolumeException(DownloadReason.ArchiveTargetChanged);

        using var archive = Open(volume);
        using var lease = archive.TryExistingLease(exclusive: false, out var exists);
        if (lease == null && exists)
            throw new GogArchivePublicationDeferred(DownloadReason.ArchiveBusy);
        var snapshot = Read(archive);
        if (snapshot.Status == GogArchiveManifestStatus.Missing)
            return HasOrphanedArchiveReceipts(archive, ct) ? throw new GogArchiveOfferChanged() : null;
        if (snapshot.Status != GogArchiveManifestStatus.Ready)
            throw new GogArchiveOfferChanged();
        var assignment = snapshot.Assignments.FirstOrDefault(entry => entry.ProductId == job.StoreGameId);
        if (assignment == null)
            return null;

        var receipts = new List<GogArchivePackageReceipt>();
        var issues = new List<GogArchiveReceiptIssue>();
        ReadPackagesInDirectory(archive, assignment.RelativePath, receipts, issues, ct);
        if (issues.Any(issue => issue.Problem != GogArchiveReceiptProblem.PublicationPending))
            throw new GogArchiveOfferChanged();
        var pinned = job.InstalledArchiveGeneration ?? job.PublishedArchiveGeneration;
        var matching = receipts.Where(receipt => SameBinding(receipt.Assignment, assignment) &&
            receipt.PackageRevision == job.Revision && GogInstallerArchive.GetPlatformName(receipt.Platform) == job.Platform &&
            (pinned == null || receipt.GenerationId == pinned) &&
            (receipt.Evidence == GogArchiveReceiptEvidence.Provider ? job.PayloadRevision == job.Revision
                : receipt.PayloadRevision == job.PayloadRevision) && IsManagedPublishedGeneration(receipt) &&
            !receipt.HasRemoval && IncludesInstaller(snapshot.Assignments, assignment, receipt.SourceDirectory,
                receipt.Files.Select(file => file.RelativePath))).Take(2).ToArray();
        if (matching.Length > 1)
            throw new GogArchiveOfferChanged();
        var result = matching.SingleOrDefault();
        if (result != null && requirePresent)
        {
            using var source = archive.OpenDirectory(result.SourceDirectory);
            if (source == null || result.Files.Any(file => source.ObserveFile(file.RelativePath)?.Size != file.Size))
                return null;
        }
        return result;
    }

    internal async Task<(GogInstallerPackage Package, GogStagingArchiveProof Proof)> ConfirmCompletedInstallationArchiveAsync(
        DownloadSettings selection, GogArchiveVolume volume, GogArchivePackageReceipt receipt, Func<bool> current, CancellationToken ct,
        Action<GogArchivePublicationStep, string>? checkpoint)
    {
        var assignment = receipt.Assignment;
        var package = new GogInstallerPackage(assignment.ProductId, receipt.Platform, assignment.ProductTitle ?? assignment.ProductId,
            receipt.VersionLabel!, receipt.Files.Select(part => new GogInstallerDownloadFile("", part.RelativePath, part.ProviderSize)
                { Checksum = new(part.ProviderSize, part.ProviderMd5) }).ToArray())
            { Language = receipt.Language, GroupId = receipt.GroupId, BaseProductId = assignment.BaseProductId };
        var destination = new GogArchiveDestination(selection, volume,
            new(assignment.ProductId, assignment.ProductTitle ?? assignment.ProductId, assignment.BaseProductId),
            null, assignment.RelativePath);
        var payload = new GogInstallerPayload(1, receipt.PackageRevision, receipt.Files
            .Select(part => new GogInstallerPayload.FileDigest(part.RelativePath, part.Size, part.Sha256)).ToArray());
        var source = Path.Combine(volume.Root, receipt.SourceDirectory);
        var paths = receipt.Files.Select(part => Path.Combine(source, part.RelativePath)).ToArray();
        var archived = new GogDownloadedInstallerPackage(source, paths[0], paths) { LocalPayload = payload };

        GogStagingArchiveProof? proof = null;
        await PublishDownloadAsync(destination, package, archived, null, current, ct,
            confirmed: confirmed => proof = confirmed, confirmation: receipt, checkpoint: checkpoint).ConfigureAwait(false);
        return (package, proof ?? throw new IOException("The GOG installer archive was not confirmed."));
    }
}
