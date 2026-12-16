using System;
using System.Collections.Generic;
using Retromind.Helpers;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;

namespace Retromind.Services;

public enum MetadataArchiveBackupStatus
{
    Legacy, NotConfigured, Complete, VolumeMissing, Unconfirmed, VolumeDifferent, Partial, Failed
}

public sealed record MetadataArchiveBackupInfo(MetadataArchiveBackupStatus Status, string? ArchiveId = null,
    DateTimeOffset? CapturedUtc = null, int Assignments = 0, int PackageReceipts = 0, int HistoricalFiles = 0,
    int Skipped = 0);

internal sealed record GogArchiveBackupFile(string Path, byte[] Bytes);
internal sealed record GogArchiveBackupVolume(ulong Inode, string? FileSystem, string? BootId = null, ulong? MountId = null);
internal sealed record GogArchiveBackupData(MetadataArchiveBackupInfo Info, GogArchiveManifest Manifest,
    IReadOnlyList<GogArchiveBackupFile> Files, IReadOnlyDictionary<string, GogArchiveBackupBinding> Bindings,
    GogArchiveBackupVolume? Volume);
internal sealed record GogArchiveBackupBinding(string Directory, string Name, IReadOnlyList<GogArchiveAssignment> Assignments,
    string SourceDirectory, GogArchivePackageReceipt? Receipt = null);
internal sealed record GogArchiveBackupCapture(MetadataArchiveBackupStatus Status, GogArchiveBackupData? Data = null);

internal enum GogArchiveRestoreState { Missing, NeedsAssignment, Identical, Conflict, MissingDirectory, Protected }
internal enum GogArchiveRestoreOutcome { Restored, Skipped, Failed, Uncertain, Cancelled, Confirmed }
internal enum GogArchiveRestoreStatus { Finished, Stale, Busy, Cancelled, Failed, RetentionNotSaved }
internal enum GogArchiveEmergencyState
{
    NotApplicable, Available, IncompleteBackup, ProtectedManifest, LocalBackupAvailable,
    ReceiptsSufficient, ReceiptsConflict, UnavailableEvidence, MissingDirectory
}
internal sealed record GogArchiveEmergencyReview(GogArchiveEmergencyState State,
    LinuxFileSystemHelper.FileStamp? LocalBackupStamp = null)
{
    internal const string EntryKey = "emergency-manifest";
}

internal sealed record GogArchiveRestoreEntry(string Key, string Path, GogArchiveRestoreState State,
    GogArchiveAssignment? Assignment = null, GogArchiveIgnoredImport? IgnoredImport = null,
    LinuxFileSystemHelper.FileStamp? ReceiptToConfirm = null)
{
    internal bool CanSelect => State is GogArchiveRestoreState.Missing or GogArchiveRestoreState.NeedsAssignment;
}

internal sealed record GogArchiveRestorePlan(GogArchiveBackupData Backup, GogArchiveManifestStatus TargetStatus,
    string? Root, LinuxFileSystemHelper.EntryIdentity? DirectoryIdentity, LinuxFileSystemHelper.FileStamp? ManifestStamp,
    IReadOnlyList<GogArchiveRestoreEntry> Entries, IReadOnlyDictionary<string, LinuxFileSystemHelper.EntryIdentity?> Directories,
    GogArchiveEmergencyReview? Emergency = null);

internal sealed record PreparedArchiveRestore(string BackupPath, string IndexSha256, GogArchiveRestorePlan Plan);
internal sealed record GogArchiveRestoredEntry(string Key, GogArchiveRestoreOutcome Outcome);
internal sealed record GogArchiveRestoreResult(GogArchiveRestoreStatus Status, IReadOnlyList<GogArchiveRestoredEntry> Entries,
    string? QuarantinePath = null, DownloadReason? StorageFailure = null);
