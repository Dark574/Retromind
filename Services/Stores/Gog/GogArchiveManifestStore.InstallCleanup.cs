using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal Task<bool> CompleteInstallCleanupAsync(DownloadSettings selection,
        GogArchiveInstallAuthorization authorization, string productId, string revision) =>
        Task.Run(async () =>
        {
            using var archive = Open(selection);
            if (!authorization.Matches(selection, archive.Id))
                return false;

            var deadline = System.Diagnostics.Stopwatch.StartNew();
            using var lease = await WaitForLeaseAsync().ConfigureAwait(false);
            var snapshot = Read(archive);
            if (snapshot.Status != GogArchiveManifestStatus.Ready ||
                snapshot.Assignments.FirstOrDefault(entry => entry.ProductId == productId) is not { } assignment)
                return false;
            using var folder = archive.OpenDirectory(assignment.RelativePath);
            if (folder == null)
                return false;

            var receipts = new List<GogArchivePackageReceipt>();
            var issues = new List<GogArchiveReceiptIssue>();
            ReadPackagesInDirectory(archive, assignment.RelativePath, receipts, issues, CancellationToken.None);
            if (issues.Count != 0)
                return false;

            var completed = false;
            foreach (var receipt in receipts.Where(receipt =>
                receipt.Assignment.ProductId == productId && receipt.PackageRevision == revision &&
                receipt.CleanupConsent == authorization.Consent && receipt.InstallCleanup?.Operation == authorization.Operation &&
                IncludesInstaller(snapshot.Assignments, assignment, receipt.SourceDirectory,
                    receipt.Files.Select(part => part.RelativePath))))
            {
                if (receipt.InstallCleanup is { Completed: false } installation)
                {
                    if (folder.ObserveFile(receipt.FileName) is not { } expected ||
                        FindReceipt(archive, assignment.RelativePath, receipt.FileName) is not { } current ||
                        current.InstallCleanup != installation || current.CleanupConsent != authorization.Consent ||
                        current.GenerationId != receipt.GenerationId)
                        return false;
                    var updated = current with { InstallCleanup = installation with { Completed = true } };
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(updated, JsonOptions);
                    Write(archive, receipt.FileName, expected.Identity, bytes, () => { }, () =>
                    {
                        archive.VerifyLease();
                        if (!IsCurrentAssignment(archive, snapshot, assignment) ||
                            archive.FindDirectory(assignment.RelativePath) != folder.Identity ||
                            folder.ObserveFile(receipt.FileName) != expected)
                            throw new IOException("The GOG installer receipt changed before completion could be recorded.");
                    }, folder);
                }
                completed = true;
            }
            return completed;

            async Task<FileStream> WaitForLeaseAsync()
            {
                while (true)
                {
                    if (archive.TryExistingLease(exclusive: true, out var exists) is { } acquired)
                        return acquired;
                    if (!exists || deadline.Elapsed >= TimeSpan.FromSeconds(5))
                        throw new GogArchivePublicationDeferred(Services.Downloads.DownloadReason.ArchiveBusy);
                    await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
                }
            }
        });
}
