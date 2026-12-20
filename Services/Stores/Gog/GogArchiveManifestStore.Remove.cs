using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveCompletionRun(GogArchiveCleanupRun Status, IReadOnlyList<DownloadJob> Jobs,
    IReadOnlyList<GogArchiveLibraryCompletion> Installations);

internal sealed partial class GogArchiveManifestStore
{
    internal async Task<GogArchiveCompletionRun> RunCompletionCleanupAsync(DownloadSettings selection,
        IReadOnlyList<DownloadJob> jobs, IReadOnlyList<GogArchiveLibraryCompletion> installations, Func<bool> current,
        bool transferOnly = false, Action<GogStagingReceiptWrite>? stagingReceiptReplacing = null)
    {
        var completions = new CompletionHandoff(installations, transferOnly, stagingReceiptReplacing);
        var status = await Task.Run(() => RunCleanupCoreAsync(selection, jobs, current, null, null,
            CancellationToken.None, completions)).ConfigureAwait(false);
        return new(status, completions.Jobs, completions.Installations);
    }

    internal Task<GogArchiveCleanupRun> RunCleanupAsync(DownloadSettings selection, IReadOnlyList<DownloadJob> completedJobs,
        Func<bool> current, string? retry = null, CancellationToken ct = default) =>
        Task.Run(() => RunCleanupCoreAsync(selection, completedJobs, current, retry, null, ct), ct);

    internal Task<GogArchiveCleanupRun> RunReviewedOriginalCleanupAsync(DownloadSettings selection,
        GogArchiveManualCleanupRow reviewed, Func<bool> current, CancellationToken ct) =>
        Task.Run(() => RunCleanupCoreAsync(selection, [], current, null, reviewed, ct), ct);

    private sealed class CleanupStateException : IOException;

