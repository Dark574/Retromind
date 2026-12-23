using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

// An installation or durable archive publication may release only the exact receipt it used.
// The queue itself supplies the live users of that staging path.
internal sealed record GogQueuedStagingRelease(Guid JobId, string GameId, string Platform,
    string Revision, string PayloadRevision, int Attempt, Guid EvidenceId, FileStamp EvidenceStamp,
    GogQueuedStagingArchive? Archive,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EntryIdentity? RemovalDirectory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogDirectStagingSource? Direct = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StagingFileSystem = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogArchiveTarget? AwaitingArchive = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogPreparedInstaller? Installer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProductTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] DownloadReason ArchiveFailure = DownloadReason.None)
{
    internal bool IsValid => JobId != Guid.Empty && EvidenceId != Guid.Empty &&
        GogInstallService.IsArchiveProductId(GameId) && Platform is "linux" or "windows" && Attempt >= 0 &&
        GogInstallerFingerprint.IsDigest(Revision) && GogInstallerFingerprint.IsDigest(PayloadRevision) &&
        EvidenceStamp.Identity.IsRegularFile && EvidenceStamp.Size is > 0 and <= 262144 &&
        (Archive == null || Archive.IsValid) && (RemovalDirectory == null || RemovalDirectory.Value.IsDirectory) &&
        (Direct == null || Direct.IsValidFor(this)) &&
        (AwaitingArchive == null || AwaitingArchive.IsValid && Archive == null && RemovalDirectory == null) &&
        (Installer == null || Direct != null && Installer.IsValid && GogInstallerArchive.GetRevision(CreatePackage(Installer)) == Revision) &&
        (ProductTitle == null || ProductTitle.Length <= 512 && !ProductTitle.Any(char.IsControl)) && Enum.IsDefined(ArchiveFailure);

    internal GogInstallerPackage CreatePackage(GogPreparedInstaller installer) =>
        new GogPreparedInstallComponent(GameId, Platform, Revision, PayloadRevision,
            Parent: Direct is { IsDlc: true } direct ? direct.BaseProduct : null, Title: ProductTitle).CreatePackage(installer);

    internal string Path => Direct?.ResolvePath(this) ??
        GogInstallerArchive.GetQueuedStagingDirectory(GameId, Platform, Revision, JobId, Attempt);

    internal bool IsStillNeededBy(DownloadJob job) =>
        Direct != null ? job.ItemId == Direct.ItemId && job.Store == DownloadStore.Gog &&
            (job.State is not (DownloadState.Completed or DownloadState.Cancelled) || job.HasUnconfirmedGogInstallation) :
        job.KeepsPreparedGogSources && job.GogPlan!.Components.Any(component =>
            component.Staging is { } source && source.Owner == JobId && source.Attempt == Attempt &&
            source.Evidence == EvidenceId && component.Revision == Revision && component.Product == GameId &&
            component.Platform == Platform) ||
        job.Id == JobId && job.Store == DownloadStore.Gog &&
        (job.HasUnconfirmedGogInstallation || job.State is not (DownloadState.Completed or DownloadState.Cancelled) &&
            (job.GogPlan == null || !job.GogPlan.Components.Any(component =>
                component.Product == GameId && component.Platform == Platform && component.Revision == Revision &&
                component.Payload == PayloadRevision && component.Archive != null))) ||
        job.Id != JobId && job.Store == DownloadStore.Gog && job.PayloadReady &&
        job.State != DownloadState.Cancelled &&
        (job.State != DownloadState.Completed || job.PendingInstallation != null || job.Reason == DownloadReason.SavePending) &&
        // Only the standard path can be shared. Legacy jobs may omit the product or platform.
        Attempt == 0 && job.GogRecoveryAttempt == 0 &&
        (job.StoreGameId == null || job.StoreGameId == GameId) &&
        (job.Platform == null || job.Platform == Platform) &&
        (job.Revision.Length == 0 || job.Revision == Revision);

    internal static GogQueuedStagingRelease? Capture(GogInstallerPackage package, Guid jobId, int attempt,
        Guid? evidenceId, string payloadRevision, GogStagingArchiveProof? archive = null, DownloadSettings? settings = null,
        bool awaitingArchive = false)
    {
        var path = GogInstallerArchive.GetStagingDirectory(package, jobId, attempt);
        try
        {
            if (ReadEntryIdentity(path) == null)
                return null;
            using var directory = new DirectoryHandle(path, StoreDirectoryDeletionHelper.CaptureDirectory(path).Entry);
            if (GogStagingEvidence.ReadComplete(directory, package, payloadRevision, jobId) is not { } current ||
                evidenceId.HasValue && evidenceId != current.Evidence.Id ||
                archive != null && (archive.PackageRevision != current.Evidence.PackageRevision || archive.PayloadRevision != payloadRevision))
                return null;
            var source = archive != null && settings != null ? GogQueuedStagingArchive.Capture(archive, settings) : null;
            if (archive != null && source == null)
                return null;
            var release = new GogQueuedStagingRelease(jobId, package.GameId, GogInstallerArchive.GetPlatformName(package.Platform),
                current.Evidence.PackageRevision, payloadRevision, attempt, current.Evidence.Id, current.Stamp, source,
                StagingFileSystem: directory.ReadExtFileSystemBinding(),
                AwaitingArchive: awaitingArchive && settings != null ? GogArchiveTarget.Capture(settings) : null);
            return release.IsValid ? release : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal GogStagingCleanup Remove(DownloadSettings settings, Func<EntryIdentity, bool>? beginRemoval = null)
    {
        try
        {
            if (AwaitingArchive != null)
                return new(Path, GogStagingCleanupStatus.Protected, Protection: GogStagingProtection.ArchiveUnconfirmed);
            if (Direct != null)
            {
                if (!Direct.Published || !Direct.Verify())
                    return new(Path, GogStagingCleanupStatus.Protected);
                return GogInstallerStagingUse.ReleasePending(Path, RemoveVerified);
            }
            return RemoveVerified();
        }
        catch (GogArchiveVolumeException)
        {
            return new(Path, GogStagingCleanupStatus.Protected, Protection: GogStagingProtection.ArchiveUnavailable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(Path, GogStagingCleanupStatus.Protected, Protection: GogStagingProtection.ArchiveUnconfirmed);
        }

        GogStagingCleanup RemoveVerified() => GogStagingCleanup.RemoveDirectory(Path, evidenceId: EvidenceId,
            archive: Archive?.Open(settings, Revision, PayloadRevision), queueJobId: Direct == null ? JobId : null,
            approved: this, beginRemoval: beginRemoval);
    }

    internal GogQueuedStagingRelease? ConfirmArchive(DownloadSettings settings, Action<GogArchivePackageReceipt>? confirmed = null)
    {
        if (AwaitingArchive == null || AwaitingArchive != GogArchiveTarget.Capture(settings))
            return null;
        var job = new DownloadJob(JobId, Direct?.ItemId ?? JobId.ToString("N"), DownloadStore.Gog, DownloadKind.Update,
            Revision, false, false, false, DownloadState.Completed, PayloadReady: true, Platform: Platform,
            StoreGameId: GameId, PayloadRevision: PayloadRevision, ArchiveTarget: AwaitingArchive);
        var store = new GogArchiveManifestStore();
        var volume = GogArchiveVolume.Validate(settings);
        if (store.FindCompletedInstallationArchive(settings, volume, job, default) is not { } receipt)
            return null;
        var proof = store.CaptureCompletedStagingProof(settings, volume, receipt, PayloadRevision, default);
        var source = GogQueuedStagingArchive.Capture(proof, settings);
        if (source != null)
            confirmed?.Invoke(receipt);
        return source == null ? null : this with { Archive = source, AwaitingArchive = null, ArchiveFailure = DownloadReason.None };
    }
}

// Direct installations use the same release queue, but their source is inside an owned
// installation and their completion is confirmed by the durable library receipt.
internal sealed record GogDirectStagingSource(string ItemId, string BaseProduct, string Root, EntryIdentity Directory,
    string Leaf, StoreInstallationReceipt Installation, bool IsDlc, bool Published = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileSystem = null)
{
    internal bool IsValidFor(GogQueuedStagingRelease release) => DownloadQueueStore.IsIdentifier(ItemId) &&
        GogInstallService.IsArchiveProductId(BaseProduct) && Directory.IsDirectory && Installation?.IsValid == true &&
        Installation.Revision == release.Revision && IsDlc == (BaseProduct != release.GameId) &&
        Leaf != null && (Leaf == release.Revision || Leaf.StartsWith(release.Revision + ".pending-", StringComparison.Ordinal) &&
            int.TryParse(Leaf[(release.Revision.Length + 9)..], out var attempt) && attempt > 0) &&
        StoreInstallPathHelper.TryResolveStoredPath(Root, out _);

    internal string ResolvePath(GogQueuedStagingRelease release)
    {
        if (!StoreInstallPathHelper.TryResolveStoredPath(Root, out var root))
            throw new IOException("The direct installer source is unavailable.");
        var staging = System.IO.Path.Combine(root, ".retromind-gog-installers");
        if (IsDlc)
            staging = System.IO.Path.Combine(staging, "dlc");
        return System.IO.Path.Combine(staging, release.GameId, release.Platform, Leaf);
    }

    internal bool Matches(InstalledGameVersion? installed, GogQueuedStagingRelease release) =>
        installed is { Store: DownloadStore.Gog } && installed.ItemId == ItemId &&
        installed.StoreGameId == release.GameId && installed.Platform == release.Platform && installed.Receipt == Installation;

    internal bool Verify()
    {
        if (!StoreInstallPathHelper.TryResolveStoredPath(Root, out var root))
            return false;
        var current = StoreDirectoryDeletionHelper.CaptureDirectory(root);
        using var directory = new DirectoryHandle(root, current.Entry);
        var confirmed = FileSystem != null && directory.ReadExtFileSystemBinding() == FileSystem;
        if (FileSystem != null && !confirmed || !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(Directory, current.Entry, confirmed))
            return false;
        var owner = new MediaItem { Id = ItemId, CustomFields = new() { [CustomFieldKeyHelper.StoreGameId] = BaseProduct } };
        return GogInstallDirectorySafety.HasOwnershipMarker(root, owner) && !GogInstallDirectorySafety.IsIncomplete(root, owner);
    }
}

internal sealed record GogQueuedStagingArchive(GogArchiveTarget Target, string RelativePath, EntryIdentity Directory,
    IReadOnlyDictionary<string, FileStamp> Files, string? RelativeReceipt, FileStamp? Receipt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogStagingReceiptReplacement? Replacement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileSystem = null)
{
    internal bool IsValid => Target is { IsValid: true } && GogArchiveManifestStore.IsRelativeDirectory(RelativePath) &&
        Directory.IsDirectory && Files is { Count: > 0 } && Files.Values.Any(stamp => stamp.Size > 0) &&
        // A flat archive also includes its intentionally empty package marker.
        Files.All(file => IsFileName(file.Key) &&
            file.Value.Identity.IsRegularFile && file.Value.Size >= 0) &&
        (RelativeReceipt == null ? Receipt == null && Replacement == null : Receipt is { Identity.IsRegularFile: true } &&
            (Replacement == null || Replacement.IsValid) &&
            IsFileName(Path.GetFileName(RelativeReceipt)) &&
            GogArchiveManifestStore.IsRelativeDirectory(Path.GetDirectoryName(RelativeReceipt) is { Length: > 0 } parent ? parent : "."));

    private static bool IsFileName(string name) => name is { Length: > 0 and <= 255 } && name is not ("." or "..") &&
        name.IndexOfAny(['/', '\\']) < 0 && !name.Any(char.IsControl);

    internal static GogQueuedStagingArchive? Capture(GogStagingArchiveProof proof, DownloadSettings settings)
    {
        if (proof.Volume is not { } volume)
            return null;
        using var root = new DirectoryHandle(volume.Root, StoreDirectoryDeletionHelper.CaptureDirectory(volume.Root).Entry);
        volume.VerifyPath(volume.Root);
        var source = new GogQueuedStagingArchive(GogArchiveTarget.Capture(settings), Path.GetRelativePath(volume.Root, proof.Path),
            proof.Directory, proof.Files, proof.ReceiptPath == null ? null : Path.GetRelativePath(volume.Root, proof.ReceiptPath), proof.Receipt,
            FileSystem: root.ReadExtFileSystemBinding());
        return source.IsValid ? source : null;
    }

    internal GogStagingArchiveProof Open(DownloadSettings settings, string revision, string payloadRevision)
    {
        if (Target != GogArchiveTarget.Capture(settings))
            throw new IOException("The GOG archive target changed.");
        var volume = GogArchiveVolume.Validate(settings);
        var source = Path.Combine(volume.Root, RelativePath);
        var receiptPath = RelativeReceipt == null ? null : Path.Combine(volume.Root, RelativeReceipt);
        if (FileSystem == null && volume.MountId == Directory.MountId)
            return new(source, Directory, revision, payloadRevision, Files, volume, receiptPath, Receipt, Replacement);
        using var root = new DirectoryHandle(volume.Root, StoreDirectoryDeletionHelper.CaptureDirectory(volume.Root).Entry);
        if (FileSystem != null && root.ReadExtFileSystemBinding() != FileSystem)
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeDifferent);
        if (volume.MountId == Directory.MountId)
            return new(source, Directory, revision, payloadRevision, Files, volume, receiptPath, Receipt, Replacement);
        if (volume.ArchiveId == null || FileSystem == null || root.ReadExtFileSystemBinding() != FileSystem ||
            ReadEntryIdentity(source) is not { } current ||
            !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(Directory, current, allowMountChange: true))
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeDifferent);
        FileStamp Rebind(FileStamp stamp) => stamp with { Identity = stamp.Identity with { MountId = current.MountId } };
        return new(source, current, revision, payloadRevision, Files.ToDictionary(file => file.Key, file => Rebind(file.Value), StringComparer.Ordinal),
            volume, receiptPath, Receipt is { } receipt ? Rebind(receipt) : null,
            Replacement == null ? null : Replacement with { Prepared = Rebind(Replacement.Prepared) });
    }
}

// Only the already-synchronized temporary inode prepared by our receipt writer may replace the pinned receipt.
// The rename changes ctime. All other metadata and the exact serialized receipt bytes must match.
internal sealed record GogStagingReceiptReplacement(FileStamp Prepared, string Sha256)
{
    internal bool IsValid => Prepared.Identity.IsRegularFile && Prepared.Size is > 0 and <= GogArchiveManifestStore.MaxReceiptBytes &&
        GogInstallerFingerprint.IsDigest(Sha256);

    internal bool Matches(FileStamp actual) =>
        actual with { ChangeSeconds = Prepared.ChangeSeconds, ChangeNanoseconds = Prepared.ChangeNanoseconds } == Prepared;
}

internal sealed record GogStagingReceiptWrite(GogArchiveTarget Target, string RelativePath, DirectoryHandle Directory,
    FileStamp Previous, FileStamp Prepared, byte[] Bytes);
