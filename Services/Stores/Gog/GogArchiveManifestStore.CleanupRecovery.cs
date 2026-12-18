using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private bool RecordInterruptedCleanup(DownloadSettings selection, GogArchiveOverview observed, CancellationToken ct)
    {
        if (!observed.Receipts.Any(HasPendingCleanup))
            return false;
        using var archive = Open(selection);
        using var lease = archive.TryExistingLease(exclusive: true, out _);
        if (lease == null || !MatchesOverview(archive, observed, ct))
            return false;
        var directories = new Dictionary<string, GogArchiveDirectoryObservation>(observed.Directories, StringComparer.Ordinal);
        var overview = observed with { Directories = directories };
        var canRebind = selection.GogCleanupFileSystem != null &&
            selection.GogCleanupFileSystem == archive.Directory.ReadExtFileSystemBinding();
        var affected = new HashSet<string>(StringComparer.Ordinal);
        var changed = RecordInterruptedCleanup(archive, overview.Receipts.ToArray(), canRebind, receipt =>
        {
            WriteCleanupReceipt(archive, overview, directories, receipt);
            affected.Add(receipt.Assignment.RelativePath);
            affected.Add(receipt.SourceDirectory);
            foreach (var original in receipt.OriginalPublications().SelectMany(publication => publication.Originals))
                affected.Add(original.Installer.Directory);
        }, ct);
        if (changed)
            RecordArchiveCheckChanges(selection, archive, affected);
        return changed;
    }

    private static bool HasPendingCleanup(GogArchivePackageReceipt receipt) =>
        HasPending(receipt.Cleanup) || receipt.OriginalPublications().Any(publication =>
            publication.Originals.Any(link => HasPending(link.Progress)));

    private static bool HasPending(GogArchiveCleanupProgress? progress) =>
        progress?.Steps.Any(step => step.State == GogArchiveCleanupStepState.Pending) == true;

    private static bool RecordInterruptedCleanup(Archive archive, GogArchivePackageReceipt[] receipts, bool canRebind,
        Action<GogArchivePackageReceipt> save, CancellationToken ct)
    {
        if (!receipts.Any(HasPendingCleanup))
            return false;
        Dictionary<GogOriginalKey, GogOriginalDecision>? decisions = null;
        var decisionsRead = false;
        var changed = false;
        foreach (var receipt in receipts.Where(HasPendingCleanup))
        {
            ct.ThrowIfCancellationRequested();
            var updated = receipt;
            if (receipt.Cleanup is { } recorded && HasPending(recorded))
            {
                var inspected = Inspect(recorded, receipt.SourceDirectory,
                    step => (receipt.Files[step.Index].RelativePath, receipt.Files[step.Index].RecordedFileIdentity.HasMode
                        ? receipt.Files[step.Index].FileIdentity : null),
                    receipt.SourceIdentity);
                if (inspected != recorded)
                    updated = updated with { Cleanup = inspected };
            }
            foreach (var publication in receipt.OriginalPublications())
            {
                var originals = publication.Originals.ToBuilder();
                for (var index = 0; index < originals.Count; index++)
                {
                    var link = originals[index];
                    if (link.Generation != null || link.Progress is not { } progress || !HasPending(progress))
                        continue;
                    if (link.Reviewed == null && !decisionsRead)
                    {
                        decisionsRead = true;
                        try { decisions = ReadDecisions(archive, out _); }
                        catch (Exception ex) when (ex is InvalidDataException || IsFileError(ex) && ex is not GogArchiveVolumeException) { }
                    }
                    var decision = decisions?.GetValueOrDefault(new(receipt.Assignment.ProductId, link.Installer));
                    var parts = link.Reviewed?.Parts ?? (decision?.Revision == link.Revision && decision.HasRecordedModes
                        ? decision.Parts : []);
                    var inspected = Inspect(progress, link.Installer.Directory, step => (step.OriginalFile!,
                        parts.FirstOrDefault(part => part.Name == step.OriginalFile)?.Stamp));
                    if (inspected != progress)
                        originals[index] = link with { Progress = inspected };
                }
                if (!originals.SequenceEqual(publication.Originals))
                    updated = updated.WithOriginalPublication(publication with { Originals = originals.ToImmutable() });
            }
            if (receipt != updated)
            {
                save(updated);
                changed = true;
            }
        }
        return changed;

        GogArchiveCleanupProgress Inspect(GogArchiveCleanupProgress progress, string path,
            Func<GogArchiveCleanupStep, (string Name, LinuxFileSystemHelper.FileStamp? Stamp)> expected,
            LinuxFileSystemHelper.EntryIdentity? directory = null)
        {
            using var source = archive.OpenDirectory(path);
            var steps = progress.Steps.ToBuilder();
            for (var index = 0; index < steps.Count; index++)
            {
                var step = steps[index];
                if (step.State != GogArchiveCleanupStepState.Pending) continue;
                var part = expected(step);
                var mayRebind = canRebind && step.ReviewedStamp == null;
                LinuxFileSystemHelper.FileStamp? actual;
                try { actual = source?.ObserveFile(part.Name); }
                catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
                {
                    archive.VerifyLease();
                    actual = null;
                }
                if (actual == null || directory is { } expectedDirectory &&
                    (progress.ImportedConsent != null
                        ? !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(expectedDirectory, source!.Identity, canRebind)
                        : !DirectoryMatches(expectedDirectory, source!, step, mayRebind)) ||
                    (step.ReviewedStamp ?? part.Stamp) is not { } stamp ||
                    (progress.ImportedConsent != null
                        ? !new GogArchiveRecordedFileStamp(stamp, HasMode: true).MatchesArchiveObservation(actual.Value, canRebind)
                        : !SameCleanupStamp(stamp, actual.Value, mayRebind)))
                    steps[index] = step with { State = GogArchiveCleanupStepState.Uncertain, ReviewedStamp = null };
            }
            return steps.SequenceEqual(progress.Steps) ? progress : progress with { Steps = steps.ToImmutable() };
        }

        bool DirectoryMatches(LinuxFileSystemHelper.EntryIdentity historical, LinuxFileSystemHelper.DirectoryHandle source,
            GogArchiveCleanupStep step, bool mayRebind) =>
            SameCleanupEntry(historical, source.Identity, mayRebind) ||
            // The journal can carry a newer mount than the receipt. Recovery still compares the
            // exact Pending file stamp below and a fresh manual check is required to resume.
            step.ReviewedStamp is { } reviewed && reviewed.Identity.MountId == source.Identity.MountId &&
            archive.Directory.ReadExtFileSystemBinding() != null &&
            GogArchiveRecordedFileStamp.SameLocalIdentity(historical, source.Identity);
    }

    private static HashSet<string> CleanupProtectedReplacements(IEnumerable<GogArchivePackageReceipt> receipts)
    {
        var protectedGenerations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var receipt in receipts)
        {
            if (receipt.Cleanup is { HasRemoval: true } progress && !receipt.IsFullyRemoved)
                protectedGenerations.Add(progress.Replacement);
            if (receipt.RemovalHistory is { Replacement: { } replacement } && !receipt.IsFullyRemoved)
                protectedGenerations.Add(replacement);
            if (receipt.RemovalHistory?.Originals.Any(original => !original.IsComplete) == true)
                protectedGenerations.Add(receipt.GenerationId);
            if (receipt.OriginalPublications().Any(publication => publication.Originals.Any(link =>
                link.Progress is { HasRemoval: true } state && !IsCompletedOriginalRemoval(state, link))))
                protectedGenerations.Add(receipt.GenerationId);
        }
        return protectedGenerations;
    }

    private static IReadOnlyDictionary<string, GogCleanupPartPresence> ObserveCleanupParts(Archive archive, string path,
        IEnumerable<(string Name, LinuxFileSystemHelper.FileStamp? Expected)> files, bool canRebind,
        IReadOnlySet<string>? missingHistoricalModes = null)
    {
        var result = new Dictionary<string, GogCleanupPartPresence>(StringComparer.Ordinal);
        LinuxFileSystemHelper.DirectoryHandle? directory;
        try { directory = archive.OpenDirectory(path); }
        catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
        {
            return files.ToDictionary(file => file.Name, _ => GogCleanupPartPresence.Unavailable, StringComparer.Ordinal);
        }
        using var source = directory;
        foreach (var (name, expected) in files)
        {
            try
            {
                var actual = source?.ObserveFile(name);
                result[name] = actual == null ? GogCleanupPartPresence.Missing :
                    expected is { } stamp && !new ArchiveFileEvidence(stamp,
                        missingHistoricalModes?.Contains(name) != true).Matches(actual.Value, CleanupBinding(canRebind)) ? GogCleanupPartPresence.Changed :
                    GogCleanupPartPresence.Present;
            }
            catch (Exception ex) when (IsFileError(ex) && ex is not GogArchiveVolumeException)
            {
                result[name] = GogCleanupPartPresence.Unavailable;
            }
        }
        return result;
    }
}