    private async Task<GogArchiveCleanupRun> RunCleanupCoreAsync(DownloadSettings selection,
        IReadOnlyList<DownloadJob> completedJobs, Func<bool> current, string? retry,
        GogArchiveManualCleanupRow? reviewed, CancellationToken ct,
        CompletionHandoff? handoff = null)
    {
        if (!current() || reviewed == null && handoff == null && selection.ConfirmedGogCleanupConsent == null)
            return GogArchiveCleanupRun.Protected;

        try
        {
            using var archive = Open(selection);
            var consent = selection.CleanupConsentFor(archive.Id).GetValueOrDefault();
            if (reviewed == null && handoff == null && consent == Guid.Empty)
                return GogArchiveCleanupRun.Protected;
            var completionOnly = reviewed == null && (consent == Guid.Empty || handoff?.TransferOnly == true);
            if (completionOnly && completedJobs.Count == 0 && handoff?.PendingInstalls.Count is not > 0)
                return GogArchiveCleanupRun.Finished;
            var fileSystem = archive.Directory.ReadExtFileSystemBinding();
            var canRebind = selection.GogCleanupFileSystem != null && selection.GogCleanupFileSystem == fileSystem;
            if (selection.GogCleanupFileSystem != null && !canRebind ||
                reviewed == null && consent != Guid.Empty && !GogArchiveVolume.MatchesCleanupMedium(selection, archive.Directory, fileSystem))
                return GogArchiveCleanupRun.VolumeUnavailable;
            using var lease = archive.TryExistingLease(exclusive: true, out var exists);
            if (lease == null)
                return exists ? GogArchiveCleanupRun.Busy : GogArchiveCleanupRun.Protected;

            var clock = Stopwatch.StartNew();
            var overview = await LoadOverviewAsync(selection, ct).ConfigureAwait(false);
            if (overview.Manifest.Status == GogArchiveManifestStatus.UnsupportedVersion && archiveUse != null && reserveCleanup != null &&
                Read(archive, verifyDirectories: false, showRemoval: true).Document is { Removal: { } retirement } &&
                IsCompletedRetirement(retirement))
            {
                if (!ResumeCompletedRetirement(selection, archive, retirement, current, ct)) return GogArchiveCleanupRun.Busy;
                overview = await LoadOverviewAsync(selection, ct).ConfigureAwait(false);
            }
            if (overview.Manifest.Status is GogArchiveManifestStatus.VolumeDifferent or GogArchiveManifestStatus.VolumeMissing)
                return GogArchiveCleanupRun.VolumeUnavailable;
            if (overview.Manifest.Status != GogArchiveManifestStatus.Ready || reviewed == null && overview.Issues.Count != 0 ||
                !MatchesOverview(archive, overview, ct))
                return GogArchiveCleanupRun.Protected;

            var observations = new Dictionary<string, GogArchiveDirectoryObservation>(overview.Directories, StringComparer.Ordinal);
            overview = overview with { Directories = observations };
            var interruptOriginals = new OriginalCleanupInterruption();
            var receipts = overview.Receipts.ToArray();
            IReadOnlyCollection<string>? scope = null;
            var changedFolders = new HashSet<string>(StringComparer.Ordinal);
            var checkedSets = new Dictionary<string, GogArchiveContentObservation>(StringComparer.Ordinal);
            var publicationGenerations = receipts.Where(receipt => receipt.UsesPublicationCleanup)
                .Select(receipt => receipt.GenerationId).ToHashSet(StringComparer.Ordinal);
            var completedProducts = receipts.Where(receipt => CompletedRemoval(receipt) && (handoff != null || IsPublicationRetirement(receipt)))
                .Select(receipt => receipt.Assignment.ProductId).ToHashSet(StringComparer.Ordinal);
            if (handoff != null)
                completedProducts.UnionWith(receipts.Where(receipt => receipt.OriginalPublications().Any(publication =>
                    publication.Originals.Any(link => IsCompletedOriginalRemoval(link.Progress, link))))
                    .Select(receipt => receipt.Assignment.ProductId));
            if (retry != null && receipts.FirstOrDefault(r => r.GenerationId == retry) is { } retried)
                completedProducts.Add(retried.Assignment.ProductId);
            try
            {
                if (reviewed == null && handoff != null &&
                    (completedJobs.Count != 0 || handoff.PendingInstalls.Count != 0 || receipts.Any(r =>
                        r.InstallCleanup != null || r.OriginalPublication != null || r.PreparedByInstallation != null ||
                        !r.PreparedPublications.IsDefaultOrEmpty ||
                        !r.UsesPublicationCleanup && r.CleanupConsent != null)))
                {
                    try
                    {
                        ApplyCompletionProofs(archive, selection, overview, receipts, completedJobs, handoff,
                            receipt =>
                            {
                                scope = [receipt.Assignment.RelativePath];
                                SaveReceipt(receipt);
                            }, RequireCurrent, path => changedFolders.Add(path));
                        // The lease covers the whole batch. Revalidate the complete overview
                        // before acknowledging any handoff to the queue or using its authority.
                        RequireCurrent();
                        if (!MatchesOverview(archive, overview, ct)) throw new CleanupStateException();
                    }
                    catch
                    {
                        handoff?.Jobs.Clear();
                        handoff?.Installations.Clear();
                        throw;
                    }
                    finally { scope = null; }
                }
                if (!completionOnly)
                    RecordInterruptedCleanup(archive, selection, receipts, canRebind, SaveReceipt, path => TrackDirectory(path), ct);
            }
            catch
            {
                RecordChecks();
                throw;
            }
            if (completionOnly)
            {
                CompactCompletedRemovals(selection, archive, overview with { Receipts = receipts }, observations,
                    completedProducts, current, changedFolders, ct);
                RecordChecks();
                return GogArchiveCleanupRun.Finished;
            }
            overview = overview with { Receipts = receipts };

            var finishedGroups = new HashSet<string>(StringComparer.Ordinal);
            var deferred = false;
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                var importedDecisions = reviewed == null &&
                    selection.ConfirmedGogImportedCleanupConsent is { } importedConsent &&
                    receipts.Any(receipt => receipt.ImportedCleanupConsent == importedConsent)
                    ? ReadImportedCleanupDecisions(archive, confirm: true) : null;
                var preview = BuildCleanupPreview(selection, overview, clock, ct, importedDecisions);
                deferred = preview.Rows.Any(row => row.Reason == GogArchiveCleanupReason.ReplacementInUse &&
                    row.Replacement?.UsesPublicationCleanup == true);
                if (preview.Rows.Any(row => row.ImportedConsent != null))
                    ActiveOriginalCleanup[archive.Id] = interruptOriginals;
                var candidates = preview.Rows.Where(row => row.Replacement != null && row.Previous.Cleanup?.OriginalRevision == null &&
                    row.Previous.Cleanup?.ReviewedOriginal != true &&
                    row.Previous.Origin is GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted &&
                    row.Reason is GogArchiveCleanupReason.None or GogArchiveCleanupReason.AdoptedConsentRequired &&
                    (retry == null || row.Previous.GenerationId == retry))
                    .ToLookup(row => row.Replacement!.GenerationId, StringComparer.Ordinal);
                if (reviewed != null || receipts.Any(r => r.OriginalPublications().Any()))
                {
                    ActiveOriginalCleanup[archive.Id] = interruptOriginals;
                    await RunOriginalReplacementsAsync(archive, selection, overview, receipts, consent, retry,
                        reviewed, buffer, path => TrackDirectory(path), canRebind, CleanRecordedPredecessors, SaveReceipt,
                        RequireCurrent, RequireSnapshot, RequireRequested, ct, RecordReplacement, ReserveSource, SetScope, preview.References).ConfigureAwait(false);
                }
                if (reviewed != null)
                {
                    if (!ReviewedRemovalCompleted(archive, receipts, reviewed))
                        return GogArchiveCleanupRun.Protected;
                    CompactCompletedRemovals(selection, archive, overview with { Receipts = receipts }, observations,
                        completedProducts, current, changedFolders, ct);
                    return GogArchiveCleanupRun.Finished;
                }
                foreach (var group in candidates.Where(group => !finishedGroups.Contains(group.Key)))
                {
                    RequireCurrent();
                    using var replacement = new HeldCleanupReplacement(archive, group.First().Replacement!, canRebind);
                    await CleanRecordedPredecessors(group.Key, replacement).ConfigureAwait(false);
                }
                CompactCompletedRemovals(selection, archive, overview with { Receipts = receipts }, observations,
                    completedProducts, current, changedFolders, ct);
                // A prepared replacement or staging handoff may still pin the
                // receipt's metadata after its predecessor's files were removed.
                // Retry the existing compaction on source release and restart.
                if (archiveUse != null && completedProducts.Count != 0)
                {
                    var byGeneration = receipts.ToDictionary(receipt => receipt.GenerationId, StringComparer.Ordinal);
                    deferred |= receipts.Any(receipt => CompletedRemoval(receipt) && IsPublicationRetirement(receipt) &&
                        observations.TryGetValue(receipt.Assignment.RelativePath, out var observed) &&
                        observed.Metadata.Any(item => item.Name == receipt.FileName) &&
                        (receipt.Cleanup?.Replacement ?? receipt.RemovalHistory?.Replacement) is { } successor &&
                        byGeneration.TryGetValue(successor, out var replacement) &&
                        archiveUse(new(DownloadStore.Gog, archive.Id, replacement.Assignment.ProductId, successor, replacement.PackageRevision)) != ArchiveUse.None);
                }

                async Task CleanRecordedPredecessors(string generation, HeldCleanupReplacement replacement)
                {
                    finishedGroups.Add(generation);
                    foreach (var row in candidates[generation])
                    {
                        RequireCurrent();
                        var previous = receipts.First(r => r.GenerationId == row.Previous.GenerationId);
                        SetScope(previous.SourceDirectory, row.Replacement!.SourceDirectory,
                            previous.Assignment.RelativePath, row.Replacement.Assignment.RelativePath);
                        if (reserveCleanup == null && installerDirectoryInUse?.Invoke(archive.Id, previous.SourceDirectory) == true)
                            continue;
                        if (previous.Cleanup is { OriginalRevision: not null } or { ReviewedOriginal: true }) continue;
                        var publication = row.Replacement!.UsesPublicationCleanup;
                        var usage = publication ? PublicationRemovalPlan(archive, previous) : null;
                        using var publicationReservation = usage != null && reserveCleanup != null
                            ? reserveCleanup(usage.Key, handoff?.Jobs ?? [], row.Replacement, usage)
                            : null;
                        if (publication && reserveCleanup != null && publicationReservation == null)
                        {
                            deferred = true;
                            continue;
                        }
                        var state = previous.Cleanup;
                        if (!publication && state?.HasRemoval != true)
                            continue;
                        if (state == null)
                        {
                            if (!row.Replacement!.UsesPublicationCleanup)
                                continue;
                            Guid? operation = row.Replacement!.DownloadCompletion is { } download &&
                                download.Predecessors.Contains(previous.GenerationId) ? download.Operation : null;
                            if (operation == null)
                                continue;
                            state = new(operation.Value, generation, consent, false, [], ImportedConsent: row.ImportedConsent);
                            previous = SaveProgress(previous, state);
                        }
                        if (state.Replacement != generation || state.Consent != consent)
                            continue;
                        var expanded = state.ImportedConsent != null;
                        if (expanded && (state.ImportedConsent != row.ImportedConsent || importedDecisions?.IsCurrent(archive) != true))
                            continue;
                        if (!expanded && IsReviewedOriginalPair(previous, row.Replacement!))
                            continue;
                        if (previous.Origin == GogArchiveReceiptOrigin.Adopted && !state.OriginalApproved && !expanded ||
                            state.Block != GogArchiveCleanupBlock.None && retry == null)
                            continue;
                        if (expanded && retry == null &&
                            state.Steps.Any(step => step.State is not (GogArchiveCleanupStepState.Pending or GogArchiveCleanupStepState.Removed)))
                            continue;
                        var authority = previous.Origin == GogArchiveReceiptOrigin.Adopted
                            ? ReadImportedCleanupDecisions(archive) : null;
                        if (previous.Origin == GogArchiveReceiptOrigin.Adopted)
                        {
                            var entry = previous.Files.SingleOrDefault(p => IsInstallerEntry(p.RelativePath));
                            if (entry == null || authority == null ||
                                IsReviewProtectedByDecision(authority.Entries.GetValueOrDefault(new(previous.Assignment.ProductId,
                                    new(previous.SourceDirectory, entry.RelativePath))))) continue;
                        }
                        using var reservation = publication ? null : ReserveSource(previous.Assignment.ProductId, previous.GenerationId, previous.PackageRevision);
                        if (!publication && reserveCleanup != null && reservation == null) continue;
                        if (state.Workspace == null && Enumerable.Range(0, previous.Files.Length).All(index => !ShouldCheck(state, index)))
                            continue;

                        if (!await replacement.VerifyAsync(buffer, RequireCurrent, RequireRequested, checkpoint, ct).ConfigureAwait(false))
                        {
                            SaveProgress(previous, state with { Block = GogArchiveCleanupBlock.Replacement });
                            continue;
                        }
                        RecordReplacement(replacement);

                        using var source = OpenCleanupSource(archive, previous, canRebind);
                        if (source == null)
                        {
                            SaveProgress(previous, state with { Block = GogArchiveCleanupBlock.Source });
                            continue;
                        }
                        if (state.Steps.Any(step => step.State == GogArchiveCleanupStepState.Removed &&
                            source.ReadEntry(previous.Files[step.Index].RelativePath, out _) != null))
                        {
                            SaveProgress(previous, state with { Block = GogArchiveCleanupBlock.Parts });
                            continue;
                        }

                        var pending = state.Steps.FirstOrDefault(step => step.State == GogArchiveCleanupStepState.Pending)?.Index;
                        var indices = Enumerable.Range(0, previous.Files.Length).OrderBy(index => pending == index ? 0 :
                            expanded && IsInstallerEntry(previous.Files[index].RelativePath) ? 2 : 1)
                            .Where(index => ShouldCheck(state, index)).ToArray();
                        var verified = new List<RemovalPart>();
                        using var original = expanded && state.Workspace == null
                            ? new HeldCleanupReplacement(archive, previous, canRebind, imported: state) : null;
                        if (state.Workspace == null)
                        {
                            if (original != null && (!OriginalMembershipCurrent() ||
                                !await original.VerifyAsync(buffer, RequireCurrent, RequireRequested, checkpoint, ct).ConfigureAwait(false)))
                            {
                                SaveProgress(previous, state with { Block = GogArchiveCleanupBlock.Parts });
                                continue;
                            }

                            // No irreversible operation until every remaining part has passed.
                            foreach (var index in indices)
                            {
                                RequireCurrent();
                                var part = previous.Files[index];
                                if (original != null)
                                {
                                    var checkedPart = original.GetPart(part.RelativePath);
                                    verified.Add(new(part.RelativePath, checkedPart.Stamp));
                                    continue;
                                }
                                LinuxFileSystemHelper.FileStamp? stamp;
                                try { stamp = source.ObserveFile(part.RelativePath); }
                                catch (IOException)
                                {
                                    RecordFailure(index, GogArchiveCleanupStepState.Changed);
                                    continue;
                                }
                                if (stamp == null || !(publication ? part.RecordedFileIdentity.MatchesArchiveObservation(stamp.Value, canRebind) &&
                                    (previous.ModeObservation?.Parts.FirstOrDefault(observed => observed.RelativePath == part.RelativePath) is not { } mode ||
                                        stamp.Value.Mode == mode.Mode) :
                                    MatchesCompleteReceipt(part, stamp.Value, canRebind)))
                                {
                                    RecordFailure(index, stamp == null ? GogArchiveCleanupStepState.Missing : GogArchiveCleanupStepState.Changed);
                                    continue;
                                }
                                try
                                {
                                    // Complete, unchanged publication evidence already proves these bytes.
                                    // The removal executor pins and rechecks the full current stamp.
                                    if (!(publication && previous.SourceIdentity != null && MatchesCompleteReceipt(part, stamp.Value, canRebind)))
                                    {
                                        using var input = source.OpenRegularFile(part.RelativePath, FileMode.Open, FileAccess.Read, stamp.Value.Identity, out _);
                                        if (!await VerifyCleanupDigestsAsync(input, part, buffer, _ => RequireRequested(), ct).ConfigureAwait(false) ||
                                            source.ObserveOpenedFile(input) != stamp)
                                        {
                                            RecordFailure(index, GogArchiveCleanupStepState.Changed);
                                            continue;
                                        }
                                    }
                                }
                                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
                                {
                                    RecordFailure(index, GogArchiveCleanupStepState.Failed, GogArchiveCleanupFailure.Read);
                                    continue;
                                }
                                checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupFileChecked, FromDirectory(previous.SourceDirectory, part.RelativePath));
                                verified.Add(new(part.RelativePath, stamp.Value));
                            }
                            if (verified.Count != indices.Length ||
                                indices.Length != previous.Files.Length - previous.RemovedPartIndices.Count()) continue;
                        }

                        if (state.Workspace is { } saved && saved.Progress.Parts.Any(p =>
                        {
                            var part = previous.Files.SingleOrDefault(f => f.RelativePath == p.Name);
                            return part == null || !(expanded || publication
                                ? part.RecordedFileIdentity.MatchesArchiveObservation(p.Original, canRebind)
                                : MatchesCompleteReceipt(part, p.Original, canRebind));
                        })) continue;
                        await ExecuteCheckedCleanupAsync(archive, source, previous.SourceDirectory,
                            previous.Files.Select(part => part.RelativePath).ToArray(), verified, state, false,
                            updated => { state = updated; previous = SaveProgress(previous, state); },
                            () =>
                            {
                                RequireCurrent();
                                RequireSnapshot();
                                ArchiveRemovalExecutor.Require(replacement.IsCurrent() &&
                                    archive.FindDirectory(previous.SourceDirectory) == source.Identity &&
                                    (reserveCleanup != null || installerDirectoryInUse?.Invoke(archive.Id, previous.SourceDirectory) != true) &&
                                    (!expanded || importedDecisions?.IsCurrent(archive) == true) &&
                                    (authority == null || authority.IsCurrent(archive)));
                            }, path => TrackDirectory(path),
                            (input, name) => VerifyCleanupDigestsAsync(input,
                                previous.Files.Single(p => p.RelativePath == name), buffer, _ => RequireRequested(), ct))
                            .ConfigureAwait(false);

                        void RecordFailure(int index, GogArchiveCleanupStepState value,
                            GogArchiveCleanupFailure failure = GogArchiveCleanupFailure.None)
                        {
                            state = state with { Steps = [.. state.Steps.Where(step => step.Index != index), new(index, value, failure)] };
                            previous = SaveProgress(previous, state);
                        }
                        if (previous.IsFullyRemoved && usage != null && finishRemoval != null && !finishRemoval(usage))
                            deferred = true;
                        if (TryRemoveCleanedGenerationDirectory(archive, previous, source, canRebind))
                            TrackDirectory(ParentOf(previous.SourceDirectory));

                        bool OriginalMembershipCurrent()
                        {
                            var entry = previous.Files.Single(part => IsInstallerEntry(part.RelativePath));
                            return ReadExplicitInstallerFiles(source, new(previous.SourceDirectory, entry.RelativePath))
                                .ToHashSet(StringComparer.Ordinal).SetEquals(previous.Files.Where((_, index) =>
                                    !state.Steps.Any(step => step.Index == index && step.State == GogArchiveCleanupStepState.Removed))
                                    .Select(part => part.RelativePath));
                        }
                    }
                }
            }
            finally
            {
                ActiveOriginalCleanup.TryRemove(new KeyValuePair<string, OriginalCleanupInterruption>(archive.Id, interruptOriginals));
                ArrayPool<byte>.Shared.Return(buffer);
                RecordChecks();
            }
            if (retry != null && !RetryCompleted(archive, receipts, retry))
                return GogArchiveCleanupRun.Protected;
            return deferred ? GogArchiveCleanupRun.Busy : GogArchiveCleanupRun.Finished;

