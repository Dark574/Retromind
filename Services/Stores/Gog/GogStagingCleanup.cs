using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Helpers;
using Retromind.Services.Stores;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

internal enum GogStagingCleanupStatus { Removed, Missing, Retained, Deferred, Incomplete, Protected }
internal enum GogStagingProtection
{
    None, DownloadFilesUnconfirmed, ArchiveReceiptChanged, ArchiveUnavailable, ArchiveUnconfirmed, Io, ArchiveFilesUnconfirmed
}

internal sealed record GogStagingCleanup(string Path, GogStagingCleanupStatus Status, string? Error = null,
    GogStagingProtection Protection = GogStagingProtection.None)
{
    internal static GogStagingCleanup RemoveDirectory(string path, GogInstallerPackage? package = null,
        Guid? evidenceId = null, GogStagingArchiveProof? archive = null, Guid? queueJobId = null,
        GogQueuedStagingRelease? approved = null, FileStamp? evidenceStamp = null,
        Func<EntryIdentity, bool>? beginRemoval = null)
    {
        try
        {
            if (StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path))
                return new(path, GogStagingCleanupStatus.Protected);
            if (ReadEntryIdentity(path) == null)
            {
                if (approved != null && (ReadEntryIdentity(System.IO.Path.GetDirectoryName(path)!) is not { IsDirectory: true } parent ||
                    parent.MountId != approved.EvidenceStamp.Identity.MountId ||
                    parent.DeviceMajor != approved.EvidenceStamp.Identity.DeviceMajor || parent.DeviceMinor != approved.EvidenceStamp.Identity.DeviceMinor))
                    return new(path, GogStagingCleanupStatus.Protected, Protection: GogStagingProtection.DownloadFilesUnconfirmed);
                return new(path, GogStagingCleanupStatus.Missing);
            }
            var identity = StoreDirectoryDeletionHelper.CaptureDirectory(path);
            using var directory = new DirectoryHandle(path, identity.Entry);
            var remounted = approved?.StagingFileSystem is { } binding && directory.ReadExtFileSystemBinding() == binding;
            if (approved?.StagingFileSystem != null && !remounted)
                return new(path, GogStagingCleanupStatus.Protected);
            var resumed = approved?.RemovalDirectory != null;
            if (resumed && !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(approved!.RemovalDirectory!.Value, directory.Identity, remounted))
                return new(path, GogStagingCleanupStatus.Protected);
            using var archiveUse = GogArchiveManifestStore.HoldArchiveInstallerUse(archive?.Volume);
            archive = archive?.ConfirmReplacement(archiveUse != null);
            if (archive == null && directory.ReadEntry(GogInstallerPayload.ArchiveRetryName, out _) != null)
                return new(path, GogStagingCleanupStatus.Retained);
            // Evidence is removed last. A durable removal checkpoint permits finishing an empty
            // directory if the process stopped after unlinking that evidence.
            if (resumed && directory.ReadEntry(GogStagingEvidence.Name, out _) == null)
                return RemoveEmptyDirectory();
            if (GogStagingEvidence.Read(directory, remounted ? approved!.StagingFileSystem : null) is not { } stored ||
                evidenceId.HasValue && stored.Evidence.Id != evidenceId ||
                evidenceStamp.HasValue && stored.Stamp != evidenceStamp ||
                stored.Evidence.QueueJobId != queueJobId ||
                stored.Evidence.PayloadRevision == null || stored.Evidence.Transfers is { Count: > 0 } ||
                !MatchesApproval(stored.Evidence, stored.Stamp) ||
                archive != null && (stored.Evidence.PayloadRevision != archive.PayloadRevision ||
                    stored.Evidence.PackageRevision != archive.PackageRevision))
                return new(path, GogStagingCleanupStatus.Protected);

            var removalOrder = package == null ? stored.Evidence.Parts.Keys.ToList() : GogInstallerArchive.GetSafeFileNames(package).ToList();
            var remaining = new Dictionary<string, FileStamp>(stored.Evidence.Parts, StringComparer.Ordinal);
            var payloadName = System.IO.Path.GetFileName(GogInstallerPayload.ReceiptPath(path, stored.Evidence.PackageRevision));
            if (stored.Evidence.PayloadReceipt is { } local)
            {
                remaining.Add(payloadName, local);
                removalOrder.Add(payloadName);
            }
            remaining.Add(GogStagingEvidence.Name, stored.Stamp);
            if (stored.Evidence.ArchiveReservation is { } reservation)
            {
                if (archive == null || (!(resumed && directory.ReadEntry(GogInstallerPayload.ArchiveRetryName, out _) == null) &&
                    GogInstallerPayload.ReadArchiveRetryRevision(path) != archive.PayloadRevision))
                    return new(path, GogStagingCleanupStatus.Protected);
                remaining.Add(GogInstallerPayload.ArchiveRetryName, reservation);
                removalOrder.Add(GogInstallerPayload.ArchiveRetryName);
            }
            removalOrder.Add(GogStagingEvidence.Name);
            if (resumed)
            {
                foreach (var name in removalOrder.Where(name => name != GogStagingEvidence.Name &&
                    directory.ReadEntry(name, out _) == null).ToArray())
                {
                    remaining.Remove(name);
                    removalOrder.Remove(name);
                }
            }

            var opened = new Dictionary<string, FileStream>(StringComparer.Ordinal);
            try
            {
                if (!Current())
                    return new(path, GogStagingCleanupStatus.Protected);
                foreach (var (name, stamp) in remaining)
                    opened.Add(name, directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, stamp.Identity, out _));
                // A failed sync can leave a newly renamed receipt readable. Confirm that exact proof before unlinking.
                GogArchivePublication.FlushFile(opened[GogStagingEvidence.Name], System.IO.Path.Combine(path, GogStagingEvidence.Name), null);
                directory.Flush();
                if (!resumed && beginRemoval != null && !beginRemoval(directory.Identity))
                    return new(path, GogStagingCleanupStatus.Incomplete, Protection: GogStagingProtection.Io);
                foreach (var name in removalOrder)
                {
                    if (!Current() || remaining.Any(part => directory.ObserveOpenedFile(opened[part.Key]) != part.Value))
                        return new(path, GogStagingCleanupStatus.Protected);
                    var stamp = remaining[name];
                    var removed = directory.RemoveVerifiedFile(name, stamp);
                    if (removed is VerifiedFileRemoval.AccessDenied or VerifiedFileRemoval.Busy or VerifiedFileRemoval.Failed)
                        return new(path, GogStagingCleanupStatus.Incomplete, Protection: GogStagingProtection.Io);
                    if (removed != VerifiedFileRemoval.Removed || !directory.WasUnlinked(opened[name], stamp.Identity))
                        return new(path, GogStagingCleanupStatus.Protected);
                    remaining.Remove(name);
                }
            }
            finally
            {
                foreach (var stream in opened.Values)
                    stream.Dispose();
            }

            if (!Current())
                return new(path, GogStagingCleanupStatus.Protected);
            return RemoveEmptyDirectory();

            GogStagingCleanup RemoveEmptyDirectory()
            {
                identity.Verify();
                archive?.Verify();
                if (directory.EnumerateNames().Any())
                    return new(path, GogStagingCleanupStatus.Protected);
                directory.Flush();
                var parentPath = StoreDirectoryDeletionHelper.CaptureDirectory(System.IO.Path.GetDirectoryName(identity.Path)!);
                using var parent = new DirectoryHandle(parentPath.Path, parentPath.Entry);
                parentPath.Verify();
                if (parent.Identity.MountId != directory.Identity.MountId)
                    return new(path, GogStagingCleanupStatus.Protected);
                parent.RemoveEmptyChildDirectory(System.IO.Path.GetFileName(identity.Path), identity.Entry);
                parent.Flush();
                if (ReadEntryIdentity(path) != null)
                    return new(path, GogStagingCleanupStatus.Protected);
                return new(path, GogStagingCleanupStatus.Removed);
            }

            bool Current()
            {
                identity.Verify();
                archive?.Verify();
                return directory.EnumerateNames().ToHashSet(StringComparer.Ordinal).SetEquals(remaining.Keys) &&
                    remaining.All(part => directory.ObserveFile(part.Key) == part.Value);
            }

            bool MatchesApproval(GogStagingEvidence evidence, FileStamp stamp) => approved != null
                ? new GogArchiveRecordedFileStamp(approved.EvidenceStamp, true).MatchesArchiveObservation(stamp, remounted) &&
                    approved.Revision == evidence.PackageRevision &&
                    approved.PayloadRevision == evidence.PayloadRevision && evidence.Parts.Count != 0
                : package != null && evidence.MatchesPackage(package) &&
                    evidence.Parts.Count == GogInstallerArchive.GetSafeFileNames(package).Length;
        }
        catch (GogStagingArchiveChanged ex)
        {
            return new(path, GogStagingCleanupStatus.Incomplete, ex.Message, ex.Protection);
        }
        catch (GogArchiveVolumeException ex)
        {
            return new(path, GogStagingCleanupStatus.Incomplete, ex.Message, GogStagingProtection.ArchiveUnavailable);
        }
        catch (GogArchivePublicationDeferred ex)
        {
            return new(path, GogStagingCleanupStatus.Deferred, ex.Message, GogStagingProtection.ArchiveUnconfirmed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(path, GogStagingCleanupStatus.Incomplete, ex.Message, GogStagingProtection.Io);
        }
    }
}
