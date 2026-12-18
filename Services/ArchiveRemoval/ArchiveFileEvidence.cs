using System;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.ArchiveRemoval;

// ConfirmedFileSystem is only for the existing cleanup paths with an external filesystem anchor.
// A historical remount alone never permits a change of device.
internal enum ArchiveBinding { Exact, Remounted, ConfirmedFileSystem }
internal enum ArchiveFileState { Present, Missing, Changed, Replaced, Unproven, Unsafe, Inaccessible }

internal readonly record struct ArchiveFileEvidence(FileStamp Stamp, bool HasMode)
{
    internal static bool SameEntry(EntryIdentity recorded, EntryIdentity current, ArchiveBinding binding) =>
        binding switch
        {
            ArchiveBinding.ConfirmedFileSystem => recorded.Inode == current.Inode && recorded.FileType == current.FileType,
            ArchiveBinding.Remounted => recorded with { MountId = current.MountId } == current,
            _ => recorded == current
        };

    internal bool Matches(FileStamp current, ArchiveBinding binding) =>
        SameEntry(Stamp.Identity, current.Identity, binding) &&
        current with { Identity = Stamp.Identity, Mode = HasMode ? current.Mode : Stamp.Mode } == Stamp;

    internal ArchiveFileState Compare(FileStamp current, ArchiveBinding binding, (long, uint)? birth)
    {
        if (!SameEntry(Stamp.Identity, current.Identity, binding))
            return ArchiveFileState.Replaced;
        // A newly allocated inode can have the same number as a removed one. Never infer
        // continuity from that number, the path or coarse timestamps alone.
        if (birth is { } created && created.CompareTo((Stamp.ChangeSeconds, Stamp.ChangeNanoseconds)) > 0)
            return ArchiveFileState.Replaced;
        if (Matches(current, binding))
            return ArchiveFileState.Present;
        return birth is { Item1: > 0 } && (current.ChangeSeconds, current.ChangeNanoseconds)
            .CompareTo((Stamp.ChangeSeconds, Stamp.ChangeNanoseconds)) >= 0
            ? ArchiveFileState.Changed : ArchiveFileState.Unproven;
    }
}