            bool IsPublicationRetirement(GogArchivePackageReceipt receipt) => receipt.UsesPublicationCleanup ||
                (receipt.Cleanup?.Replacement ?? receipt.RemovalHistory?.Replacement) is { } replacement &&
                publicationGenerations.Contains(replacement);

            void SetScope(params string[] paths)
            {
                if (paths.Length == 0)
                {
                    scope = null;
                    return;
                }
                // Receipt ownership is restricted to assigned ancestors of the source.
                // The initial overview checked every owner. Between cooperative writes,
                // only the two source paths and their possible owner directories matter.
                var included = new HashSet<string>(StringComparer.Ordinal);
                foreach (var path in paths)
                    for (var folder = path; ; folder = ParentOf(folder))
                    {
                        if (observations.ContainsKey(folder)) included.Add(folder);
                        if (folder == ".") break;
                    }
                scope = included;
            }

            IDisposable? ReserveSource(string product, string generation, string? revision, GogArchivePackageReceipt? replacement = null) => reserveCleanup?.Invoke(
                new(DownloadStore.Gog, archive.Id, product, generation, revision),
                handoff?.Jobs ?? [], replacement, null);

            void RecordReplacement(HeldCleanupReplacement replacement)
            {
                if (checks != null && replacement.ContentObservation() is { } content)
                    checkedSets.TryAdd(content.Generation, content);
            }

