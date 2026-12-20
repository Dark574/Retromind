using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogPreparedInstallSource(GogInstallerPackage Package, GogDownloadedInstallerPackage Files,
    LocalInstallerLease Lease, GogArchivePackageReceipt? Receipt = null) : IDisposable
{
    public void Dispose() => Lease.Dispose();

    internal static GogPreparedInstallComponent? CaptureStaging(GogInstallerPackage package,
        GogDownloadedInstallerPackage downloaded, string payload, int attempt)
    {
        var path = StoreDirectoryDeletionHelper.CaptureDirectory(downloaded.StagingDirectory);
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(path.Path, path.Entry);
        if (GogStagingEvidence.Read(directory) is not { Evidence.QueueJobId: { } owner } ||
            GogStagingEvidence.ReadComplete(directory, package, payload, owner) is not { } stored ||
            !FileSystemPathIdentity.Equals(path.Path, GogInstallerArchive.GetStagingDirectory(package, owner, attempt)))
            return null;
        var source = new GogPreparedStagingSource(owner, stored.Evidence.Id, StagingBinding(stored.Evidence), attempt);
        return new(package.GameId, GogInstallerArchive.GetPlatformName(package.Platform),
            GogInstallerArchive.GetRevision(package), payload, Staging: source, Installer: GogPreparedInstaller.Capture(package));
    }

    internal static GogPreparedInstallSource OpenStaging(GogPreparedInstallComponent component)
    {
        var binding = component.Staging!;
        var package = component.CreatePackage(component.Installer!);
        var path = StoreDirectoryDeletionHelper.CaptureDirectory(GogInstallerArchive.GetStagingDirectory(package, binding.Owner, binding.Attempt));
        var directory = new LinuxFileSystemHelper.DirectoryHandle(path.Path, path.Entry);
        try
        {
            if (GogStagingEvidence.ReadComplete(directory, package, component.Payload, binding.Owner) is not { } stored ||
                stored.Evidence.Id != binding.Evidence || StagingBinding(stored.Evidence) != binding.Binding)
                throw new GogInstallerPayloadUnavailableException();
            var lease = new StagingLease(path, directory, stored.Evidence, stored.Stamp);
            lease.Verify();
            var names = GogInstallerArchive.GetSafeFileNames(package);
            var files = names.Select(name => Path.Combine(path.Path, name)).ToArray();
            GogInstallerPayload? payload = null;
            if (!GogInstallerFingerprint.HasProviderIdentity(package))
            {
                var name = Path.GetFileName(GogInstallerPayload.ReceiptPath(path.Path, component.Revision));
                if (stored.Evidence.PayloadReceipt is not { } stamp || directory.ObserveFile(name) != stamp)
                    throw new GogInstallerPayloadUnavailableException();
                using var input = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
                payload = GogInstallerPayload.ReadAsync(input, CancellationToken.None).GetAwaiter().GetResult();
                if (payload is not { Files.Length: > 0 } || payload.Revision != component.Payload ||
                    !names.SequenceEqual(payload.Files.Select(file => file?.Name)) ||
                    directory.ObserveOpenedFile(input) != stamp || directory.ObserveFile(name) != stamp)
                    throw new GogInstallerPayloadUnavailableException();
            }
            return new(package, new(path.Path, GogInstallService.SelectPrimaryInstallerFile(files, package.Platform), files)
                { StagingEvidenceId = binding.Evidence, LocalPayload = payload }, lease);
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    private static string StagingBinding(GogStagingEvidence evidence) => GogArchiveManifestStore.CheckKey(new
    {
        evidence.Id, evidence.Directory, evidence.QueueJobId, evidence.PackageRevision, evidence.PayloadRevision,
        evidence.PayloadReceipt, Parts = evidence.Parts.OrderBy(part => part.Key, StringComparer.Ordinal).ToArray()
    });

    private sealed class StagingLease(StoreDirectoryDeletionHelper.DirectoryIdentity path, LinuxFileSystemHelper.DirectoryHandle directory,
        GogStagingEvidence evidence, LinuxFileSystemHelper.FileStamp receipt) : LocalInstallerLease
    {
        internal override string Root => path.Path;

        internal override void Verify()
        {
            path.Verify();
            if (directory.ObserveFile(GogStagingEvidence.Name) != receipt || !evidence.MatchesParts(directory))
                throw new GogInstallerPayloadUnavailableException();
            if (evidence.PayloadReceipt != null && directory.ObserveFile(
                Path.GetFileName(GogInstallerPayload.ReceiptPath(path.Path, evidence.PackageRevision))) != evidence.PayloadReceipt)
                throw new GogInstallerPayloadUnavailableException();
        }

        public override void Dispose() => directory.Dispose();
    }
}

internal sealed partial class GogArchiveManifestStore
{
    internal static GogPreparedInstallComponent? CapturePreparedArchive(GogArchivePackageReceipt receipt, string payload,
        GogInstallerPackage? preparedPackage = null)
    {
        var reference = new GogPreparedArchiveSource(receipt.ArchiveId, receipt.GenerationId,
            CheckReceiptKey(receipt), receipt.SourceDirectory);
        var component = new GogPreparedInstallComponent(receipt.Assignment.ProductId,
            GogInstallerArchive.GetPlatformName(receipt.Platform), receipt.PackageRevision, payload, Archive: reference);
        if (!MatchesPreparedReceipt(receipt, component))
            return null;
        if (GogInstallerArchive.GetRevision(PackageFromPreparedReceipt(receipt)) == component.Revision)
            return component;
        return preparedPackage != null && GogInstallerArchive.GetRevision(preparedPackage) == component.Revision
            ? component with { Installer = GogPreparedInstaller.Capture(preparedPackage) } : null;
    }

    internal async Task<GogPreparedInstallPlan?> PrepareArchivedUpdateAsync(DownloadSettings selection,
        GogArchiveDownload order, string baseProduct, GogQueuedInstallScope scope, CancellationToken ct)
    {
        if (checks == null || scope.Dlcs.Count > 256 || order.Target != GogArchiveTarget.Capture(selection)) return null;
        var snapshot = await checks.ReadAsync(order.Target, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            try
            {
                using var archive = Open(selection);
                using var lease = archive.TryExistingLease(exclusive: false, out _);
                if (lease == null) return null;
                var manifest = Read(archive, verifyDirectories: false);
                if (manifest.Status != GogArchiveManifestStatus.Ready) return null;
                var binding = ObserveCheckBinding(archive);
                var observations = snapshot.Shards.Where(shard => shard.Account == order.Account)
                    .SelectMany(shard => shard.Offers.Where(row => binding.Continues(row.Binding ?? shard.OfferBinding)))
                    .Where(row => row.Platform == order.Platform && row.Language == order.Language &&
                        row.SucceededAt != null && row.SucceededAt <= DateTimeOffset.UtcNow && row.Revision != null)
                    .ToLookup(row => row.ProductId, StringComparer.Ordinal);
                var assignments = manifest.Assignments.ToDictionary(assignment => assignment.ProductId, StringComparer.Ordinal);
                var receiptsByDirectory = new Dictionary<string, List<GogArchivePackageReceipt>>(StringComparer.Ordinal);
                GogPreparedInstallComponent? Prepare(string product, string? parent)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!assignments.TryGetValue(product, out var assignment) || assignment.BaseProductId != parent ||
                        observations[product].ToArray() is not [var offer]) return null;
                    if (!receiptsByDirectory.TryGetValue(assignment.RelativePath, out var receipts))
                    {
                        receipts = [];
                        var issues = new List<GogArchiveReceiptIssue>();
                        ReadPackagesInDirectory(archive, assignment.RelativePath, receipts, issues, ct);
                        if (issues.Count != 0) return null;
                        receiptsByDirectory.Add(assignment.RelativePath, receipts);
                    }
                    var matching = receipts.Where(receipt => SameBinding(receipt.Assignment, assignment) &&
                        receipt.Evidence == GogArchiveReceiptEvidence.Provider && !receipt.HasRemoval &&
                        receipt.Platform == order.Platform && receipt.Language == order.Language &&
                        receipt.PackageRevision == offer.Revision)
                        .OrderByDescending(receipt => receipt.VerifiedUtc).FirstOrDefault();
                    if (matching == null || product == order.Product.Id && matching.PackageRevision != order.ProviderRevision)
                        return null;
                    using var source = ReadSource(selection, matching, ct, pinnedManifest: manifest,
                        pinnedManifestStamp: archive.Directory.ObserveFile(GogArchiveManifest.FileName));
                    return CapturePreparedArchive(matching, matching.PayloadRevision);
                }

                if (Prepare(baseProduct, null) is not { } main) return null;
                if (scope.Dlcs.Count == 0) return new GogPreparedInstallPlan(1, main);
                var components = new List<GogPreparedInstallComponent>();
                foreach (var dlc in scope.Dlcs)
                {
                    if (Prepare(dlc.Product, baseProduct) is not { } part) return null;
                    components.Add(part with { Parent = baseProduct, Title = dlc.Title, Previous = dlc.Previous });
                }
                return new GogPreparedInstallPlan(2, main, components.ToArray(), scope.Identity, scope.Target);
            }
            catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException)
            {
                return null;
            }
        }, ct).ConfigureAwait(false);
    }

    // Older queue entries have only revisions. A single bound receipt can supply the missing descriptor.
    internal GogPreparedInstallPlan? ReconstructPreparedInstall(DownloadSettings selection, DownloadJob job,
        GogInstallPlatform platform, CancellationToken ct)
    {
        if (job.StoreGameId == null || job.PayloadRevision == null)
            return null;
        try
        {
            using var archive = Open(selection);
            using var lease = archive.TryExistingLease(exclusive: false, out _);
            if (lease == null || Read(archive, verifyDirectories: false).Assignments
                .FirstOrDefault(item => item.ProductId == job.StoreGameId) is not { } assignment)
                return null;
            var receipts = new List<GogArchivePackageReceipt>();
            var issues = new List<GogArchiveReceiptIssue>();
            ReadPackagesInDirectory(archive, assignment.RelativePath, receipts, issues, ct);
            if (issues.Count != 0)
                return null;
            var pinned = job.InstalledArchiveGeneration ?? job.PublishedArchiveGeneration;
            var matching = receipts.Where(receipt => SameBinding(receipt.Assignment, assignment) &&
                receipt.Platform == platform && receipt.PackageRevision == job.Revision && !receipt.HasRemoval &&
                (pinned == null || receipt.GenerationId == pinned) &&
                MatchesPreparedPayload(receipt, job.PayloadRevision))
                .Take(2).ToArray();
            return matching is [var receipt] && CapturePreparedArchive(receipt, job.PayloadRevision) is { } component
                ? new(1, component) : null;
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException)
        {
            return null;
        }
    }

    internal GogPreparedInstallSource OpenPreparedArchive(DownloadSettings selection,
        GogPreparedInstallComponent component, CancellationToken ct)
    {
        var reference = component.Archive!;
        GogArchivePackageReceipt receipt;
        using (var archive = Open(selection))
        {
            if (archive.Id != reference.Archive ||
                Read(archive, verifyDirectories: false).Assignments.FirstOrDefault(item => item.ProductId == component.Product) is not { } assignment ||
                FindReceipt(archive, assignment.RelativePath, GogArchivePackageReceipt.Prefix + reference.Generation + ".json") is not { } found ||
                found.SourceDirectory != reference.Directory || CheckReceiptKey(found) != reference.Binding ||
                !MatchesPreparedReceipt(found, component))
                throw new GogInstallerPayloadUnavailableException();
            receipt = found;
        }
        var package = component.Installer == null ? PackageFromPreparedReceipt(receipt) : component.CreatePackage(component.Installer);
        if (GogInstallerArchive.GetRevision(package) != component.Revision ||
            !GogInstallerArchive.GetSafeFileNames(package).ToHashSet(StringComparer.Ordinal)
                .SetEquals(receipt.Files.Select(part => part.RelativePath)))
            throw new GogInstallerPayloadUnavailableException();
        var lease = ReadSource(selection, receipt, ct);
        var folder = Path.Combine(lease.Root, receipt.SourceDirectory);
        var files = GogInstallerArchive.GetSafeFileNames(package).Select(name => Path.Combine(folder, name)).ToArray();
        return new(package, new(folder, GogInstallService.SelectPrimaryInstallerFile(files, package.Platform), files), lease, receipt);
    }

    internal static GogStagingArchiveProof CapturePreparedStagingProof(GogPreparedInstallSource source,
        GogArchiveVolume volume, string payload, CancellationToken ct)
    {
        if (source.Lease is not ArchiveInstallerLease lease || source.Receipt is not { } receipt ||
            !MatchesPreparedPayload(receipt, payload))
            throw new GogInstallerPayloadUnavailableException();
        return lease.CapturePublicationProof(volume, receipt, payload, ct);
    }

    private static bool MatchesPreparedReceipt(GogArchivePackageReceipt receipt, GogPreparedInstallComponent component) =>
        receipt.Pending == null && !receipt.HasRemoval && receipt.Assignment.ProductId == component.Product &&
        (component.Parent == null || receipt.Assignment.BaseProductId == component.Parent) &&
        receipt.PackageRevision == component.Revision && GogInstallerArchive.GetPlatformName(receipt.Platform) == component.Platform &&
        MatchesPreparedPayload(receipt, component.Payload);

    private static bool MatchesPreparedPayload(GogArchivePackageReceipt receipt, string payload) =>
        receipt.PayloadRevision == payload || receipt.Evidence == GogArchiveReceiptEvidence.Provider && receipt.PackageRevision == payload;

    private static GogInstallerPackage PackageFromPreparedReceipt(GogArchivePackageReceipt receipt)
    {
        var recorded = CreatePackage(receipt, useObservedSizes: false);
        if (receipt.Evidence != GogArchiveReceiptEvidence.LocalDownload ||
            GogInstallerArchive.GetRevision(recorded) == receipt.PackageRevision)
            return recorded;
        // A local receipt stores observed sizes without claiming provider sizes. Use them only
        // if they reconstruct the original package revision exactly.
        return CreatePackage(receipt, useObservedSizes: true);
    }

    private static GogInstallerPackage CreatePackage(GogArchivePackageReceipt receipt, bool useObservedSizes) =>
        new(receipt.Assignment.ProductId, receipt.Platform, receipt.Assignment.ProductTitle ?? receipt.Assignment.ProductId,
            receipt.VersionLabel ?? "", receipt.Files.Select(part => new GogInstallerDownloadFile("", part.RelativePath,
                useObservedSizes ? part.Size : part.ProviderSize)
                { Checksum = new(part.ProviderSize, part.ProviderMd5) }).ToArray())
        {
            Language = receipt.Language, GroupId = receipt.GroupId, BaseProductId = receipt.Assignment.BaseProductId
        };
}
