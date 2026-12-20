using System.IO;
using System.Text.Json.Serialization;
using static Retromind.Helpers.LinuxFileSystemHelper;
using Retromind.Services.ArchiveRemoval;

namespace Retromind.Services.Stores.Gog;

// An absent mode is an explicit incomplete observation, even in a current receipt.
// A locally verified digest does not establish a mode which was never recorded.
[method: JsonConstructor]
internal readonly record struct GogArchiveRecordedFileStamp(EntryIdentity Identity, long Size,
    long ChangeSeconds, uint ChangeNanoseconds, long WriteSeconds, uint WriteNanoseconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] UnixFileMode? Mode)
{
    internal GogArchiveRecordedFileStamp(FileStamp stamp, bool HasMode) : this(stamp.Identity, stamp.Size,
        stamp.ChangeSeconds, stamp.ChangeNanoseconds, stamp.WriteSeconds, stamp.WriteNanoseconds,
        HasMode ? stamp.Mode : null) { }

    internal bool HasMode => Mode.HasValue;
    internal FileStamp Stamp => new(Identity, Size, ChangeSeconds, ChangeNanoseconds, WriteSeconds, WriteNanoseconds,
        Mode.GetValueOrDefault());
    internal ArchiveFileEvidence Evidence => new(Stamp, HasMode);
    internal bool IsValid => HasMode ? ((int)Mode!.Value & ~0x0fff) == 0 : true;
    internal bool MatchesLocalObservation(FileStamp current) => MatchesArchiveObservation(current, allowMountChange: true);
    internal bool MatchesArchiveObservation(FileStamp current, bool allowMountChange) =>
        Evidence.Matches(current, allowMountChange ? ArchiveBinding.Remounted : ArchiveBinding.Exact);
    internal static bool MatchesArchiveIdentity(EntryIdentity recorded, EntryIdentity current, bool allowMountChange) =>
        ArchiveFileEvidence.SameEntry(recorded, current, allowMountChange ? ArchiveBinding.Remounted : ArchiveBinding.Exact);
    internal static bool SameLocalIdentity(EntryIdentity recorded, EntryIdentity current) =>
        ArchiveFileEvidence.SameEntry(recorded, current, ArchiveBinding.Remounted);
}
