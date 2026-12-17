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
    GogQueuedStagingArchive? Archive)
{
    internal bool IsValid => JobId != Guid.Empty && EvidenceId != Guid.Empty &&
        GogInstallService.IsArchiveProductId(GameId) && Platform is "linux" or "windows" && Attempt >= 0 &&
        GogArchiveInstallCompletion.IsDigest(Revision) && GogArchiveInstallCompletion.IsDigest(PayloadRevision) &&
        EvidenceStamp.Identity.IsRegularFile && EvidenceStamp.Size is > 0 and <= 262144 &&
        (Archive == null || Archive.IsValid);

    internal string Path => GogInstallerArchive.GetQueuedStagingDirectory(GameId, Platform, Revision, JobId, Attempt);

    internal bool IsStillNeededBy(DownloadJob job) =>
        job.KeepsPreparedGogSources && job.GogPlan!.Components.Any(component =>
            component.Staging is { } source && source.Owner == JobId && source.Attempt == Attempt &&
            source.Evidence == EvidenceId && component.Revision == Revision && component.Product == GameId &&
            component.Platform == Platform) ||
        job.Id != JobId && job.Store == DownloadStore.Gog && job.PayloadReady &&
        job.State != DownloadState.Cancelled &&
        (job.State != DownloadState.Completed || job.PendingInstallation != null || job.Reason == DownloadReason.SavePending) &&
        // Only the standard path can be shared. Legacy jobs may omit the product or platform.
        Attempt == 0 && job.GogRecoveryAttempt == 0 &&
        (job.StoreGameId == null || job.StoreGameId == GameId) &&
        (job.Platform == null || job.Platform == Platform) &&
        (job.Revision.Length == 0 || job.Revision == Revision);

    internal static GogQueuedStagingRelease? Capture(GogInstallerPackage package, Guid jobId, int attempt,
        Guid? evidenceId, string payloadRevision, GogStagingArchiveProof? archive = null, DownloadSettings? settings = null)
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
                current.Evidence.PackageRevision, payloadRevision, attempt, current.Evidence.Id, current.Stamp, source);
            return release.IsValid ? release : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal GogStagingCleanup Remove(DownloadSettings settings)
    {
        try
        {
            return GogStagingCleanup.RemoveDirectory(Path, evidenceId: EvidenceId,
                archive: Archive?.Open(settings, Revision, PayloadRevision), queueJobId: JobId, approved: this);
        }
        catch (GogArchiveVolumeException)
        {
            return new(Path, GogStagingCleanupStatus.Protected, Protection: GogStagingProtection.ArchiveUnavailable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(Path, GogStagingCleanupStatus.Protected, Protection: GogStagingProtection.ArchiveUnconfirmed);
        }
    }
}

internal sealed record GogQueuedStagingArchive(GogArchiveTarget Target, string RelativePath, EntryIdentity Directory,
    IReadOnlyDictionary<string, FileStamp> Files, string? RelativeReceipt, FileStamp? Receipt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogStagingReceiptReplacement? Replacement = null)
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
        var source = new GogQueuedStagingArchive(GogArchiveTarget.Capture(settings), Path.GetRelativePath(volume.Root, proof.Path),
            proof.Directory, proof.Files, proof.ReceiptPath == null ? null : Path.GetRelativePath(volume.Root, proof.ReceiptPath), proof.Receipt);
        return source.IsValid ? source : null;
    }

    internal GogStagingArchiveProof Open(DownloadSettings settings, string revision, string payloadRevision)
    {
        if (Target != GogArchiveTarget.Capture(settings))
            throw new IOException("The GOG archive target changed.");
        var volume = GogArchiveVolume.Validate(settings);
        return new(Path.Combine(volume.Root, RelativePath), Directory, revision, payloadRevision, Files, volume,
            RelativeReceipt == null ? null : Path.Combine(volume.Root, RelativeReceipt), Receipt, Replacement);
    }
}

// Only the already-synchronized temporary inode prepared by our receipt writer may replace the pinned receipt.
// The rename changes ctime. All other metadata and the exact serialized receipt bytes must match.
internal sealed record GogStagingReceiptReplacement(FileStamp Prepared, string Sha256)
{
    internal bool IsValid => Prepared.Identity.IsRegularFile && Prepared.Size is > 0 and <= GogArchiveManifestStore.MaxReceiptBytes &&
        GogArchiveInstallCompletion.IsDigest(Sha256);

    internal bool Matches(FileStamp actual) =>
        actual with { ChangeSeconds = Prepared.ChangeSeconds, ChangeNanoseconds = Prepared.ChangeNanoseconds } == Prepared;
}

internal sealed record GogStagingReceiptWrite(GogArchiveTarget Target, string RelativePath, DirectoryHandle Directory,
    FileStamp Previous, FileStamp Prepared, byte[] Bytes);
