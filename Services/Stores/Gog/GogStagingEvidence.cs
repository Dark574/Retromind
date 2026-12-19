using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Retromind.Helpers;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

// Payload receipts identify content. This separate receipt records which filesystem objects we may remove.
internal sealed record GogStagingEvidence(int Version, Guid Id, EntryIdentity Directory, string PackageRevision,
    string? PayloadRevision, Dictionary<string, FileStamp> Parts, FileStamp? PayloadReceipt = null,
    FileStamp? ArchiveReservation = null, Dictionary<string, FileStamp>? Transfers = null, Guid? QueueJobId = null)
{
    internal const string Name = ".retromind-gog-staging-v1.json";

    internal static GogStagingEvidence Begin(DirectoryHandle directory, string revision, Guid? queueJobId = null) =>
        new(1, Guid.NewGuid(), directory.Identity, revision, null, new(StringComparer.Ordinal), QueueJobId: queueJobId);

    internal static (GogStagingEvidence Evidence, FileStamp Stamp)? Read(DirectoryHandle directory, string? confirmedFileSystem = null)
    {
        if (directory.ObserveFile(Name) is not { Size: > 0 and <= 262144 } stamp)
            return null;
        using var stream = directory.OpenRegularFile(Name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
        try
        {
            var value = JsonSerializer.Deserialize<GogStagingEvidence>(stream);
            if (value is { Parts: not null } && value.Directory != directory.Identity && confirmedFileSystem != null &&
                directory.ReadExtFileSystemBinding() == confirmedFileSystem &&
                value.Parts.Values.All(part => part.Identity.MountId == value.Directory.MountId) &&
                (value.Transfers == null || value.Transfers.Values.All(part => part.Identity.MountId == value.Directory.MountId)) &&
                GogArchiveRecordedFileStamp.MatchesArchiveIdentity(value.Directory, directory.Identity, allowMountChange: true))
            {
                // A release pins this exact filesystem and directory. Rebind only the mount
                // number; all device, inode, timestamp, size and mode checks remain exact.
                FileStamp Rebind(FileStamp part) => part.Identity.MountId == value.Directory.MountId
                    ? part with { Identity = part.Identity with { MountId = directory.Identity.MountId } } : part;
                value = value with
                {
                    Directory = directory.Identity,
                    Parts = value.Parts.ToDictionary(part => part.Key, part => Rebind(part.Value), StringComparer.Ordinal),
                    PayloadReceipt = value.PayloadReceipt is { } receipt ? Rebind(receipt) : null,
                    ArchiveReservation = value.ArchiveReservation is { } marker ? Rebind(marker) : null,
                    Transfers = value.Transfers?.ToDictionary(part => part.Key, part => Rebind(part.Value), StringComparer.Ordinal)
                };
            }
            return value is { Version: 1, Parts: not null } && value.Id != Guid.Empty &&
                value.Directory == directory.Identity && IsRevision(value.PackageRevision) &&
                (value.PayloadRevision == null || IsRevision(value.PayloadRevision)) &&
                value.Parts.All(part => part.Key.Length > 0 && part.Key != Name &&
                    part.Key != GogInstallerPayload.ArchiveRetryName && part.Key.IndexOfAny(['/', '\\', '\0']) < 0 &&
                    part.Key is not ("." or "..") && part.Value.Identity.IsRegularFile &&
                    part.Value.Identity.MountId == directory.Identity.MountId && part.Value.Size > 0) &&
                (value.Transfers == null || value.Transfers.All(part => part.Key.IndexOfAny(['/', '\\', '\0']) < 0 &&
                    part.Value.Identity.IsRegularFile && part.Value.Identity.MountId == directory.Identity.MountId)) &&
                directory.ObserveOpenedFile(stream) == stamp && directory.ObserveFile(Name) == stamp
                    ? (value, stamp) : null;
        }
        catch (JsonException) { return null; }
    }

    internal static Guid? ReadId(string path, GogInstallerPackage package, string? payloadRevision = null, Guid? queueJobId = null)
    {
        try
        {
            if (ReadEntryIdentity(path) == null)
                return null;
            using var directory = new DirectoryHandle(path, StoreDirectoryDeletionHelper.CaptureDirectory(path).Entry);
            return ReadComplete(directory, package, payloadRevision, queueJobId)?.Evidence.Id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static (GogStagingEvidence Evidence, FileStamp Stamp)? ReadComplete(DirectoryHandle directory,
        GogInstallerPackage package, string? payloadRevision, Guid? queueJobId)
    {
        var stored = Read(directory);
        return stored is { Evidence: { PayloadRevision: not null } evidence } &&
            (payloadRevision == null || evidence.PayloadRevision == payloadRevision) &&
            evidence.QueueJobId == queueJobId && evidence.Transfers is not { Count: > 0 } &&
            evidence.MatchesPackage(package) && evidence.Parts.Count == package.Files.Count &&
            evidence.MatchesParts(directory) ? stored : null;
    }

    internal bool MatchesPackage(GogInstallerPackage package)
    {
        if (PackageRevision != GogInstallerArchive.GetRevision(package))
            return false;
        var names = GogInstallerArchive.GetSafeFileNames(package);
        return Parts.Keys.All(names.Contains) && (Transfers == null ||
            Transfers.Keys.All(name => names.Any(part => name == part + ".part" || name == part + ".part.identity")));
    }

    internal bool MatchesParts(DirectoryHandle directory) =>
        Directory == directory.Identity && Parts.All(part => directory.ObserveFile(part.Key) == part.Value) &&
        (Transfers == null || Transfers.All(part => directory.ObserveFile(part.Key) == part.Value));

    internal static void RequireUnchanged(DirectoryHandle directory, GogStagingEvidence? evidence, string name, FileStamp? actual)
    {
        if (actual != null && (evidence == null || !evidence.Parts.TryGetValue(name, out var expected) ||
            actual != expected || directory.ObserveFile(name) != expected))
            throw Protected();
    }

    internal FileStamp Save(StoreDirectoryDeletionHelper.DirectoryIdentity path, DirectoryHandle directory, FileStamp? prior,
        Action<GogArchivePublicationStep, string>? checkpoint)
    {
        path.Verify();
        if (!MatchesParts(directory) || directory.ObserveFile(Name) != prior)
            throw Protected();

        try
        {
            var published = WriteRecord(path, directory, Name, prior, this, beforePublish: () =>
            {
                if (!MatchesParts(directory))
                    throw Protected();
            }, syncFile: (stream, target) => GogArchivePublication.FlushFile(stream, target, (_, name) =>
                checkpoint?.Invoke(GogArchivePublicationStep.SyncStagingEvidenceFile, name)));
            GogArchivePublication.FlushDirectories(path.Path, directory.Identity, CancellationToken.None, (_, name) =>
                checkpoint?.Invoke(GogArchivePublicationStep.SyncStagingEvidenceDirectory, name),
                requirePersistent: false);
            path.Verify();
            if (directory.ObserveFile(Name) != published || !MatchesParts(directory))
                throw Protected();
            return published;
        }
        catch (IOException ex) when (ex is not GogArchivePublicationDeferred)
        {
            throw Protected();
        }
    }

    internal static FileStamp WriteRecord<T>(StoreDirectoryDeletionHelper.DirectoryIdentity path, DirectoryHandle directory,
        string name, FileStamp? prior, T metadata, Action? beforePublish = null, Action<FileStream, string>? syncFile = null)
    {
        var temporary = ".retromind-gog-staging-" + Guid.NewGuid().ToString("N") + ".tmp";
        EntryIdentity? created = null;
        try
        {
            path.Verify();
            using (var stream = directory.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var entry))
            {
                created = entry;
                JsonSerializer.Serialize(stream, metadata);
                var target = Path.Combine(path.Path, name);
                if (syncFile != null)
                    syncFile(stream, target);
                else
                    GogArchivePublication.FlushFile(stream, target, null);
            }
            path.Verify();
            beforePublish?.Invoke();
            if (directory.ObserveFile(name) != prior)
                throw Protected();
            if (prior is { } previous)
                directory.Replace(temporary, created.Value, name, previous.Identity);
            else
                directory.PublishNew(temporary, created.Value, name);
            if (directory.ObserveFile(name) is not { } stored || stored.Identity != created)
                throw Protected();
            return stored;
        }
        finally
        {
            if (created is { } entry)
            {
                try { directory.RemoveTemporary(temporary, entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal static GogArchivePublicationDeferred Protected() => new(DownloadReason.GogArchiveStagingProtected);

    private static bool IsRevision(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
