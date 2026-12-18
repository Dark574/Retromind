using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalExecutor;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    // The existing receipt (or original publication link) is the journal owner.
    // The workspace contains only files whose full content was already checked.
    private async Task ExecuteCheckedCleanupAsync(Archive archive, DirectoryHandle source, string directory,
        IReadOnlyList<string> names, IReadOnlyList<RemovalPart> checkedParts, GogArchiveCleanupProgress state,
        bool originalWithoutReceipt, Action<GogArchiveCleanupProgress> save, Action verify, Action<string> track,
        Func<FileStream, string, Task<bool>> verifyContent, bool reviewedStamps = false)
    {
        verify();
        var root = archive.Directory;
        GogArchivePublication.RequirePersistentFileSystem(root);
        var existing = state.Workspace;
        var operation = existing?.Progress.Operation ?? Guid.NewGuid();
        var folder = RemovalProgress.WorkspaceName(operation);
        using var work = existing == null ? CreateWorkspace(root, folder) :
            root.ReadEntry(folder, out _) is { } identity ? root.OpenChildDirectory(folder, identity) : null;
        if (existing == null) track(".");
        var progress = existing?.Progress ?? new RemovalProgress(operation, work!.Identity, [.. checkedParts]);
        var fileSystem = root.ReadExtFileSystemBinding();
        var binding = fileSystem != null ? ArchiveBinding.Remounted : ArchiveBinding.Exact;
        if (existing != null)
        {
            Require(existing.FileSystem == fileSystem && ArchiveFileEvidence.SameEntry(existing.Source, source.Identity, binding) &&
                (work == null ? progress.Phase == RemovalPhase.Metadata :
                    ArchiveFileEvidence.SameEntry(progress.Workspace, work.Identity, binding)));
            progress = progress with
            {
                Workspace = work?.Identity ?? progress.Workspace,
                Parts = [.. progress.Parts.Select(p => ReconcilePart(p, progress.Phase, source, work, binding))]
            };
        }

        Require(progress.Parts.Length > 0 && progress.Parts.All(p => names.Contains(p.Name, StringComparer.Ordinal)) &&
            names.Where((_, i) => !state.Steps.Any(s => s.Index == i && s.State == GogArchiveCleanupStepState.Removed))
                .All(name => progress.Parts.Any(p => p.Name == name)));
        // A new process no longer holds the original verification handles.
        // Recheck the remaining payload in its recorded location before resuming.
        // The regular, uninterrupted path already checked the complete set.
        if (existing != null && progress.Phase != RemovalPhase.Metadata)
        {
            foreach (var part in progress.Parts.Where(p => p.State != RemovalStep.Removed))
            {
                VerifyWork();
                var parent = part.Captured == null ? source : work!;
                var stamp = part.Captured ?? part.Original;
                try
                {
                    using var input = parent.OpenRegularFile(part.Name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
                    if (parent.ObserveOpenedFile(input) != stamp || !await verifyContent(input, part.Name).ConfigureAwait(false) ||
                        parent.ObserveOpenedFile(input) != stamp || parent.ObserveFile(part.Name) != stamp)
                    {
                        save(state with { Block = GogArchiveCleanupBlock.Checksum });
                        return;
                    }
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupFileChecked, FromDirectory(directory, part.Name));
                }
                catch (Exception ex) when (IsFileError(ex) && ex is not (CleanupStateException or GogArchiveVolumeException))
                {
                    verify();
                    save(state with { Block = GogArchiveCleanupBlock.Unreadable });
                    return;
                }
            }
        }
        if (work != null)
        {
            work.Flush();
            source.Flush();
            root.Flush();
        }
        Persist(progress);
        if (progress.Phase == RemovalPhase.Confirmed && progress.Parts.All(p => p.State == RemovalStep.Pending))
            checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupIntentSaved, FromDirectory(directory, progress.Parts[0].Name));

        if (progress.Phase != RemovalPhase.Metadata)
        {
            Require(work != null);
            // Keep the durable workspace during interruptions. Resumption verifies the
            // original and captured names before performing another physical operation.
            var executor = new ArchiveRemovalExecutor(source, work!, Persist, VerifyWork, OnEvent, returnOnFailure: false);
            try { executor.Execute(progress, () => { }); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException { HResult: 1 or 13 or 30 })
            {
                // A denied first rename leaves all names untouched. Retire only
                // the empty workspace and keep a retryable I/O result.
                if (progress.Parts.Any(p => source.ObserveFile(p.Name) != p.Original) ||
                    work!.EnumerateNames().Any()) throw;
                verify();
                root.RemoveEmptyChildDirectory(folder, work.Identity);
                root.Flush();
                track(".");
                var failed = progress.Parts.First(p => p.State == RemovalStep.Moving);
                var index = Array.IndexOf(names.ToArray(), failed.Name);
                save(state with { Workspace = null, Steps = [.. state.Steps.Where(s => s.Index != index),
                    new(index, GogArchiveCleanupStepState.Failed, GogArchiveCleanupFailure.AccessDenied,
                        OriginalFile: originalWithoutReceipt ? failed.Name : null)] });
                return;
            }
        }
        verify();
        if (work != null)
        {
            VerifyWork();
            Require(!work.EnumerateNames().Any());
            root.RemoveEmptyChildDirectory(folder, work.Identity);
            root.Flush();
            track(".");
        }
        Require(root.ReadEntry(folder, out _) == null);
        checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupWorkspaceClosed, directory);
        save(state with { Workspace = null });

        void VerifyWork()
        {
            verify();
            Require(work != null && root.ReadEntry(folder, out _) == work.Identity &&
                work.ObserveDirectory().Mode == (UnixFileMode)448 &&
                archive.FindDirectory(directory) == source.Identity);
        }

        void Persist(RemovalProgress next)
        {
            // Each confirmed unlink is projected into the existing part-level result.
            // A pending step never implies that the file has been removed.
            var steps = state.Steps;
            if (next.Phase == RemovalPhase.Confirmed && !steps.Any(s => s.State == GogArchiveCleanupStepState.Pending))
            {
                var first = next.Parts.First(p => p.State != RemovalStep.Removed);
                var index = Array.IndexOf(names.ToArray(), first.Name);
                steps = [.. steps.Where(s => s.Index != index), new(index, GogArchiveCleanupStepState.Pending,
                    OriginalFile: originalWithoutReceipt ? first.Name : null,
                    ReviewedStamp: state.ImportedConsent != null || state.ReviewedOriginal || reviewedStamps ? first.Original : null)];
            }
            foreach (var part in next.Parts)
            {
                var index = -1;
                for (var i = 0; i < names.Count; i++)
                    if (names[i] == part.Name) { index = i; break; }
                Require(index >= 0);
                if (part.State != RemovalStep.Removed && part.State != RemovalStep.Deleting) continue;
                var outcome = part.State == RemovalStep.Removed ? GogArchiveCleanupStepState.Removed : GogArchiveCleanupStepState.Pending;
                steps = [.. steps.Where(s => s.Index != index), new(index, outcome,
                    OriginalFile: originalWithoutReceipt ? part.Name : null,
                    ReviewedStamp: outcome == GogArchiveCleanupStepState.Pending && (state.ImportedConsent != null ||
                        state.ReviewedOriginal || reviewedStamps) ? part.Original : null)];
            }
            state = state with { Workspace = new(source.Identity, fileSystem, next), Steps = steps, Block = GogArchiveCleanupBlock.None };
            save(state);
            progress = next;
        }

        void OnEvent(RemovalEvent step, string name)
        {
            var label = FromDirectory(directory, name);
            switch (step)
            {
                case RemovalEvent.Move:
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.RemovalMove, label);
                    break;
                case RemovalEvent.Moved:
                    track(directory);
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.RemovalMoved, label);
                    break;
                case RemovalEvent.Captured:
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.RemovalCaptured, label);
                    break;
                case RemovalEvent.Prepared:
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.RemovalPrepared, label);
                    break;
                case RemovalEvent.Unlink:
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupIntentSaved, label);
                    break;
                case RemovalEvent.Unlinked:
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupUnlinked, label);
                    break;
                case RemovalEvent.Synced:
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupDirectorySynced, label);
                    break;
                case RemovalEvent.Removed:
                    checkpoint?.Invoke(GogArchiveManifestCheckpoint.CleanupResultSaved, label);
                    break;
            }
        }
    }

    // The existing pair-specific grant is still checked by its caller. This
    // read-only preview resolves exactly the remaining names in the shared workspace.
    private static IReadOnlyList<GogArchiveCleanupFile> ReviewedWorkspaceParts(Archive archive, DirectoryHandle source,
        string directory, GogCleanupWorkspace workspace, Func<string, FileStamp, bool> matchesRecorded)
    {
        var binding = workspace.FileSystem == null ? ArchiveBinding.Exact : ArchiveBinding.Remounted;
        var progress = workspace.Progress;
        Require(workspace.FileSystem == archive.Directory.ReadExtFileSystemBinding() &&
            ArchiveFileEvidence.SameEntry(workspace.Source, source.Identity, binding) && progress.Phase != RemovalPhase.Returning);
        var location = archive.Directory.ReadEntry(progress.Folder, out _);
        Require(location != null && ArchiveFileEvidence.SameEntry(progress.Workspace, location.Value, binding));
        using var work = archive.Directory.OpenChildDirectory(progress.Folder, location!.Value);
        Require(work.ObserveDirectory().Mode == (UnixFileMode)448);
        var remaining = new List<GogArchiveCleanupFile>();
        var captured = 0;
        foreach (var part in progress.Parts)
        {
            Require(matchesRecorded(part.Name, part.Original));
            var actual = ReconcilePart(part, progress.Phase, source, work, binding);
            if (actual.State == RemovalStep.Removed) continue;
            if (actual.Captured != null) captured++;
            remaining.Add(new(directory, part.Name, actual.Captured ?? actual.Original));
        }
        Require(work.EnumerateNames().Count() == captured);
        return remaining;
    }

    private static bool ValidCleanupWorkspace(GogArchiveCleanupProgress state, int count,
        Func<int, string?> expectedName)
    {
        if (state.Workspace is not { } workspace) return true;
        var progress = workspace.Progress;
        return workspace.Source.IsDirectory && progress != null && progress.Operation != Guid.Empty &&
            progress.Workspace.IsDirectory && Enum.IsDefined(progress.Phase) &&
            !progress.Parts.IsDefaultOrEmpty && progress.Parts.Length <= count &&
            progress.Parts.All(part => part != null && IsReceiptPart(part.Name) && part.Original.Identity.IsRegularFile &&
                part.Original.Size > 0 && Enum.IsDefined(part.State) &&
                (part.Captured == null || part.Captured.Value.Identity.IsRegularFile) &&
                (part.State is RemovalStep.Pending or RemovalStep.Moving ? part.Captured == null : part.Captured != null) &&
                Enumerable.Range(0, count).Any(i => expectedName(i) == null || expectedName(i) == part.Name)) &&
            progress.Parts.DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Count() == progress.Parts.Length;
    }
}
