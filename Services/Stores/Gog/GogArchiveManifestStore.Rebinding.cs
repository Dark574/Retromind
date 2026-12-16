using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveVerifiedPart(LinuxFileSystemHelper.EntryIdentity Directory, LinuxFileSystemHelper.FileStamp Stamp);
internal sealed record GogArchiveRebindingGeneration(GogArchivePackageReceipt Receipt, LinuxFileSystemHelper.FileStamp ReceiptStamp,
    LinuxFileSystemHelper.EntryIdentity Source, ImmutableArray<LinuxFileSystemHelper.FileStamp> Files);
internal sealed record GogArchiveRebindingPlan(GogArchiveTarget Target, LinuxFileSystemHelper.EntryIdentity ArchiveDirectory,
    LinuxFileSystemHelper.FileStamp ManifestStamp, IReadOnlyList<GogArchiveRebindingGeneration> Generations);
internal sealed record GogArchiveRebindingResult(GogArchiveIntegrityStatus Status, IReadOnlySet<string> Updated, int Total);

internal sealed partial class GogArchiveManifestStore
{
    private static GogArchiveRebindingPlan? PlanRebinding(Archive archive, DownloadSettings selection, GogArchiveOverview checkedOverview,
        IReadOnlyList<GogArchivePackageReceipt> checkedReceipts, List<GogArchiveIntegrityFile> findings,
        Dictionary<(string Directory, string Name), GogArchiveVerifiedPart> verified, CancellationToken ct)
    {
        // A single-generation integrity check does not otherwise load the receipts of other products.
        var overview = ReadOverview(archive, ct);
        if (overview.Manifest.Status != GogArchiveManifestStatus.Ready || overview.ManifestStamp is not { } manifest ||
            checkedOverview.ManifestStamp != manifest)
            return null;

        var owners = RebindingOwners(overview);
        var byGeneration = findings.ToLookup(file => file.Generation, StringComparer.Ordinal);
        var candidates = new List<GogArchiveRebindingGeneration>();
        foreach (var receipt in checkedReceipts)
        {
            ct.ThrowIfCancellationRequested();
            var results = byGeneration[receipt.GenerationId];
            if (!results.Any(file => file.Finding == GogArchiveIntegrityFinding.IdentityChanged) ||
                results.Any(file => file.Finding is not (GogArchiveIntegrityFinding.Match or GogArchiveIntegrityFinding.IdentityChanged)) ||
                !CanRebindReceipt(overview, owners, receipt) ||
                ReceiptStamp(checkedOverview, receipt) is not { } originalStamp || ReceiptStamp(overview, receipt) != originalStamp)
                continue;

            var parts = receipt.Files.Select(file => verified[(receipt.SourceDirectory, file.RelativePath)]).ToArray();
            var candidate = new GogArchiveRebindingGeneration(receipt, originalStamp, parts[0].Directory,
                parts.Select(part => part.Stamp).ToImmutableArray());
            if (parts.All(part => part.Directory == candidate.Source) && RebindingFilesCurrent(archive, candidate))
                candidates.Add(candidate);
        }
        return candidates.Count == 0 ? null : new(GogArchiveTarget.Capture(selection), archive.Directory.Identity, manifest, candidates);
    }

