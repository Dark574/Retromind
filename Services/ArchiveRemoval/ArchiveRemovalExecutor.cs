using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.Win32.SafeHandles;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.ArchiveRemoval;

internal enum RemovalPhase { Confirmed, Prepared, Deleting, Metadata, Returning }
internal enum RemovalStep { Pending, Moving, Captured, Deleting, Removed }
internal enum RemovalEvent { Move, Moved, Captured, Prepared, Unlink, Unlinked, Removed, Synced, Returned, JournalPublished, ManifestCommitted }

internal sealed class ArchiveRemovalUnsupportedFileSystem(Exception? inner = null)
    : IOException("The archive filesystem cannot safely move entries without replacement.", inner);

internal sealed record RemovalPart(string Name, FileStamp Original, RemovalStep State = RemovalStep.Pending,
    FileStamp? Captured = null);

internal sealed record RemovalProgress(Guid Operation, EntryIdentity Workspace, ImmutableArray<RemovalPart> Parts,
    RemovalPhase Phase = RemovalPhase.Confirmed)
{
    internal string Folder => WorkspaceName(Operation);
    internal static string WorkspaceName(Guid id) => ".retromind-removal-" + id.ToString("N");
}

// The provider owns authorization, durable publication and retirement. This layer only
// operates on an exact set of already selected single names and held parent directories.
internal sealed class ArchiveRemovalExecutor(DirectoryHandle source, DirectoryHandle work,
    Action<RemovalProgress> persist, Action verify, Action<RemovalEvent, string> checkpoint, bool returnOnFailure = true,
    Func<string, (DirectoryHandle Parent, string Name)>? sourceFor = null, Func<string, string>? workspaceName = null)
{
    internal static DirectoryHandle CreateWorkspace(DirectoryHandle root, string folder)
    {
        var workspace = root.CreateChildDirectory(folder);
        try
        {
            if (workspace.ObserveDirectory().Mode != (UnixFileMode)448)
                throw new ArchiveRemovalUnsupportedFileSystem();
            // ext provides the required rename semantics. On other filesystems
            // test the actual mounted driver's no-replace operation on a private,
            // empty metadata file before publishing an intent or moving payloads.
            if (root.ReadExtFileSystemBinding() == null)
            {
                const string probe = "probe", occupied = "probe-occupied", moved = "probe-moved";
                EntryIdentity? identity = null, occupant = null;
                try
                {
                    using (workspace.OpenRegularFile(probe, FileMode.CreateNew, FileAccess.Write, null, out var created))
                        identity = created;
                    using (workspace.OpenRegularFile(occupied, FileMode.CreateNew, FileAccess.Write, null, out var target))
                        occupant = target;
                    try
                    {
                        workspace.MoveEntryTo(probe, workspace, occupied);
                        throw new ArchiveRemovalUnsupportedFileSystem();
                    }
                    catch (IOException ex) when (ex.HResult == 17) { }
                    if (workspace.ReadEntry(probe, out _) != identity || workspace.ReadEntry(occupied, out _) != occupant)
                        throw new ArchiveRemovalUnsupportedFileSystem();
                    workspace.MoveEntryTo(probe, workspace, moved);
                    if (workspace.ReadEntry(moved, out _) != identity)
                        throw new ArchiveRemovalUnsupportedFileSystem();
                }
                catch (IOException ex) when (ex.HResult is 22 or 38 or 95)
                { throw new ArchiveRemovalUnsupportedFileSystem(ex); }
                finally
                {
                    if (identity is { } own)
                    {
                        workspace.RemoveTemporary(probe, own);
                        workspace.RemoveTemporary(moved, own);
                        workspace.RemoveTemporary(occupied, own);
                    }
                    if (occupant is { } target) workspace.RemoveTemporary(occupied, target);
                }
            }
            return workspace;
        }
        catch
        {
            try
            {
                if (!workspace.EnumerateNames().Any()) root.RemoveEmptyChildDirectory(folder, workspace.Identity);
            }
            finally { workspace.Dispose(); }
            throw;
        }
    }

    internal static bool SameAfterMove(FileStamp original, FileStamp actual) =>
        actual with { ChangeSeconds = original.ChangeSeconds, ChangeNanoseconds = original.ChangeNanoseconds } == original;

    internal static RemovalPart ReconcilePart(RemovalPart part, RemovalPhase phase, DirectoryHandle source,
        DirectoryHandle? work, ArchiveBinding binding, string? sourceName = null, string? capturedName = null)
    {
        sourceName ??= part.Name;
        capturedName ??= part.Name;
        var current = source.ObserveFile(sourceName);
        var captured = work?.ObserveFile(capturedName, out _);
        FileStamp OnMount(FileStamp stamp) => stamp with { Identity = stamp.Identity with { MountId = source.Identity.MountId } };
        bool Same(FileStamp? saved, FileStamp? actual) => saved == null ? actual == null :
            actual != null && new ArchiveFileEvidence(saved.Value, true).Matches(actual.Value, binding);
        var original = OnMount(part.Original);
        if (part.State == RemovalStep.Removed)
        {
            Require(current == null && captured == null && part.Captured != null);
            return part with { Original = original };
        }
        if (captured != null)
        {
            Require(current == null && part.State != RemovalStep.Pending &&
                SameAfterMove(original, captured.Value) &&
                (part.State == RemovalStep.Moving || Same(part.Captured, captured)));
            if (part.State == RemovalStep.Moving)
            {
                work!.ObserveFile(capturedName, out var birth);
                Require(birth.HasValue && birth.Value.CompareTo((original.ChangeSeconds, original.ChangeNanoseconds)) <= 0);
            }
            return part with { Original = original, State = RemovalStep.Captured, Captured = captured };
        }
        if (phase == RemovalPhase.Returning && current is { } returned && SameAfterMove(original, returned))
        {
            source.ObserveFile(sourceName, out var birth);
            Require(birth.HasValue && birth.Value.CompareTo((original.ChangeSeconds, original.ChangeNanoseconds)) <= 0);
            return part with { Original = original, State = RemovalStep.Pending, Captured = null };
        }
        Require(phase == RemovalPhase.Confirmed && part.State is RemovalStep.Pending or RemovalStep.Moving && current == original);
        return part with { Original = original, State = RemovalStep.Pending };
    }

    internal static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("Archive removal evidence changed.");
    }

    // Resolve a lost unlink acknowledgement without claiming success. The provider
    // keeps the original registration. Returning is itself restartable.
    internal void ReturnRemaining(RemovalProgress progress)
    {
        persist(progress with { Phase = RemovalPhase.Returning });
        foreach (var part in progress.Parts.Where(p => p.State == RemovalStep.Captured))
        {
            verify();
            var (parent, name) = Source(part.Name);
            var captured = WorkName(part.Name);
            using var pin = work.PinFile(captured, part.Captured!.Value);
            work.MoveEntryTo(captured, parent, name);
            var returned = parent.ObservePinned(pin);
            Require(SameAfterMove(part.Captured.Value, returned) && parent.ObserveFile(name) == returned);
            parent.Flush();
            work.Flush();
            checkpoint(RemovalEvent.Returned, part.Name);
        }
    }

    internal void Execute(RemovalProgress progress, Action restored)
    {
        var pins = new Dictionary<string, SafeFileHandle>(StringComparer.Ordinal);
        try
        {
            VerifySet();
            foreach (var part in progress.Parts.Where(p => p.State != RemovalStep.Removed))
            {
                var (parent, name) = Source(part.Name);
                pins.Add(part.Name, part.Captured == null ? parent.PinFile(name, part.Original) :
                    work.PinFile(WorkName(part.Name), part.Captured.Value));
            }

            for (var i = 0; i < progress.Parts.Length; i++)
            {
                var part = progress.Parts[i];
                if (part.State != RemovalStep.Pending) continue;
                SavePart(i, part with { State = RemovalStep.Moving });
                var name = part.Name;
                var (parent, originalName) = Source(name);
                var capturedName = WorkName(name);
                verify();
                Require(parent.ObserveFile(originalName) == part.Original);
                checkpoint(RemovalEvent.Move, name);
                verify();
                parent.MoveEntryTo(originalName, work, capturedName);
                var verifiedMove = false;
                try
                {
                    var moved = work.ObservePinned(pins[name]);
                    Require(SameAfterMove(part.Original, moved) && work.ObserveFile(capturedName) == moved);
                    verifiedMove = true;
                    checkpoint(RemovalEvent.Moved, name);
                    SyncBoth(parent);
                    SavePart(i, part with { State = RemovalStep.Captured, Captured = moved });
                }
                catch
                {
                    // The name might have been exchanged just before rename. Even an
                    // unexpected object can go back to its original, still empty slot.
                    if (progress.Parts[i].State == RemovalStep.Moving && (returnOnFailure || !verifiedMove))
                        Return(name);
                    throw;
                }
                checkpoint(RemovalEvent.Captured, name);
            }

            if (progress.Phase == RemovalPhase.Confirmed)
            {
                VerifySet();
                Save(progress with { Phase = RemovalPhase.Prepared });
                checkpoint(RemovalEvent.Prepared, work.Identity.Inode.ToString());
            }
            VerifySet();
            for (var i = 0; i < progress.Parts.Length; i++)
            {
                var part = progress.Parts[i];
                if (part.State == RemovalStep.Removed) continue;
                var name = part.Name;
                var stamp = part.Captured!.Value;
                SavePart(i, part with { State = RemovalStep.Deleting }, RemovalPhase.Deleting);
                checkpoint(RemovalEvent.Unlink, name);
                VerifySet();
                Require(work.ObservePinned(pins[name]) == stamp &&
                    work.RemoveVerifiedFile(WorkName(name), stamp) == VerifiedFileRemoval.Removed &&
                    work.WasUnlinked(pins[name], stamp.Identity));
                checkpoint(RemovalEvent.Unlinked, name);
                work.Flush();
                checkpoint(RemovalEvent.Synced, name);
                SavePart(i, part with { State = RemovalStep.Removed });
                checkpoint(RemovalEvent.Removed, name);
            }
            VerifySet();
            Save(progress with { Phase = RemovalPhase.Metadata });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (returnOnFailure && progress.Phase < RemovalPhase.Deleting)
            {
                // Best effort, never replace a new occupant. Leave the journal in
                // place if even one transfer cannot be accounted for.
                if (progress.Parts.Any(p => p.Captured != null))
                    Save(progress with { Phase = RemovalPhase.Returning });
                foreach (var part in progress.Parts.Reverse())
                {
                    var (parent, name) = Source(part.Name);
                    if (part.Captured != null && work.ReadEntry(WorkName(part.Name), out _) == part.Original.Identity &&
                        parent.ReadEntry(name, out _) == null)
                        Return(part.Name);
                }
                if (!work.EnumerateNames().Any() && progress.Parts.All(p =>
                {
                    var (parent, name) = Source(p.Name);
                    return p.State == RemovalStep.Pending || (p.State == RemovalStep.Moving
                        ? parent.ReadEntry(name, out _) != null
                        : parent.ReadEntry(name, out _) == p.Original.Identity);
                }))
                    restored();
            }
            throw;
        }
        finally
        {
            foreach (var pin in pins.Values) pin.Dispose();
        }

        void SyncBoth(DirectoryHandle parent) { work.Flush(); parent.Flush(); }

        void Return(string name)
        {
            verify();
            var (parent, originalName) = Source(name);
            work.MoveEntryTo(WorkName(name), parent, originalName);
            SyncBoth(parent);
        }

        void Save(RemovalProgress next)
        {
            persist(next);
            progress = next;
        }

        void SavePart(int i, RemovalPart part, RemovalPhase? phase = null) =>
            Save(progress with { Parts = progress.Parts.SetItem(i, part), Phase = phase ?? progress.Phase });

        void VerifySet()
        {
            verify();
            var remaining = 0;
            foreach (var p in progress.Parts)
            {
                var captured = p.Captured != null && p.State != RemovalStep.Removed;
                if (captured) remaining++;
                var (parent, name) = Source(p.Name);
                Require(parent.ObserveFile(name) == (p.Captured == null ? p.Original : null) &&
                    work.ObserveFile(WorkName(p.Name)) == (captured ? p.Captured : null));
            }
            Require(work.EnumerateNames().Count() == remaining);
        }
    }
    private (DirectoryHandle Parent, string Name) Source(string name) => sourceFor?.Invoke(name) ?? (source, name);

    private string WorkName(string name) => workspaceName?.Invoke(name) ?? name;

}
