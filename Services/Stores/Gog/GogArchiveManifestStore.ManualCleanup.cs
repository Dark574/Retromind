using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal async Task<GogArchiveCleanupPreview> PreviewReviewedCleanupAsync(DownloadSettings selection, CancellationToken ct)
    {
        var preview = await PreviewCleanupAsync(selection, ct).ConfigureAwait(false);
        if (preview.Overview.Manifest.Status != GogArchiveManifestStatus.Ready)
            return preview;
        var manual = await Task.Run(() => FindManualCleanupRows(selection, preview, ct), ct).ConfigureAwait(false);
        return await Task.Run(() => ReadOriginalCleanupStatus(selection, preview with { ManualRows = manual }, ct)).ConfigureAwait(false);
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
            var documented = overview.Receipts.SelectMany(receipt => receipt.Files.Select(file => (receipt.SourceDirectory, file.RelativePath)))
                .ToHashSet(comparer);
            var assignments = overview.Manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
            var bound = assignments.Values.SelectMany(entry => entry.BoundInstallers)
                .Select(reference => (reference.Directory, reference.FileName)).ToHashSet(comparer);
            var replaced = overview.Receipts.SelectMany(receipt => receipt.Replaces)
                .Select(link => link.GenerationId).ToHashSet(StringComparer.Ordinal);
            var offers = overview.Receipts.Where(receipt =>
                receipt is { Evidence: GogArchiveReceiptEvidence.Provider, Management: GogArchiveManagement.Confirmed,
                    Origin: GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted, GroupId.Length: > 0 } &&
                receipt.Cleanup?.HasRemoval != true && !replaced.Contains(receipt.GenerationId))
                .ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);

            foreach (var row in preview.Rows.Where(row => row.CanCheck &&
                row.Previous.Origin is GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted &&
                row.Reason is GogArchiveCleanupReason.RetentionDisabled or GogArchiveCleanupReason.NoCurrentConsent))
            {
                var previous = row.Previous;
                var replacement = row.Replacement!;
                var names = previous.Files.Select(part => part.RelativePath).ToArray();
                if (names.Any(name => ignored.Contains((previous.SourceDirectory, name))) ||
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

            foreach (var (productId, assignment) in assignments)
            {
                ct.ThrowIfCancellationRequested();
                if (assignment.ProductTitle is not { Length: > 0 } title || !offers.Contains(productId))
                    continue;
                var canonical = GogArchiveImportNames.Title(title);
                foreach (var reference in assignment.BoundInstallers)
                {
                    ct.ThrowIfCancellationRequested();
                    var primary = reference.FileName;
                    var folder = reference.Directory;
                    if (!IsInstallerEntry(primary) || documented.Contains((folder, primary)) || ignored.Contains((folder, primary)))
                        continue;
                    var original = GogArchiveImportNames.ReadInstallerTitles(primary, title);
                    if (original is not { CanSupportAssignment: true, HasVersion: true })
                        continue;
                    var platform = Path.GetExtension(primary).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                        ? GogInstallPlatform.Windows : GogInstallPlatform.Linux;
                    var replacement = offers[productId].Where(receipt => receipt.Platform == platform)
                        .Select(receipt => (Receipt: receipt, Version: MatchReviewedInstaller(original, receipt, canonical)))
                        .Where(candidate => candidate.Version != null &&
                            !HasRelevantCleanupIssue(overview, folder, candidate.Receipt.Assignment.RelativePath) &&
                            IsReady(candidate.Receipt))
                        .Take(2).ToArray();
                    if (replacement is not [var available])
                        continue;

                    try
                    {
                        using var source = archive.OpenDirectory(folder);
                        if (source == null)
                            continue;
                        var stamp = source.ObserveDirectory();
                        var files = ReadExplicitInstallerFiles(source, reference);
                        if (files.Count == 0 || !IncludesInstaller(overview.Manifest.Assignments, assignment, folder, files) ||
                            files.Any(name => documented.Contains((folder, name)) || ignored.Contains((folder, name)) ||
                                name != primary && bound.Contains((folder, name))))
                            continue;
                        var observed = files.Select(name => (name, stamp: source.ObserveFile(name))).ToArray();
                        if (observed.Any(part => part.stamp is not { Size: > 0 }) || source.ObserveDirectory() != stamp)
                            continue;
                        rows.Add(new(assignment, reference, available.Version!, null, available.Receipt, stamp,
                            observed.Select(part => new GogArchiveCleanupFile(folder, part.name, part.stamp!.Value)).ToArray()));
                    }
                    catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException) { }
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

    private static string? MatchReviewedInstaller(GogArchiveImportNames.InstallerTitles original,
        GogArchivePackageReceipt receipt, string title)
    {
        if (receipt.Files.Where(part => IsInstallerEntry(part.RelativePath)).Take(2).ToArray() is not [var file] ||
            GogArchiveImportNames.ReadInstallerTitles(file.RelativePath) is not { CanSupportAssignment: true, HasVersion: true } replacement)
            return null;
        if (original.Stems.Contains(title, StringComparer.Ordinal) && replacement.Stems.Contains(title, StringComparer.Ordinal))
            return original.DisplayVersion ?? string.Empty;

        // The recorded provider version distinguishes a release stage from a word in the game's title.
        // Require the same qualified title on both sides and corroborate the replacement's exact version.
        if (receipt.VersionLabel?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is not
                [var stage, var label] ||
            stage.ToLowerInvariant() is not ("alpha" or "beta") ||
            !Version.TryParse(label, out var current) ||
            !Version.TryParse(replacement.DisplayVersion, out var offered) || offered != current ||
            !Version.TryParse(original.DisplayVersion, out var previous) || previous >= current)
            return null;
        var qualifiedTitle = title + " " + stage.ToLowerInvariant();
        return original.Stems.Contains(qualifiedTitle, StringComparer.Ordinal) &&
            replacement.Stems.Contains(qualifiedTitle, StringComparer.Ordinal)
            ? stage + " " + original.DisplayVersion : null;
    }

    private static IReadOnlyList<string> ReadExplicitInstallerFiles(LinuxFileSystemHelper.DirectoryHandle source,
        GogArchiveInstallerReference reference)
    {
        var names = source.EnumerateNames().ToArray();
        if (!names.Contains(reference.FileName, StringComparer.Ordinal))
            return [];
        var entries = names.Where(IsInstallerEntry).ToLookup(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase);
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
        GogArchiveCleanupPreview preview, GogArchiveManualCleanupRow candidate, Func<bool> current, CancellationToken ct)
    {
        if (candidate.OriginalRevision != null)
        {
            if (!preview.ManualRows.Contains(candidate))
                return new(GogArchiveCleanupRun.Protected, []);
            var status = await RunReviewedOriginalCleanupAsync(selection, candidate, current, ct).ConfigureAwait(false);
            return new(status, status == GogArchiveCleanupRun.Finished
                ? candidate.Files.Select(file => FromDirectory(file.Directory, file.Name)).ToArray() : []);
        }
        var result = await RemoveReviewedFilesAsync(selection, preview, candidate, current, ct).ConfigureAwait(false);
        if (result.Status != GogArchiveCleanupRun.Finished || candidate.Previous != null)
            return result;

        var manifest = preview.Overview.Manifest;
        var assignment = candidate.Assignment;
        var directory = preview.Overview.Directories.GetValueOrDefault(assignment.RelativePath)?.Stamp?.Identity;
        var removed = new GogArchiveLocalInstallerSet(candidate.Installer, candidate.Files.Select(file => file.Name).ToArray(), null);
        var choice = new GogArchiveImportChoice(assignment with { InstallerSets = default }, directory,
            removed, assignment.ProductId, Remove: true);
        var written = await AddImportAssignmentsAsync(selection, manifest, [choice], OldFilesStillAbsent, CancellationToken.None)
            .ConfigureAwait(false);
        return written.Status == GogArchiveManifestWriteStatus.Saved
            ? result : result with { Status = GogArchiveCleanupRun.PersistenceFailed };

        bool OldFilesStillAbsent()
        {
            if (!current())
                return false;
            using var archive = Open(selection);
            if (!IsSameArchive(archive, manifest))
                return false;
            using var source = archive.OpenDirectory(candidate.Installer.Directory);
            return source?.Identity == candidate.Source.Identity && candidate.Files.All(file => source.ObserveFile(file.Name) == null);
        }
    }

    private Task<GogArchiveManualCleanupResult> RemoveReviewedFilesAsync(DownloadSettings selection,
        GogArchiveCleanupPreview preview, GogArchiveManualCleanupRow candidate, Func<bool> current, CancellationToken ct) =>
        Task.Run(async () =>
        {
            var removed = new List<string>();
            GogArchiveManualCleanupResult Result(GogArchiveCleanupRun status) => new(status, removed);
            if (!preview.ManualRows.Contains(candidate) || !current() || ct.IsCancellationRequested)
                return Result(GogArchiveCleanupRun.Protected);

            var files = new List<(GogArchiveCleanupFile Part, FileStream Input)>();
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                using var archive = Open(selection);
                using var lease = archive.TryExistingLease(exclusive: true, out var exists);
                if (lease == null)
                    return Result(exists ? GogArchiveCleanupRun.Busy : GogArchiveCleanupRun.Protected);
                var directories = new Dictionary<string, GogArchiveDirectoryObservation>(preview.Overview.Directories, StringComparer.Ordinal);
                var overview = preview.Overview with { Directories = directories };
                var folder = candidate.Installer.Directory;
                using var source = archive.OpenDirectory(folder);
                if (source == null || source.ObserveDirectory() != candidate.Source || !MatchesOverview(archive, overview, ct))
                    return Result(GogArchiveCleanupRun.Protected);
                using var replacement = new HeldCleanupReplacement(archive, candidate.Replacement, canRebind: false);
                if (!await replacement.VerifyAsync(buffer, RequireCurrent, RequireRequested, checkpoint, ct).ConfigureAwait(false))
                    return Result(GogArchiveCleanupRun.Protected);

                foreach (var part in candidate.Files)
                {
                    RequireCurrent();
                    if (source.ObserveFile(part.Name) != part.Stamp)
                        return Result(GogArchiveCleanupRun.Protected);
                    var input = source.OpenRegularFile(part.Name, FileMode.Open, FileAccess.Read, part.Stamp.Identity, out _);
                    files.Add((part, input));
                    if (candidate.Previous is { } receipt &&
                        !await VerifyCleanupDigestsAsync(input, receipt.Files.Single(file => file.RelativePath == part.Name),
                            buffer, _ => RequireRequested(), ct).ConfigureAwait(false))
                        return Result(GogArchiveCleanupRun.Protected);
                }

                if (source.ObserveDirectory() != candidate.Source || !files.All(MatchesSource))
                    return Result(GogArchiveCleanupRun.Protected);
                var previous = candidate.Previous;
                // Manual progress uses its own consent value. It never authorizes queue-driven removal.
                var operation = Guid.NewGuid();
                var state = previous == null ? null : new GogArchiveCleanupProgress(operation,
                    candidate.Replacement.GenerationId, operation, previous.Origin == GogArchiveReceiptOrigin.Adopted,
                    previous.Cleanup is { } recorded ? [.. recorded.Steps.Where(step => step.State != GogArchiveCleanupStepState.Pending)] : []);
                foreach (var file in files.OrderBy(item => item.Part.Name == candidate.Installer.FileName))
                {
                    RequireCurrent();
                    SaveStep(file.Part.Name, GogArchiveCleanupStepState.Pending);
                    if (!MatchesOverview(archive, overview, ct) || !replacement.IsCurrent() ||
                        archive.FindDirectory(folder) != source.Identity || !MatchesSource(file))
                        return Result(GogArchiveCleanupRun.Protected);
                    var label = FromDirectory(folder, file.Part.Name);
                    if (source.RemoveVerifiedFile(file.Part.Name, file.Part.Stamp) != LinuxFileSystemHelper.VerifiedFileRemoval.Removed)
                        return Result(GogArchiveCleanupRun.Protected);
                    if (!source.WasUnlinked(file.Input, file.Part.Stamp.Identity))
                        return Result(GogArchiveCleanupRun.PersistenceFailed);
                    source.Flush();
                    archive.VerifyLease();
                    removed.Add(label);
                    TrackCleanupDirectory(archive, directories, folder);
                    SaveStep(file.Part.Name, GogArchiveCleanupStepState.Removed);
                }
                if (previous != null)
                    TryRemoveCleanedGenerationDirectory(archive, previous, source, canRebind: false);
                return Result(GogArchiveCleanupRun.Finished);

                bool MatchesSource((GogArchiveCleanupFile Part, FileStream Input) file) =>
                    source.ObserveOpenedFile(file.Input) == file.Part.Stamp && source.ObserveFile(file.Part.Name) == file.Part.Stamp;
                void SaveStep(string name, GogArchiveCleanupStepState step)
                {
                    if (previous == null || state == null)
                        return;
                    var index = previous.Files.IndexOf(previous.Files.Single(part => part.RelativePath == name));
                    state = state with { Steps = [.. state.Steps.Where(item => item.Index != index), new(index, step)] };
                    previous = WriteCleanupProgress(archive, overview, directories, previous, state);
                }

                void RequireCurrent() { RequireRequested(); archive.VerifyLease(); }
                void RequireRequested()
                {
                    ct.ThrowIfCancellationRequested();
                    if (!current())
                        throw new OperationCanceledException();
                }
            }
            catch (OperationCanceledException) { return Result(GogArchiveCleanupRun.Protected); }
            catch (GogArchiveVolumeException) { return Result(GogArchiveCleanupRun.VolumeUnavailable); }
            catch (Exception ex) when (IsFileError(ex)) { return Result(GogArchiveCleanupRun.PersistenceFailed); }
            finally
            {
                foreach (var file in files)
                    file.Input.Dispose();
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }, ct);
}
