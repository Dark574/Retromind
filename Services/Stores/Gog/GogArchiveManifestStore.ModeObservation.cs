using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveModeObservationIssue
{
    MetadataChanged, ContentMismatch, Unavailable, ArchiveSpace, GogArchiveReadOnly, GogArchiveIoError,
    GogArchiveDurabilityUnconfirmed, Interrupted
}

internal sealed partial class GogArchiveManifestStore
{
    // Publishing and reading the overview may use different store instances.
    private static readonly Dictionary<(string Archive, string Generation), GogArchiveModeObservationIssue> ModeObservationIssues = [];

    internal static GogArchiveModeObservationIssue? LastModeObservationIssue(GogArchivePackageReceipt receipt)
    {
        lock (ModeObservationIssues)
            return ModeObservationIssues.TryGetValue((receipt.ArchiveId, receipt.GenerationId), out var issue) ? issue : null;
    }

    private static void RememberModeObservation(GogArchivePackageReceipt receipt, GogArchiveModeObservationIssue? issue)
    {
        lock (ModeObservationIssues)
        {
            var key = (receipt.ArchiveId, receipt.GenerationId);
            ModeObservationIssues.Remove(key);
            if (issue is not { } failure)
                return;
            if (ModeObservationIssues.Count >= 128)
                ModeObservationIssues.Remove(ModeObservationIssues.Keys.First());
            ModeObservationIssues.Add(key, failure);
        }
    }

