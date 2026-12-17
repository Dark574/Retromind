using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal async Task<GogArchiveCleanupPreview> PreviewReviewedCleanupAsync(DownloadSettings selection, CancellationToken ct,
        GogArchiveOverview? observed = null, bool checkMissingReceipts = true)
    {
        var preview = observed == null ? null : await Task.Run(() => IsCurrentOverview(selection, observed, ct)
            ? BuildCleanupPreview(selection, observed, Stopwatch.StartNew(), ct, ReadImportedCleanupDecisions(selection, observed))
            : null, ct).ConfigureAwait(false);
        preview ??= await PreviewCleanupAsync(selection, ct, checkMissingReceipts).ConfigureAwait(false);
        if (preview.Overview.Manifest.Status != GogArchiveManifestStatus.Ready)
            return preview;
        var manual = await Task.Run(() => FindManualCleanupRows(selection, preview, ct), ct).ConfigureAwait(false);
        return await Task.Run(() => ProposeReviewedReplacementLinks(selection,
            ReadOriginalCleanupStatus(selection, preview with { ManualRows = manual }, ct), ct), ct).ConfigureAwait(false);
    }

    internal async Task<GogArchiveCleanupPreview> RefreshReviewedCleanupAsync(DownloadSettings selection, CancellationToken ct)
    {
        var preview = await PreviewReviewedCleanupAsync(selection, ct).ConfigureAwait(false);
        try
        {
            if (preview.Overview.Manifest.Status == GogArchiveManifestStatus.Ready &&
                await Task.Run(() => RecordInterruptedCleanup(selection, preview.Overview, ct), ct).ConfigureAwait(false))
                preview = await PreviewReviewedCleanupAsync(selection, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return preview with { Originals = [.. preview.Originals,
                new("", "", "Protected", "Cleanup.Run.PersistenceFailed")] };
        }
        if (preview.RemovedOriginals.Count == 0 || !CompletedReviewedBindings(preview.Overview)
            .Any(binding => preview.RemovedOriginals.Contains(binding.Key)))
            return preview;
        // A newly readable historical approval must not be changed by opening the overview.
        if (preview.OriginalSets.Any(set => preview.RemovedOriginals.Contains(set.Key) &&
            set.Decision is { Kind: GogOriginalDecisionKind.Approved, HasRecordedModes: false }))
            return preview;
        return await FinishReviewedBindingsAsync(selection, ct, preview.Overview).ConfigureAwait(false)
            ? await PreviewReviewedCleanupAsync(selection, ct).ConfigureAwait(false)
            : preview;
    }

    private async Task<bool> FinishReviewedBindingsAsync(DownloadSettings selection, CancellationToken ct,
        GogArchiveOverview? observed = null)
    {
        var overview = observed ?? await LoadOverviewAsync(selection, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            try
            {
                using var archive = Open(selection);
                var candidates = CompletedReviewedBindings(overview).Where(binding =>
                    RemovedFilesStillAbsent(archive, binding.Key.Installer.Directory, binding.Files)).ToArray();
                if (candidates.Length == 0) return true;
                var choices = candidates.Select(binding =>
                {
                    var assignment = overview.Manifest.Assignments.First(entry => entry.ProductId == binding.Key.ProductId);
                    return new GogArchiveImportChoice(assignment with { InstallerSets = default }, archive.FindDirectory(assignment.RelativePath),
                        new(binding.Key.Installer, binding.Files, null), binding.Key.ProductId, Remove: true);
                }).ToArray();
                return Change(selection, overview.Manifest, null, null, restore: false, import: choices, ct: ct,
                    isAccountCurrent: () => IsSameArchive(archive, overview.Manifest) &&
                        archive.Directory.ObserveFile(GogArchiveManifest.FileName) == overview.ManifestStamp &&
                        MatchesOriginalReceiptIndex(archive, overview) && candidates.All(binding =>
                        RemovedFilesStillAbsent(archive, binding.Key.Installer.Directory, binding.Files))).Status == GogArchiveManifestWriteStatus.Saved;
            }
            catch (Exception ex) when (IsFileError(ex)) { return false; }
        }, ct).ConfigureAwait(false);
    }

    private static IEnumerable<(GogOriginalKey Key, IReadOnlyList<string> Files)> CompletedReviewedBindings(GogArchiveOverview overview)
    {
        return overview.Receipts.SelectMany(receipt => receipt.OriginalPublications()
            .Where(publication => publication.Completion == GogOriginalCompletion.ReviewedRemoval)
            .SelectMany(publication => publication.Originals)
            .Where(link => link.Generation == null && IsCompletedOriginalRemoval(link.Progress, link) &&
                overview.Manifest.Assignments.Any(assignment => assignment.ProductId == receipt.Assignment.ProductId &&
                    assignment.BoundInstallers.Contains(link.Installer) &&
                    (assignment.HasDirectoryScope || assignment.BoundInstallers.Any(reference =>
                        reference.Directory == receipt.SourceDirectory && receipt.Files.Any(file => file.RelativePath == reference.FileName)))))
            .Select(link => (new GogOriginalKey(receipt.Assignment.ProductId, link.Installer),
                (IReadOnlyList<string>)link.Progress!.Steps.Select(step => step.OriginalFile!).ToArray())))
            .GroupBy(binding => binding.Item1)
            .Select(group => (group.Key, (IReadOnlyList<string>)group.SelectMany(binding => binding.Item2)
                .Distinct(StringComparer.Ordinal).ToArray()));
    }

    private static IReadOnlyList<GogArchiveManualCleanupRow> FindManualCleanupRows(DownloadSettings selection,
        GogArchiveCleanupPreview preview, CancellationToken ct)
    {
        try
        {
            using var archive = Open(selection);
            var overview = preview.Overview;
            if (!MatchesOverview(archive, overview, ct))
                return [];
            var rows = new List<GogArchiveManualCleanupRow>();
            var comparer = new CleanupPathComparer();
            var ignored = overview.Manifest.IgnoredImports.SelectMany(item => item.Files.Select(name => (item.Directory, name)))
                .ToHashSet(comparer);
            var assignments = overview.Manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);

            foreach (var row in preview.Rows.Where(row => row.CanCheck &&
                row.Previous.Origin is GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted &&
                row.Reason is GogArchiveCleanupReason.RetentionDisabled or GogArchiveCleanupReason.NoCurrentConsent))
            {
                var previous = row.Previous;
                var replacement = row.Replacement!;
                var names = previous.Files.Select(part => part.RelativePath).ToArray();
                if (previous.Cleanup?.ReviewedOriginal == true ||
                    previous.Files.Concat(replacement.Files).Any(part => !part.RecordedFileIdentity.HasMode) ||
                    names.Any(name => ignored.Contains((previous.SourceDirectory, name))) ||
                    !IsReady(replacement) || OpenCleanupSource(archive, previous, canRebind: false) is not { } source)
                    continue;
                using (source)
                {
                    var parts = RemainingReviewedParts(source, previous, replacement);
                    if (parts.Count > 0)
                    {
                        rows.Add(new(assignments[previous.Assignment.ProductId],
                            new(previous.SourceDirectory, names.FirstOrDefault(IsInstallerEntry) ?? names[0]),
                            previous.VersionLabel ?? string.Empty, previous, replacement, source.ObserveDirectory(), parts));
                    }
                }
            }

            return MatchesOverview(archive, overview, ct) ? rows : [];

            bool IsReady(GogArchivePackageReceipt receipt)
            {
                using var replacement = OpenCleanupSource(archive, receipt, canRebind: false);
                return replacement != null && MatchFiles(replacement, receipt, canRebind: false);
            }
        }
        catch (Exception ex) when (IsFileError(ex)) { return []; }
    }

    private static IReadOnlyList<GogArchiveCleanupFile> RemainingReviewedParts(LinuxFileSystemHelper.DirectoryHandle source,
        GogArchivePackageReceipt previous, GogArchivePackageReceipt replacement)
    {
        if (previous.Cleanup is { } recorded && recorded.Replacement != replacement.GenerationId)
            return [];
        try
        {
            var files = new List<GogArchiveCleanupFile>();
            for (var index = 0; index < previous.Files.Length; index++)
            {
                var part = previous.Files[index];
                var actual = source.ObserveFile(part.RelativePath);
                var step = previous.Cleanup?.Steps.FirstOrDefault(item => item.Index == index)?.State;
                if (step == GogArchiveCleanupStepState.Removed && actual == null)
                    continue;
                if (step is GogArchiveCleanupStepState.Shared or GogArchiveCleanupStepState.Uncertain or GogArchiveCleanupStepState.Removed ||
                    actual != part.FileIdentity)
                    return [];
                files.Add(new(previous.SourceDirectory, part.RelativePath, part.FileIdentity));
            }
            return files;
        }
        catch (IOException) { return []; }
    }

    private static bool HasRelevantCleanupIssue(GogArchiveOverview overview, string source, string replacement) =>
        overview.Issues.Any(issue =>
        {
            var path = issue.Problem == GogArchiveReceiptProblem.MissingDirectory ? issue.RelativePath :
                Path.GetDirectoryName(issue.RelativePath) is { Length: > 0 } parent ? parent : ".";
            return Overlaps(path, source) || Overlaps(path, replacement);
        });

    private static bool Overlaps(string left, string right) => ContainsDirectory(left, right) || ContainsDirectory(right, left);

    private static bool IsInstallerEntry(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".exe" or ".sh" or ".run";

    private static IReadOnlyList<string> ReadExplicitInstallerFiles(LinuxFileSystemHelper.DirectoryHandle source,
        GogArchiveInstallerReference reference)
    {
        var names = source.EnumerateNames().ToArray();
        if (!names.Contains(reference.FileName, StringComparer.Ordinal))
            return [];
        if (!GogArchiveInstallerParts.IsWindowsEntry(reference.FileName))
            return [reference.FileName];
        var entries = names.Where(GogArchiveInstallerParts.IsWindowsEntry)
            .ToLookup(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase);
        var stem = Path.GetFileNameWithoutExtension(reference.FileName);
        var files = new List<string>();
        foreach (var part in names.Where(name => Path.GetExtension(name).Equals(".bin", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal))
        {
            var exact = Path.GetFileNameWithoutExtension(part);
            var numbered = GogArchiveImportNames.PartStem(part);
            if (!StringComparer.OrdinalIgnoreCase.Equals(stem, exact) && !StringComparer.OrdinalIgnoreCase.Equals(stem, numbered))
                continue;
            var owners = entries[exact].Any() ? entries[exact] : entries[numbered];
            if (owners.Take(2).ToArray() is not [var owner] || owner != reference.FileName || !IsReceiptPart(part))
                return [];
            files.Add(part);
        }
        files.Add(reference.FileName);
        return files;
    }

    internal async Task<GogArchiveManualCleanupResult> RemoveReviewedInstallerAsync(DownloadSettings selection,
        GogArchiveCleanupPreview preview, GogArchiveManualCleanupRow candidate, Func<bool> current, CancellationToken ct,
        IProgress<long>? progress = null)
    {
        if (!preview.ManualRows.Contains(candidate))
            return new(GogArchiveCleanupRun.Protected, []);
        if (candidate.Previous != null && candidate.OriginalRevision == null)
            return await RemoveReviewedFilesAsync(selection, preview, candidate, current, ct, progress: progress).ConfigureAwait(false);

        var status = await RunReviewedOriginalCleanupAsync(selection, candidate, current, ct).ConfigureAwait(false);
        var removed = status == GogArchiveCleanupRun.Finished
            ? candidate.Files.Select(file => FromDirectory(file.Directory, file.Name)).ToArray() : [];
        if (status == GogArchiveCleanupRun.Finished && candidate.Previous == null &&
            !await FinishReviewedBindingsAsync(selection, ct).ConfigureAwait(false))
            status = GogArchiveCleanupRun.PersistenceFailed;
        return new(status, removed);
    }

    internal Task<GogArchiveManualCleanupResult> RemoveCheckedGenerationAsync(DownloadSettings selection,
        GogArchiveCleanupPreview preview, GogArchiveManualCleanupProof proof, Func<bool> current, CancellationToken ct,
        IProgress<long>? progress = null)
    {
        if (!ReferenceEquals(preview, proof.Preview))
            return Task.FromResult(new GogArchiveManualCleanupResult(GogArchiveCleanupRun.Protected, []));
        return RemoveReviewedFilesAsync(selection, preview, proof.Candidate, current, ct, proof, progress);
    }

    private Task<GogArchiveManualCleanupResult> RemoveReviewedFilesAsync(DownloadSettings selection,
        GogArchiveCleanupPreview preview, GogArchiveManualCleanupRow candidate, Func<bool> current, CancellationToken ct,
        GogArchiveManualCleanupProof? proof = null, IProgress<long>? progress = null) =>
        Task.Run(async () =>
        {
            var removed = new List<string>();
            var bytes = 0L;
            var lastProgress = Stopwatch.GetTimestamp();
            GogArchiveManualCleanupResult Result(GogArchiveCleanupRun status) => new(status, removed, bytes, ct.IsCancellationRequested);
            if (candidate.Previous is not { } previous || !current() || ct.IsCancellationRequested)
                return Result(GogArchiveCleanupRun.Protected);

            var reviewedPair = proof is { LegacyConfirmation: false };
            var reviewedOriginal = reviewedPair && previous.Origin == GogArchiveReceiptOrigin.Adopted;
            OriginalCleanupInterruption? interrupt = null;
            string? interruptedArchive = null;
            var files = new List<(GogArchiveCleanupFile Part, FileStream Input)>();
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                using var archive = Open(selection);
                if (proof != null && (!IsSameArchive(archive, preview.Overview.Manifest) ||
                    !proof.MatchesMount(archive.Directory)))
                    return Result(GogArchiveCleanupRun.VolumeUnavailable);
                using var lease = archive.TryExistingLease(exclusive: true, out var exists);
                if (lease == null)
                    return Result(exists ? GogArchiveCleanupRun.Busy : GogArchiveCleanupRun.Protected);
                var directories = new Dictionary<string, GogArchiveDirectoryObservation>(preview.Overview.Directories, StringComparer.Ordinal);
                var overview = preview.Overview with { Directories = directories };
                var folder = candidate.Installer.Directory;
                if (installerDirectoryInUse?.Invoke(archive.Id, folder) == true)
                    return Result(GogArchiveCleanupRun.Protected);
                using var source = archive.OpenDirectory(folder);
                if (source == null || source.ObserveDirectory() != candidate.Source ||
                    selection.CleanupConsentFor(archive.Id) != preview.Consent || !MatchesOverview(archive, overview, ct) ||
                    candidate.Files.Any(part => source.ObserveFile(part.Name) != part.Stamp))
                    return Result(GogArchiveCleanupRun.Protected);
                LinuxFileSystemHelper.FileStamp? decisions = null, authority = null;
                if (reviewedOriginal)
                {
                    if (!CanReviewAdoptedPair(overview, previous, candidate.Replacement, candidate.Assignment, candidate.Installer) ||
                        !MatchesAdoptedParts(source, candidate.Installer, candidate.Files))
                        return Result(GogArchiveCleanupRun.Protected);
                    interrupt = new OriginalCleanupInterruption();
                    interruptedArchive = archive.Id;
                    ActiveOriginalCleanup[archive.Id] = interrupt;
                    var decision = ReadDecisions(archive, out decisions, out authority)
                        .GetValueOrDefault(new(candidate.Assignment.ProductId, candidate.Installer));
                    if (IsReviewProtectedByDecision(decision) || !SameDecision(decision, proof!.OriginalDecision) ||
                        decisions != proof.DecisionsStamp || authority != proof.AuthorityStamp)
                        return Result(GogArchiveCleanupRun.Protected);
                }
                using var replacement = new HeldCleanupReplacement(archive, candidate.Replacement, canRebind: false, proof);
                if (!await replacement.VerifyAsync(buffer, RequireCurrent, RequireRequested, checkpoint, ct, ReportBytes).ConfigureAwait(false))
                    return Result(GogArchiveCleanupRun.Protected);

                foreach (var part in candidate.Files)
                {
                    RequireCurrent();
                    if (source.ObserveFile(part.Name) != part.Stamp)
                        return Result(GogArchiveCleanupRun.Protected);
                    var input = source.OpenRegularFile(part.Name, FileMode.Open, FileAccess.Read, part.Stamp.Identity, out _);
                    files.Add((part, input));
                    if (source.ObserveOpenedFile(input) != part.Stamp ||
                        !await VerifyCleanupDigestsAsync(input, previous.Files.Single(file => file.RelativePath == part.Name),
                            buffer, ReportBytes, ct).ConfigureAwait(false))
                        return Result(GogArchiveCleanupRun.Protected);
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupFileChecked, FromDirectory(folder, part.Name));
                }

                progress?.Report(bytes);
                RequireCurrent();
                var remaining = files.Select(file => file.Part.Name).ToHashSet(StringComparer.Ordinal);
                if (source.ObserveDirectory() != candidate.Source || !files.All(MatchesSource) || !ScopeIsCurrent())
                    return Result(GogArchiveCleanupRun.Protected);
                if (proof is { RecordReplacementLink: true })
                {
                    if (!CanDocumentReviewedReplacement(overview, previous, candidate.Replacement))
                        return Result(GogArchiveCleanupRun.Protected);
                    // This receipt update follows full verification of both sets. The
                    // existing journal still has to record a durable intent before deletion.
                    WriteCleanupReceipt(archive, overview, directories, candidate.Replacement);
                }
                // Manual progress uses its own consent value. It never authorizes queue-driven removal.
                var operation = Guid.NewGuid();
                var state = new GogArchiveCleanupProgress(operation,
                    candidate.Replacement.GenerationId, operation, !reviewedOriginal && previous.Origin == GogArchiveReceiptOrigin.Adopted,
                    reviewedOriginal && previous.Cleanup?.ReviewedOriginal != true ? [] : previous.Cleanup?.Steps ?? [],
                    ReviewedOriginal: reviewedOriginal);
                var pending = reviewedPair ? state.Steps.FirstOrDefault(step => step.State == GogArchiveCleanupStepState.Pending) : null;
                foreach (var file in files.OrderBy(item => pending == null || item.Part.Name != previous.Files[pending.Index].RelativePath)
                    .ThenBy(item => item.Part.Name == candidate.Installer.FileName))
                {
                    RequireCurrent();
                    var label = FromDirectory(folder, file.Part.Name);
                    var failure = GogArchiveCleanupFailure.None;
                    var outcome = RemoveCheckedCleanupFile(archive, source, folder, file.Part.Name, file.Input, file.Part.Stamp,
                        () => SaveStep(file.Part, GogArchiveCleanupStepState.Pending), () =>
                        {
                            RequireCurrent();
                            if (!ScopeIsCurrent())
                                throw new CleanupStateException();
                            return MatchesSource(file) &&
                                (proof == null || files.Where(part => remaining.Contains(part.Part.Name)).All(MatchesSource))
                                ? null : GogArchiveCleanupStepState.Uncertain;
                        }, reason => { failure = reason; return GogArchiveCleanupStepState.Failed; },
                        () => TrackCleanupDirectory(archive, directories, folder));
                    SaveStep(file.Part, outcome, failure);
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupResultSaved, label);
                    if (outcome != GogArchiveCleanupStepState.Removed)
                        return Result(GogArchiveCleanupRun.Protected);
                    remaining.Remove(file.Part.Name);
                    removed.Add(label);
                }
                if (!reviewedOriginal)
                    TryRemoveCleanedGenerationDirectory(archive, previous, source, canRebind: false,
                        reviewedSource: proof?.Candidate.Source.Identity);
                if (checks != null)
                {
                    var observed = replacement.ContentObservation();
                    RecordArchiveCheckChanges(selection, archive,
                        [previous.Assignment.RelativePath, folder, candidate.Replacement.SourceDirectory],
                        observed == null ? [] : [observed]);
                }
                return Result(GogArchiveCleanupRun.Finished);

                bool MatchesSource((GogArchiveCleanupFile Part, FileStream Input) file) =>
                    source.ObserveOpenedFile(file.Input) == file.Part.Stamp && source.ObserveFile(file.Part.Name) == file.Part.Stamp;
                bool ScopeIsCurrent() => MatchesOverview(archive, overview, ct) &&
                    replacement.IsCurrent(directories.GetValueOrDefault(candidate.Replacement.SourceDirectory)?.Stamp) &&
                    archive.FindDirectory(folder) == source.Identity &&
                    (!reviewedOriginal || SameDecisionFiles(archive, decisions, authority) &&
                        MatchesAdoptedParts(source, candidate.Installer, candidate.Files.Where(part => remaining.Contains(part.Name))));
                void ReportBytes(long count)
                {
                    bytes = StoreDiskSpaceHelper.SaturatingAdd(bytes, count);
                    RequireRequested();
                    if (progress != null && Stopwatch.GetElapsedTime(lastProgress).TotalMilliseconds >= 125)
                    {
                        progress.Report(bytes);
                        lastProgress = Stopwatch.GetTimestamp();
                    }
                }
                void SaveStep(GogArchiveCleanupFile part, GogArchiveCleanupStepState step,
                    GogArchiveCleanupFailure failure = GogArchiveCleanupFailure.None)
                {
                    var index = previous.Files.IndexOf(previous.Files.Single(file => file.RelativePath == part.Name));
                    var reviewed = reviewedPair && step == GogArchiveCleanupStepState.Pending ? part.Stamp : (LinuxFileSystemHelper.FileStamp?)null;
                    state = state with { Steps = [.. state.Steps.Where(item => item.Index != index), new(index, step, failure, ReviewedStamp: reviewed)] };
                    previous = WriteCleanupProgress(archive, overview, directories, previous, state);
                }

                void RequireCurrent() { RequireRequested(); archive.VerifyLease(); }
                void RequireRequested()
                {
                    ct.ThrowIfCancellationRequested();
                    if (!current() || interrupt?.Requested == true)
                        throw new OperationCanceledException();
                }
            }
            catch (OperationCanceledException) { return Result(GogArchiveCleanupRun.Protected); }
            catch (GogArchiveVolumeException) { return Result(GogArchiveCleanupRun.VolumeUnavailable); }
            catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException)
            { return Result(GogArchiveCleanupRun.PersistenceFailed); }
            finally
            {
                if (interrupt != null && interruptedArchive != null)
                    ActiveOriginalCleanup.TryRemove(new KeyValuePair<string, OriginalCleanupInterruption>(interruptedArchive, interrupt));
                foreach (var file in files)
                    file.Input.Dispose();
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }, ct);
}