            void RecordChecks() => RecordArchiveCheckChanges(selection, archive, changedFolders, checkedSets.Values.ToArray());

            void SaveReceipt(GogArchivePackageReceipt receipt)
            {
                var index = Array.FindIndex(receipts, r => r.GenerationId == receipt.GenerationId);
                try
                {
                    var previous = receipts[index];
                    var replacing = previous.Origin == GogArchiveReceiptOrigin.Downloaded &&
                        receipt.Origin == previous.Origin && receipt.Assignment == previous.Assignment &&
                        receipt.PackageRevision == previous.PackageRevision && receipt.PayloadRevision == previous.PayloadRevision &&
                        receipt.SourceDirectory == previous.SourceDirectory && receipt.SourceIdentity == previous.SourceIdentity &&
                        receipt.Files.SequenceEqual(previous.Files) && previous.Pending == null && receipt.Pending == null &&
                        !previous.HasRemoval && !receipt.HasRemoval &&
                        receipt.Cleanup is not { Steps.IsEmpty: false }
                        ? handoff?.StagingReceiptReplacing : null;
                    receipts[index] = WriteCleanupReceipt(archive, overview, observations, receipt, replacing,
                        replacing == null ? null : GogArchiveTarget.Capture(selection), scope);
                    changedFolders.Add(receipt.Assignment.RelativePath);
                    if (CompletedRemoval(receipt) || previous.InstallCleanup != receipt.InstallCleanup ||
                        previous.DownloadCompletion != receipt.DownloadCompletion ||
                        receipt.OriginalPublications().Any(p => p.Originals.Any(link => IsCompletedOriginalRemoval(link.Progress, link))))
                        completedProducts.Add(receipt.Assignment.ProductId);
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
                {
                    throw new CleanupStateException();
                }
            }

            bool ShouldCheck(GogArchiveCleanupProgress state, int index) =>
                state.Steps.FirstOrDefault(step => step.Index == index)?.State switch
                {
                    null or GogArchiveCleanupStepState.Pending => true,
                    GogArchiveCleanupStepState.Removed or GogArchiveCleanupStepState.Uncertain => false,
                    _ => retry != null
                };

            void RequireCurrent()
            {
                RequireRequested();
                archive.VerifyLease();
            }

            void RequireRequested()
            {
                ct.ThrowIfCancellationRequested();
                if (interruptOriginals.Requested || !current())
                    throw new OperationCanceledException();
            }

            void RequireSnapshot()
            {
                if (!MatchesOverview(archive, overview, CancellationToken.None, scope: scope))
                    throw new CleanupStateException();
            }

            GogArchivePackageReceipt SaveProgress(GogArchivePackageReceipt receipt, GogArchiveCleanupProgress state)
            {
                try
                {
                    var updated = receipt with { Cleanup = state };
                    SaveReceipt(updated);
                    return updated;
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
                {
                    throw new CleanupStateException();
                }
            }

            void TrackDirectory(string path, string? updated = null)
            {
                TrackCleanupDirectory(archive, observations, path, updated);
                if (path != "." || observations.ContainsKey(path)) changedFolders.Add(path);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return GogArchiveCleanupRun.Protected;
        }
        catch (GogArchiveVolumeException) { return GogArchiveCleanupRun.VolumeUnavailable; }
        catch (InvalidDataException) { return GogArchiveCleanupRun.Protected; }
        catch (ArchiveRemovalUnsupportedFileSystem) { return GogArchiveCleanupRun.UnsupportedFileSystem; }
        catch (Exception ex) when (IsFileError(ex))
        {
            return GogArchiveCleanupRun.PersistenceFailed;
        }
    }

    private static bool RetryCompleted(Archive archive, IReadOnlyList<GogArchivePackageReceipt> receipts, string retry)
    {
        var package = receipts.FirstOrDefault(receipt => receipt.GenerationId == retry);
        if (package != null)
            return package.IsFullyRemoved && RemovedFilesStillAbsent(archive, package.SourceDirectory,
                package.Files.Select(file => file.RelativePath));
        // A retired generation has no outstanding work, even after its receipt
        // has been compacted. Never infer the removal of a historical original
        // from the disappearance of its separate decision revision.
        if (!Guid.TryParseExact(retry, "N", out var revision)) return IsHex(retry, 64);

        // The retry command can identify a historical original by decision revision,
        // even when that installer never had its own package receipt.
        foreach (var link in receipts.SelectMany(receipt => receipt.OriginalPublications())
            .SelectMany(publication => publication.Originals).Where(link => link.Revision == revision))
        {
            var previous = receipts.FirstOrDefault(receipt => receipt.GenerationId == link.Generation);
            if (link.Generation != null && previous == null) continue;
            if (CompletedOriginalFiles(link, previous, decision: null) is { } files &&
                RemovedFilesStillAbsent(archive, link.Installer.Directory, files))
                return true;
        }
        return false;
    }

    private static bool TryRemoveCleanedGenerationDirectory(Archive archive, GogArchivePackageReceipt receipt,
        LinuxFileSystemHelper.DirectoryHandle source, bool canRebind, LinuxFileSystemHelper.EntryIdentity? reviewedSource = null)
    {
        if (!receipt.IsFullyRemoved || !IsManagedPublishedGeneration(receipt) || !OwnsGenerationDirectory(receipt) ||
            receipt.SourceIdentity is not { } expected || !SameCleanupEntry(reviewedSource ?? expected, source.Identity, canRebind))
            return false;

        var removed = false;
        try
        {
            if (source.EnumerateNames().Any() ||
                Read(archive).Assignments.Any(assignment => ContainsDirectory(receipt.SourceDirectory, assignment.RelativePath) ||
                    assignment.BoundInstallers.Any(reference => ContainsDirectory(receipt.SourceDirectory, reference.Directory))))
                return false;
            var parent = ParentOf(receipt.SourceDirectory);
            using var versions = archive.OpenDirectory(parent);
            archive.VerifyLease();
            if (versions == null || archive.FindDirectory(parent) != versions.Identity)
                return false;
            versions.RemoveEmptyChildDirectory(Path.GetFileName(receipt.SourceDirectory), source.Identity);
            removed = true;
            versions.Flush();
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            // The installer removals have already been recorded. Removing the empty folder is optional.
        }
        return removed;
    }

    private GogArchivePackageReceipt WriteCleanupProgress(Archive archive, GogArchiveOverview overview,
        Dictionary<string, GogArchiveDirectoryObservation> observations, GogArchivePackageReceipt receipt, GogArchiveCleanupProgress state) =>
        WriteCleanupReceipt(archive, overview, observations, receipt with { Cleanup = state });

    private GogArchivePackageReceipt WriteCleanupReceipt(Archive archive, GogArchiveOverview overview,
        Dictionary<string, GogArchiveDirectoryObservation> observations, GogArchivePackageReceipt updated,
        Action<GogStagingReceiptWrite>? replacing = null, GogArchiveTarget? target = null, IReadOnlyCollection<string>? scope = null)
    {
        updated = updated with { SchemaVersion = Math.Max(updated.SchemaVersion, GogArchivePackageReceipt.CurrentSchema) };
        GogArchivePublication.RequirePersistentFileSystem(archive.Directory);
        if (!MatchesOverview(archive, overview, CancellationToken.None, scope: scope))
            throw new CleanupStateException();
        using var folder = archive.OpenDirectory(updated.Assignment.RelativePath) ?? throw new CleanupStateException();
        var expected = folder.ObserveFile(updated.FileName) ?? throw new CleanupStateException();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(updated, JsonOptions);
        if (bytes.Length > MaxReceiptBytes || !ValidateReceipt(updated, archive.Id, updated.Assignment.RelativePath, updated.FileName))
            throw new CleanupStateException();
        Write(archive, updated.FileName, expected.Identity, bytes, () => { }, () =>
        {
            // The staging metadata file legitimately changed this directory stamp.
            TrackCleanupDirectory(archive, observations, updated.Assignment.RelativePath);
            if (!MatchesOverview(archive, overview, CancellationToken.None, scope: scope))
                throw new CleanupStateException();
        }, folder, replacing == null ? null : prepared =>
        {
            if (folder.ObserveFile(updated.FileName) != expected)
                throw new CleanupStateException();
            replacing(new(target!, FromDirectory(updated.Assignment.RelativePath, updated.FileName), folder, expected,
                prepared, bytes));
            if (folder.ObserveFile(updated.FileName) != expected)
                throw new CleanupStateException();
        });
        TrackCleanupDirectory(archive, observations, updated.Assignment.RelativePath, updated.FileName);
        return updated;
    }

    private static void TrackCleanupDirectory(Archive archive, Dictionary<string, GogArchiveDirectoryObservation> observations,
        string path, string? updated = null)
    {
        if (!observations.TryGetValue(path, out var observed))
            return;
        using var folder = archive.OpenDirectory(path) ?? throw new CleanupStateException();
        var stamp = folder.ObserveDirectory();
        if (observed.Stamp?.Identity != stamp.Identity ||
            !folder.EnumerateNames().Where(IsReceiptName).ToHashSet(StringComparer.Ordinal)
                .SetEquals(observed.Metadata.Select(entry => entry.Name)))
            throw new CleanupStateException();
        var files = new List<GogArchiveReceiptObservation>();
        foreach (var entry in observed.Metadata)
        {
            var found = folder.ObserveFile(entry.Name) ?? throw new CleanupStateException();
            if (entry.Name != updated && entry.Stamp != found)
                throw new CleanupStateException();
            files.Add(new(entry.Name, found));
        }
        if (folder.ObserveDirectory() != stamp)
            throw new CleanupStateException();
        observations[path] = new(stamp, files);
    }

    private static LinuxFileSystemHelper.DirectoryHandle? OpenCleanupSource(Archive archive,
        GogArchivePackageReceipt receipt, bool canRebind, LinuxFileSystemHelper.EntryIdentity? reviewedSource = null)
    {
        LinuxFileSystemHelper.DirectoryHandle? source;
        try { source = archive.OpenDirectory(receipt.SourceDirectory); }
        catch (IOException) { archive.VerifyLease(); return null; }
        if (source != null && receipt.SourceIdentity is { } expected &&
            SameCleanupEntry(reviewedSource ?? expected, source.Identity, canRebind))
            return source;
        source?.Dispose();
        return null;
    }

    private static bool SameCleanupEntry(LinuxFileSystemHelper.EntryIdentity expected, LinuxFileSystemHelper.EntryIdentity current,
        bool canRebind) => ArchiveFileEvidence.SameEntry(expected, current, CleanupBinding(canRebind));

    private static ArchiveBinding CleanupBinding(bool canRebind) =>
        canRebind ? ArchiveBinding.ConfirmedFileSystem : ArchiveBinding.Exact;

    // Use the same exact path and inode checks as an explicitly selected
    // removal. The receipt and journal still supply automatic deletion authority.
    private static ArchiveRemovalPlan PublicationRemovalPlan(Archive archive, GogArchivePackageReceipt receipt) =>
        new(new(DownloadStore.Gog, archive.Id, receipt.Assignment.ProductId, receipt.GenerationId, receipt.PackageRevision),
            archive.Root, receipt.SourceDirectory, receipt.Assignment.ProductTitle ?? receipt.Assignment.ProductId,
            receipt.VersionLabel, GogInstallerArchive.GetPlatformName(receipt.Platform), receipt.Language, receipt.PackageRevision,
            ArchiveRemovalBlock.None, ArchiveUse.None, [.. receipt.ActiveParts().Select(part =>
                new ArchiveRemovalFile(part.RelativePath, part.RecordedFileIdentity.Evidence,
                    part.FileIdentity, ArchiveFileState.Present, 0, IsInstallerEntry(part.RelativePath)))], null);

    private static bool MatchesCompleteReceipt(GogArchiveReceiptPart part, LinuxFileSystemHelper.FileStamp current,
        bool canRebind) => part.RecordedFileIdentity.HasMode && SameCleanupStamp(part.FileIdentity, current, canRebind);

    // Both stamps contain a mode. Historical receipt fields use MatchesArchiveObservation
    // before verification captures the complete current stamp for the removal intent.
    internal static bool SameCleanupStamp(LinuxFileSystemHelper.FileStamp expected, LinuxFileSystemHelper.FileStamp current,
        bool canRebind) => new ArchiveFileEvidence(expected, HasMode: true).Matches(current, CleanupBinding(canRebind));

    private sealed class HeldCleanupReplacement(Archive archive, GogArchivePackageReceipt receipt, bool canRebind,
        GogArchiveManualCleanupProof? proof = null, GogArchiveCleanupProgress? imported = null, bool requireDigest = false) : IDisposable
    {
        private LinuxFileSystemHelper.DirectoryHandle? _directory;
        private readonly List<(string Name, LinuxFileSystemHelper.FileStamp Stamp, FileStream Input)> _files = [];
        private bool? _verified;
        private DateTimeOffset _checkedAt;

        internal async Task<bool> VerifyAsync(byte[] buffer, Action current, Action requested,
            Action<GogArchiveManifestCheckpoint, string>? checkpoint, CancellationToken ct, Action<long>? read = null)
        {
            if (_verified.HasValue)
                return _verified.Value && IsCurrent();
            _verified = false;
            if (receipt.HasRemoval && imported == null || (_directory = OpenCleanupSource(archive, receipt, canRebind,
                    proof?.ReplacementDirectory.Identity)) == null)
                return false;
            if (imported != null && !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(
                receipt.SourceIdentity!.Value, _directory.Identity, canRebind))
                return false;
            if (proof != null && (_directory.ObserveDirectory() != proof.ReplacementDirectory ||
                proof.ReplacementFiles.Length != receipt.Files.Length))
                return false;
            try
            {
                for (var index = 0; index < receipt.Files.Length; index++)
                {
                    if (imported?.Steps.Any(step => step.Index == index && step.State == GogArchiveCleanupStepState.Removed) == true)
                        continue;
                    var part = receipt.Files[index];
                    current();
                    if (_directory.ObserveFile(part.RelativePath) is not { } stamp || !Matches(index, part, stamp))
                        return false;
                    var stream = _directory.OpenRegularFile(part.RelativePath, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
                    _files.Add((part.RelativePath, stamp, stream));
                    if (_directory.ObserveOpenedFile(stream) != stamp ||
                        !(receipt.UsesPublicationCleanup && proof == null && !requireDigest && MatchesCompleteReceipt(part, stamp, canRebind)) &&
                        !await VerifyCleanupDigestsAsync(stream, part, buffer, read ?? (_ => requested()), ct).ConfigureAwait(false))
                        return false;
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupFileChecked, FromDirectory(receipt.SourceDirectory, part.RelativePath));
                }
                if (receipt.UsesPublicationCleanup && proof == null)
                {
                    // A process may have stopped after the final receipt rename
                    // and before syncing its parent. Confirm durable publication
                    // under the same lease before the first irreversible removal.
                    using var metadata = archive.OpenDirectory(receipt.Assignment.RelativePath);
                    if (metadata == null) return false;
                    metadata.Flush();
                    current();
                }
                _verified = IsCurrent();
                _checkedAt = receipt.UsesPublicationCleanup && proof == null && !requireDigest ? receipt.VerifiedUtc : DateTimeOffset.UtcNow;
                return _verified.Value;
            }
            catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
            {
                archive.VerifyLease();
                return false;
            }
        }

        private bool Matches(int index, GogArchiveReceiptPart part, LinuxFileSystemHelper.FileStamp stamp)
        {
            if (proof != null)
                return proof.ReplacementFiles[index] == new GogArchiveCleanupFile(receipt.SourceDirectory, part.RelativePath, stamp);
            if (imported == null)
                return MatchesCompleteReceipt(part, stamp, canRebind);
            var pending = imported.Steps.FirstOrDefault(step => step.Index == index)?.ReviewedStamp;
            var mode = receipt.ModeObservation?.Parts.FirstOrDefault(observed => observed.RelativePath == part.RelativePath);
            return part.RecordedFileIdentity.MatchesArchiveObservation(stamp, canRebind) &&
                (mode == null || stamp.Mode == mode.Mode) &&
                (pending == null || new GogArchiveRecordedFileStamp(pending.Value, HasMode: true).MatchesArchiveObservation(stamp, canRebind));
        }

        internal (string Name, LinuxFileSystemHelper.FileStamp Stamp, FileStream Input) GetPart(string name) =>
            _files.Single(file => file.Name == name);

        internal void ReleasePart(string name)
        {
            var part = GetPart(name);
            _files.Remove(part);
            part.Input.Dispose();
        }

        internal bool IsCurrent(LinuxFileSystemHelper.FileStamp? trackedDirectory = null)
        {
            try
            {
                return _directory != null && archive.FindDirectory(receipt.SourceDirectory) == _directory.Identity &&
                    (proof == null || _directory.ObserveDirectory() == (trackedDirectory ?? proof.ReplacementDirectory)) &&
                    _files.All(file => _directory.ObserveOpenedFile(file.Input) == file.Stamp &&
                        _directory.ObserveFile(file.Name) == file.Stamp);
            }
            catch (IOException) { archive.VerifyLease(); return false; }
        }

        internal GogArchiveContentObservation? ContentObservation() =>
            _verified == true && _directory != null ? VerifiedContent(receipt, _directory.Identity,
                _files.ToDictionary(file => file.Name, file => file.Stamp, StringComparer.Ordinal), _checkedAt) : null;

        public void Dispose()
        {
            foreach (var file in _files)
                file.Input.Dispose();
            _directory?.Dispose();
        }
    }
}