    private async Task ObservePredecessorModesAsync(Archive archive, DownloadSettings settings,
        GogArchiveManifestSnapshot registered, LinuxFileSystemHelper.DirectoryHandle folder, string gamePath, string publishedName,
        IReadOnlyList<GogArchivePackageReceipt> priorReceipts, GogArchiveDownload? order, string? installedRevision,
        Action verifyPublication, CancellationToken ct, Action<GogStagingReceiptWrite>? stagingReceiptReplacing = null)
    {
        GogArchivePackageReceipt? previous = null;
        var metadataRenamed = false;
        try
        {
            if (ReadPackage(archive, folder, gamePath, publishedName).Receipt is not { Replaces: [var link] } published ||
                order is { } update && !update.Generations.Contains(link.GenerationId))
                return;
            // These originals get a fresh mode observation during their single full cleanup check.
            if (published.ImportedCleanupConsent is { } imported && imported == settings.ConfirmedGogImportedCleanupConsent)
                return;
            previous = priorReceipts.SingleOrDefault(receipt => GogArchivePredecessor.From(receipt) == link &&
                published.IsReplacementFor(receipt) && (installedRevision == null || order != null ||
                    receipt.PackageRevision == installedRevision));
            if (previous is not { Origin: GogArchiveReceiptOrigin.Adopted or GogArchiveReceiptOrigin.Downloaded } found ||
                found.Files.All(part => part.RecordedFileIdentity.HasMode))
                return;

            var issue = await CheckAndRecordAsync(found, published).ConfigureAwait(false);
            RememberModeObservation(found, issue);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (previous != null)
                RememberModeObservation(previous, GogArchiveModeObservationIssue.Interrupted);
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException or HttpRequestException)
        {
            if (previous != null)
                RememberModeObservation(previous, GogArchivePublication.StorageFailure(ex) switch
                {
                    DownloadReason.ArchiveSpace => GogArchiveModeObservationIssue.ArchiveSpace,
                    DownloadReason.GogArchiveReadOnly => GogArchiveModeObservationIssue.GogArchiveReadOnly,
                    DownloadReason.GogArchiveIoError => GogArchiveModeObservationIssue.GogArchiveIoError,
                    DownloadReason.GogArchiveDurabilityUnconfirmed => GogArchiveModeObservationIssue.GogArchiveDurabilityUnconfirmed,
                    _ when metadataRenamed => GogArchiveModeObservationIssue.GogArchiveDurabilityUnconfirmed,
                    _ => GogArchiveModeObservationIssue.Unavailable
                });
        }

        async Task<GogArchiveModeObservationIssue?> CheckAndRecordAsync(GogArchivePackageReceipt predecessor,
            GogArchivePackageReceipt replacement)
        {
            verifyPublication();
            if (settings.GogCleanupFileSystem != null && settings.GogCleanupFileSystem != archive.Directory.ReadExtFileSystemBinding() ||
                predecessor.SourceIdentity is not { } expectedSource || predecessor.Cleanup != null || predecessor.RemovalHistory != null)
                return GogArchiveModeObservationIssue.MetadataChanged;

            var relatedProducts = registered.Assignments
                .Where(entry => ContainsDirectory(entry.RelativePath, predecessor.SourceDirectory))
                .Select(entry => entry.ProductId).ToHashSet(StringComparer.Ordinal);
            var overview = ReadOverview(archive, ct, checkMissingReceipts: false, integrityProducts: relatedProducts);
            var stamp = ReceiptStamp(overview, predecessor);
            var checkedReceipt = overview.Receipts.SingleOrDefault(receipt =>
                GogArchivePredecessor.From(receipt) == GogArchivePredecessor.From(predecessor));
            var checkedReplacement = overview.Receipts.SingleOrDefault(receipt => receipt.GenerationId == replacement.GenerationId);
            if (stamp is not { } expectedReceipt || checkedReceipt == null ||
                !checkedReceipt.Files.SequenceEqual(predecessor.Files) || checkedReceipt.SourceIdentity != expectedSource ||
                checkedReceipt.Cleanup != null || checkedReceipt.RemovalHistory != null || checkedReceipt.Origin != predecessor.Origin ||
                checkedReplacement is not { Replaces: [var observedLink] } || observedLink != GogArchivePredecessor.From(checkedReceipt) ||
                !checkedReplacement.IsReplacementFor(checkedReceipt) ||
                !IsCurrentReceiptAssignment(archive, registered, checkedReceipt) ||
                !CanRebindReceipt(overview, RebindingOwners(overview), checkedReceipt) ||
                overview.Receipts.SelectMany(receipt => receipt.OriginalPublications()).SelectMany(p => p.Originals)
                    .Any(link => link.Generation == checkedReceipt.GenerationId && (link.Progress != null || link.Reviewed != null)))
                return GogArchiveModeObservationIssue.MetadataChanged;

            using var source = archive.OpenDirectory(checkedReceipt.SourceDirectory);
            if (source?.Identity != expectedSource || !ExpectedParts())
                return GogArchiveModeObservationIssue.MetadataChanged;
            var observations = new LinuxFileSystemHelper.FileStamp[checkedReceipt.Files.Length];
            var modes = ImmutableArray.CreateBuilder<GogArchiveObservedMode>();
            for (var index = 0; index < observations.Length; index++)
            {
                var part = checkedReceipt.Files[index];
                var recorded = part.RecordedFileIdentity;
                if (source.ObserveFile(part.RelativePath) is not { } actual ||
                    !recorded.MatchesArchiveObservation(actual, allowMountChange: false))
                    return GogArchiveModeObservationIssue.MetadataChanged;
                observations[index] = actual;
                if (!recorded.HasMode)
                    modes.Add(new(part.RelativePath, actual.Mode));
            }

            if (checkedReceipt.ModeObservation is { } existing)
            {
                if (!existing.Parts.SequenceEqual(modes))
                    return GogArchiveModeObservationIssue.MetadataChanged;
                // A previous attempt can leave the receipt visible after a failed directory sync.
                // Confirm it via the checked handle without reading the installer parts again.
                SynchronizeExistingMetadata(folder, checkedReceipt.FileName, expectedReceipt, verifyLocation: RequireCurrent);
                return null;
            }

            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                for (var index = 0; index < observations.Length; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    var part = checkedReceipt.Files[index];
                    var before = observations[index];
                    using var stream = source.OpenRegularFile(part.RelativePath, FileMode.Open, FileAccess.Read, before.Identity, out _);
                    if (source.ObserveOpenedFile(stream) != before)
                        return GogArchiveModeObservationIssue.MetadataChanged;
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.PredecessorPartHashing, part.RelativePath);
                    var digests = await ReadFileDigestsAsync(stream, part.Size, buffer, _ => { }, ct, includeMd5: false).ConfigureAwait(false);
                    if (source.ObserveOpenedFile(stream) != before || source.ObserveFile(part.RelativePath) != before)
                        return GogArchiveModeObservationIssue.MetadataChanged;
                    if (digests is not { } verified || !verified.Sha256.Equals(part.Sha256, StringComparison.OrdinalIgnoreCase))
                        return GogArchiveModeObservationIssue.ContentMismatch;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }

            var updated = checkedReceipt with { ModeObservation = new(DateTimeOffset.UtcNow, replacement.GenerationId, modes.ToImmutable()) };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(updated, JsonOptions);
            if (bytes.Length > MaxReceiptBytes || !ValidateReceipt(updated, archive.Id, predecessor.Assignment.RelativePath, updated.FileName))
                return GogArchiveModeObservationIssue.Unavailable;
            GogArchivePublication.RequirePersistentFileSystem(folder);
            Write(archive, updated.FileName, expectedReceipt.Identity, bytes, () => metadataRenamed = true, RequireCurrent, folder,
                stagingReceiptReplacing == null ? null : prepared =>
                {
                    if (folder.ObserveFile(updated.FileName) != expectedReceipt)
                        throw new GogArchiveOfferChanged();
                    stagingReceiptReplacing(new(GogArchiveTarget.Capture(settings), FromDirectory(gamePath, updated.FileName),
                        folder, expectedReceipt, prepared, bytes));
                });
            if (checks != null && VerifiedContent(updated, source.Identity, updated.Files.Select((part, index) =>
                    (part.RelativePath, Stamp: observations[index]))
                .ToDictionary(file => file.RelativePath, file => file.Stamp, StringComparer.Ordinal),
                updated.ModeObservation!.ObservedUtc) is { } content)
                RecordArchiveCheckChanges(settings, archive, [], content);
            return null;

            bool ExpectedParts()
            {
                var names = checkedReceipt.Files.Select(part => part.RelativePath).ToHashSet(StringComparer.Ordinal);
                var installers = names.Where(IsInstallerEntry).ToArray();
                return installers is [var primary] &&
                    ReadExplicitInstallerFiles(source, new(checkedReceipt.SourceDirectory, primary)).ToHashSet(StringComparer.Ordinal).SetEquals(names);
            }

            void RequireCurrent()
            {
                verifyPublication();
                if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != overview.ManifestStamp ||
                    !MatchesOriginalReceiptIndex(archive, overview) || archive.FindDirectory(checkedReceipt.SourceDirectory) != expectedSource ||
                    !ExpectedParts() || checkedReceipt.Files.Where((part, index) =>
                        source.ObserveFile(part.RelativePath) != observations[index]).Any())
                    throw new IOException("The GOG installer set or its recorded provenance changed during verification.");
            }
        }
    }
}
