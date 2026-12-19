using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.ArchiveRemoval;

internal sealed record ArchivePackageKey(DownloadStore Provider, string Archive, string Product, string Package,
    string? Revision = null);
internal enum ArchiveUse
{
    None, QueueUnavailable, Download, Installation, Completion, Staging, Paused, SavePending,
    Recovery, ArchiveRetry, ActiveTransfer, PendingInstallation, Reserved
}
internal enum ArchiveRemovalBlock
{
    None, VolumeUnavailable, VolumeMismatch, AccessDenied, ReadFailure, DirectoryUnavailable, MissingLease, ArchiveBusy,
    UnsafePath, UnknownPackage, ConflictingAssignment, StaleMetadata,
    PendingRemoval, AlreadyRemoved, PendingPublication, InUse, Uncertain, StorageFailure, UnsupportedFileSystem
}

internal sealed record ArchiveRemovalFile(string Name, ArchiveFileEvidence Recorded, FileStamp? Current,
    ArchiveFileState State, int OtherOwners, bool EntryPoint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EntryIdentity? Parent = null)
{
    // A manual selection authorizes the presently observed regular entry. Earlier
    // evidence describes a change for the dialog; it is not the removal authority.
    internal static ArchiveRemovalFile Observe(DirectoryHandle parent, string name, ArchiveFileEvidence? recorded,
        ArchiveBinding binding, int otherOwners, bool entryPoint)
    {
        FileStamp? current = null;
        ArchiveFileState state;
        try
        {
            current = parent.ObserveFile(name, out var birth);
            state = current is not { } actual ? ArchiveFileState.Missing :
                recorded is not { } evidence || evidence.Compare(actual, binding, birth) == ArchiveFileState.Present
                    ? ArchiveFileState.Present : ArchiveFileState.Changed;
        }
        catch (IOException ex) when (IsUnsafeEntry(ex)) { state = ArchiveFileState.Unsafe; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { state = ArchiveFileState.Inaccessible; }
        return new(name, recorded ?? new(default, false), current, state, otherOwners, entryPoint);
    }

    internal bool Shared => OtherOwners > 0;
    internal bool Exclusive => !Shared && State is ArchiveFileState.Present or ArchiveFileState.Changed;
}

[Flags]
internal enum ArchiveMetadataWork
{
    None = 0, RetirePackage = 1, ReleaseEntryBinding = 2, DetachRelationships = 4,
    RetireApproval = 8, InvalidateChecks = 16
}

internal sealed record ArchiveRemovalSnapshot(EntryIdentity Root, ulong Mount, string? FileSystem,
    FileStamp Parent, FileStamp Manifest, FileStamp Receipt, FileStamp? Decisions, FileStamp? Authority,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SourceMissing = false);

// A discarded preview owns no handles and grants no permission to mutate the archive.
internal sealed record ArchiveRemovalPlan(ArchivePackageKey Key, string Root, string Directory, string Title,
    string? Version, string Platform, string? Language, string Revision, ArchiveRemovalBlock Block,
    ArchiveUse Use, ImmutableArray<ArchiveRemovalFile> Files, ArchiveRemovalSnapshot? Snapshot,
    string? Registration = null, ArchiveMetadataWork Metadata = ArchiveMetadataWork.None, string? BaseProduct = null)
{
    internal Guid? Operation { get; init; }
    internal bool SupersedesCleanup { get; init; }
    internal bool AbandonsInstallation { get; init; }
    internal string? ProtectionTitle { get; init; }
    internal string? ProtectionVersion { get; init; }
    internal int Removed { get; init; }
    internal bool CanReturn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? PackageType { get; init; }
    internal bool MetadataOnly => Operation != null && CanPlan && !Files.Any(file => file.Exclusive);
    internal bool RegistrationOnly => CanPlan && !Files.Any(file => file.Exclusive);
    internal bool CanPlan => Block == ArchiveRemovalBlock.None && Snapshot != null;
    internal long ExpectedBytes => CanPlan ? Files.Where(file => file.Exclusive)
        .Aggregate(0L, (total, file) => StoreDiskSpaceHelper.SaturatingAdd(total, file.Current!.Value.Size)) : 0;

    internal bool SamePreview(ArchiveRemovalPlan other) => (CanPlan || CanReturn) && (other.CanPlan || other.CanReturn) &&
        this with { Files = other.Files } == other && Files.SequenceEqual(other.Files);
}
