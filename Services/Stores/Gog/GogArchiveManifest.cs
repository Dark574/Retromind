using System;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveInstallerReference(string Directory, string FileName);

internal sealed record GogArchiveIgnoredImport(string Directory, ImmutableArray<string> Files)
{
    internal GogArchiveInstallerReference Reference => new(Directory, Files[0]);
    internal string RelativePath => Directory == "." ? Files[0] : Directory + "/" + Files[0];
}

internal sealed record GogArchiveAssignment(string ProductId, string? ProductTitle, string RelativePath,
    string? BaseProductId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<GogArchiveInstallerReference> InstallerSets = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool DirectoryWide = false)
{
    internal ImmutableArray<GogArchiveInstallerReference> BoundInstallers => InstallerSets.IsDefault ? [] : InstallerSets;

    internal bool HasDirectoryScope => BoundInstallers.IsEmpty || DirectoryWide;

    public bool Equals(GogArchiveAssignment? other) => other != null && ProductId == other.ProductId &&
        ProductTitle == other.ProductTitle && RelativePath == other.RelativePath && BaseProductId == other.BaseProductId &&
        HasDirectoryScope == other.HasDirectoryScope && BoundInstallers.SequenceEqual(other.BoundInstallers);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ProductId);
        hash.Add(ProductTitle);
        hash.Add(RelativePath);
        hash.Add(BaseProductId);
        hash.Add(HasDirectoryScope);
        foreach (var installer in BoundInstallers)
            hash.Add(installer);
        return hash.ToHashCode();
    }
}

internal sealed record GogArchiveManifest(int SchemaVersion, string ArchiveId,
    ImmutableArray<GogArchiveAssignment> Assignments,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    ImmutableArray<GogArchiveIgnoredImport> IgnoredImports = default)
{
    internal const int CurrentSchema = 2;
    internal const int RemovingSchema = -706;
    internal GogRemovalJournal? Removal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SuppressionsRequired { get; init; }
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
    internal ImmutableArray<GogArchiveIgnoredImport> IgnoredImports =>
        Document is { IgnoredImports.IsDefault: false } manifest ? manifest.IgnoredImports : [];
}

internal enum GogArchiveManifestWriteStatus { Saved, Stale, Busy, InvalidAssignment, Blocked, Failed, Uncertain }
internal sealed record GogArchiveManifestWriteResult(GogArchiveManifestWriteStatus Status,
    GogArchiveManifestSnapshot? Snapshot = null, LinuxFileSystemHelper.FileStamp? ManifestStamp = null,
    DownloadReason? StorageFailure = null);

internal enum GogArchiveManifestCheckpoint
{
    BeforeFileSync, BeforeRename, AfterRename, BeforeDirectorySync, Synced, BackupCaptured, CleanupFileChecked,
    CleanupIntentSaved, CleanupUnlinked, CleanupDirectorySynced, CleanupResultSaved,
    LocalCheckDirectoryListed,
    RemovalValidated, RemovalMove, RemovalMoved, RemovalCaptured, RemovalPrepared, RemovalUnlink,
    RemovalUnlinked, RemovalRemoved, RemovalMetadata, RemovalReceipt, RemovalFinished, CleanupWorkspaceClosed
}
internal enum GogArchiveDirectoryPlanKind { Registered, BaseProduct, New, Collision, BaseProductNeeded, Unavailable, AssignmentRequired }
internal sealed record GogArchiveDirectoryPlan(GogArchiveDirectoryPlanKind Kind, string? RelativePath = null);
