using System;
using System.Collections.Immutable;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveAssignment(string ProductId, string? ProductTitle, string RelativePath,
    string? BaseProductId = null);

internal sealed record GogArchiveManifest(int SchemaVersion, string ArchiveId,
    ImmutableArray<GogArchiveAssignment> Assignments)
{
    internal const int CurrentSchema = 1;
    internal const string FileName = ".retromind-archive.json";
    internal const string BackupName = FileName + ".bak";
    internal const string LeaseName = ".retromind-archive.lock";
}

internal enum GogArchiveManifestStatus
{
    Ready, Missing, Recoverable, Damaged, UnsupportedVersion, Conflict, ArchiveMismatch,
    VolumeMissing, VolumeDifferent, Unconfirmed, Unavailable
}

internal sealed record GogArchiveManifestSnapshot(GogArchiveManifestStatus Status, string? Root = null,
    string? ArchiveId = null, GogArchiveManifest? Document = null,
    LinuxFileSystemHelper.EntryIdentity? DirectoryIdentity = null,
    LinuxFileSystemHelper.EntryIdentity? PrimaryIdentity = null,
    LinuxFileSystemHelper.EntryIdentity? BackupIdentity = null,
    GogArchiveManifestStatus? RecoveryCause = null)
{
    internal ImmutableArray<GogArchiveAssignment> Assignments => Document?.Assignments ?? [];
}

internal enum GogArchiveManifestWriteStatus { Saved, Stale, Busy, InvalidAssignment, Blocked, Failed, Uncertain }
internal sealed record GogArchiveManifestWriteResult(GogArchiveManifestWriteStatus Status,
    GogArchiveManifestSnapshot? Snapshot = null);

internal enum GogArchiveManifestCheckpoint { BeforeFileSync, BeforeRename, AfterRename, BeforeDirectorySync, Synced, BackupCaptured }
internal enum GogArchiveDirectoryPlanKind { Registered, BaseProduct, New, Collision, BaseProductNeeded, Unavailable }
internal sealed record GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind Kind, string? RelativePath = null);
