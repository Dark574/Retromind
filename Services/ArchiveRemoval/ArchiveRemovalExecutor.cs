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
internal enum RemovalEvent { Move, Moved, Captured, Prepared, Unlink, Unlinked, Removed }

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
    Action<RemovalProgress> persist, Action verify, Action<RemovalEvent, string> checkpoint)
{
    internal static bool SameAfterMove(FileStamp original, FileStamp actual) =>
        actual with { ChangeSeconds = original.ChangeSeconds, ChangeNanoseconds = original.ChangeNanoseconds } == original;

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
            using var pin = work.PinFile(part.Name, part.Captured!.Value);
            work.MoveEntryTo(part.Name, source, part.Name);
            var returned = source.ObservePinned(pin);
            Require(SameAfterMove(part.Captured.Value, returned) && source.ObserveFile(part.Name) == returned);
            source.Flush();
            work.Flush();
        }
    }

    internal void Execute(RemovalProgress progress, Action restored)
    {
        var pins = new Dictionary<string, SafeFileHandle>(StringComparer.Ordinal);
        try
        {
            VerifySet();
            foreach (var part in progress.Parts.Where(p => p.State != RemovalStep.Removed))
                pins.Add(part.Name, (part.Captured == null ? source : work).PinFile(part.Name, part.Captured ?? part.Original));

            for (var i = 0; i < progress.Parts.Length; i++)
            {
                var part = progress.Parts[i];
                if (part.State != RemovalStep.Pending) continue;
                SavePart(i, part with { State = RemovalStep.Moving });
                var name = part.Name;
                verify();
                Require(source.ObserveFile(name) == part.Original);
                checkpoint(RemovalEvent.Move, name);
                source.MoveEntryTo(name, work, name);
                try
                {
                    var moved = work.ObservePinned(pins[name]);
                    Require(SameAfterMove(part.Original, moved) && work.ObserveFile(name) == moved);
                    checkpoint(RemovalEvent.Moved, name);
                    SyncBoth();
                    SavePart(i, part with { State = RemovalStep.Captured, Captured = moved });
                }
                catch
                {
                    // The name might have been exchanged just before rename. Even an
                    // unexpected object can go back to its original, still empty slot.
                    if (progress.Parts[i].State == RemovalStep.Moving)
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
                    work.RemoveVerifiedFile(name, stamp) == VerifiedFileRemoval.Removed &&
                    work.WasUnlinked(pins[name], stamp.Identity));
                checkpoint(RemovalEvent.Unlinked, name);
                work.Flush();
                SavePart(i, part with { State = RemovalStep.Removed });
                checkpoint(RemovalEvent.Removed, name);
            }
            VerifySet();
            Save(progress with { Phase = RemovalPhase.Metadata });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (progress.Phase < RemovalPhase.Deleting)
            {
                // Best effort, never replace a new occupant. Leave the journal in
                // place if even one transfer cannot be accounted for.
                if (progress.Parts.Any(p => p.Captured != null))
                    Save(progress with { Phase = RemovalPhase.Returning });
                foreach (var part in progress.Parts.Reverse())
                    if (part.Captured != null && work.ReadEntry(part.Name, out _) == part.Original.Identity &&
                        source.ReadEntry(part.Name, out _) == null)
                        Return(part.Name);
                if (!work.EnumerateNames().Any() && progress.Parts.All(p =>
                    p.State == RemovalStep.Pending || (p.State == RemovalStep.Moving
                        ? source.ReadEntry(p.Name, out _) != null
                        : source.ReadEntry(p.Name, out _) == p.Original.Identity)))
                    restored();
            }
            throw;
        }
        finally
        {
            foreach (var pin in pins.Values) pin.Dispose();
        }

        void SyncBoth() { work.Flush(); source.Flush(); }

        void Return(string name)
        {
            verify();
            work.MoveEntryTo(name, source, name);
            SyncBoth();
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
                Require(source.ObserveFile(p.Name) == (p.Captured == null ? p.Original : null) &&
                    work.ObserveFile(p.Name) == (captured ? p.Captured : null));
            }
            Require(work.EnumerateNames().Count() == remaining);
        }
    }
}