    internal Task<GogArchiveRebindingResult> RebindVerifiedInstallersAsync(DownloadSettings selection, GogArchiveRebindingPlan plan,
        Func<bool> current, IProgress<int>? progress, CancellationToken ct) => Task.Run(() =>
    {
        var updated = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (GogArchiveTarget.Capture(selection) != plan.Target || !current())
                return Result(GogArchiveIntegrityStatus.Changed);
            using var archive = Open(selection);
            if (archive.Directory.Identity != plan.ArchiveDirectory)
                return Result(GogArchiveIntegrityStatus.Changed);
            using var lease = archive.TryLease();
            if (lease == null)
                return Result(GogArchiveIntegrityStatus.Busy);

            var overview = ReadOverview(archive, ct);
            var owners = RebindingOwners(overview);
            var observations = new Dictionary<string, GogArchiveDirectoryObservation>(overview.Directories, StringComparer.Ordinal);
            overview = overview with { Directories = observations };
            var revoked = false;
            var processed = 0;
            foreach (var candidate in plan.Generations)
            {
                RequireArchive();
                var receipt = candidate.Receipt;
                if (CanRebindReceipt(overview, owners, receipt) && ReceiptStamp(overview, receipt) == candidate.ReceiptStamp)
                {
                    using var folder = archive.OpenDirectory(receipt.Assignment.RelativePath);
                    if (folder != null && FilesCurrent(folder))
                    {
                        if (!revoked)
                        {
                            // Revocation must reach disk before a receipt can carry the copied files' new identities.
                            RevokeOriginals(archive, restoring: false);
                            revoked = true;
                        }
                        var metadata = receipt is { Replaces.IsEmpty: true, CleanupConsent: null, Cleanup: null, InstallCleanup: null,
                            OriginalPublication: null, PreparedPublications.IsDefaultOrEmpty: true, PreparedByInstallation: null,
                            DownloadCompletion: null } ? receipt : WithoutCleanupAuthority(receipt);
                        var replacement = metadata with
                        {
                            SchemaVersion = Math.Max(receipt.SchemaVersion, GogArchivePackageReceipt.CurrentSchema),
                            Origin = metadata.RemovalHistory == null ? receipt.Origin : metadata.Origin,
                            SourceIdentity = candidate.Source,
                            Files = receipt.Files.Select((part, index) => part with { FileIdentity = candidate.Files[index] }).ToImmutableArray()
                        };
                        var bytes = JsonSerializer.SerializeToUtf8Bytes(replacement, JsonOptions);
                        if (bytes.Length <= MaxReceiptBytes && ValidateReceipt(replacement, archive.Id, receipt.Assignment.RelativePath, receipt.FileName))
                        {
                            Write(archive, receipt.FileName, candidate.ReceiptStamp.Identity, bytes, () => { }, () =>
                            {
                                RequireArchive();
                                // Receipts sharing these files can only be written in an assigned ancestor directory.
                                var path = receipt.SourceDirectory;
                                while (true)
                                {
                                    TrackCleanupDirectory(archive, observations, path);
                                    if (path == ".") break;
                                    path = Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent : ".";
                                }
                                if (!FilesCurrent(folder))
                                    throw new IOException("The checked installer or its package receipt changed before publication.");
                            }, folder);
                            updated.Add(receipt.GenerationId);
                            TrackCleanupDirectory(archive, observations, receipt.Assignment.RelativePath, receipt.FileName);
                        }
                    }
                }
                progress?.Report(++processed);

                bool FilesCurrent(LinuxFileSystemHelper.DirectoryHandle folder) =>
                    archive.FindDirectory(receipt.Assignment.RelativePath) == folder.Identity &&
                    folder.ObserveFile(receipt.FileName) == candidate.ReceiptStamp && RebindingFilesCurrent(archive, candidate);
            }
            return Result(updated.Count == plan.Generations.Count ? GogArchiveIntegrityStatus.Complete : GogArchiveIntegrityStatus.Incomplete);

            void RequireArchive()
            {
                ct.ThrowIfCancellationRequested();
                archive.VerifyLease();
                if (!current() || archive.Directory.ObserveFile(GogArchiveManifest.FileName) != plan.ManifestStamp)
                    throw new IOException("The archive changed since the integrity check.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Result(GogArchiveIntegrityStatus.Cancelled); }
        catch (Exception ex) when (IsFileError(ex)) { return Result(GogArchiveIntegrityStatus.Changed); }

        GogArchiveRebindingResult Result(GogArchiveIntegrityStatus state) => new(state, updated, plan.Generations.Count);
    }, CancellationToken.None);

    private static ILookup<(string Directory, string Name), string> RebindingOwners(GogArchiveOverview overview) => overview.Receipts
        .SelectMany(receipt => receipt.Files.Select(file => (receipt.SourceDirectory, file.RelativePath, receipt.GenerationId)))
        .ToLookup(file => (file.SourceDirectory, file.RelativePath), file => file.GenerationId);

    private static bool CanRebindReceipt(GogArchiveOverview overview, ILookup<(string Directory, string Name), string> owners,
        GogArchivePackageReceipt receipt) =>
        !receipt.HasRemoval && receipt.Cleanup is not { Steps.IsEmpty: false } &&
        !HasRelevantCleanupIssue(overview, receipt.SourceDirectory, receipt.Assignment.RelativePath) &&
        receipt.Files.All(file => owners[(receipt.SourceDirectory, file.RelativePath)].SequenceEqual([receipt.GenerationId])) &&
        !overview.Manifest.IgnoredImports.Any(ignore => ignore.Directory == receipt.SourceDirectory &&
            receipt.Files.Any(file => ignore.Files.Contains(file.RelativePath, StringComparer.Ordinal)));

    private static LinuxFileSystemHelper.FileStamp? ReceiptStamp(GogArchiveOverview overview, GogArchivePackageReceipt receipt) =>
        overview.Directories.GetValueOrDefault(receipt.Assignment.RelativePath)?.Metadata
            .FirstOrDefault(entry => entry.Name == receipt.FileName)?.Stamp;

    private static bool RebindingFilesCurrent(Archive archive, GogArchiveRebindingGeneration candidate)
    {
        var receipt = candidate.Receipt;
        using var source = archive.OpenDirectory(receipt.SourceDirectory);
        if (source?.Identity != candidate.Source)
            return false;
        var names = receipt.Files.Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in names.Where(IsInstallerEntry))
        {
            var discovered = ReadExplicitInstallerFiles(source, new(receipt.SourceDirectory, entry));
            if (discovered.Count == 0 || !discovered.All(names.Contains))
                return false;
        }
        return receipt.Files.Select((file, index) => source.ObserveFile(file.RelativePath) == candidate.Files[index]).All(matches => matches) &&
            archive.FindDirectory(receipt.SourceDirectory) == source.Identity;
    }
}
