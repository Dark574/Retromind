using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.ArchiveRemoval;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore(Action<GogArchiveManifestCheckpoint, string>? checkpoint = null,
    GogArchiveCheckStore? checks = null, Func<string, string, bool>? installerDirectoryInUse = null,
    Func<ArchivePackageKey, IReadOnlyCollection<DownloadJob>, GogArchivePackageReceipt?, ArchiveRemovalPlan?, IDisposable?>? reserveCleanup = null,
    Func<ArchivePackageKey, ArchiveUse>? archiveUse = null, Func<ArchiveRemovalPlan, bool>? finishRemoval = null)
{
    private const int MaxManifestBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    internal Task<GogArchiveManifestSnapshot> LoadAsync(DownloadSettings selection, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            try
            {
                using var archive = Open(selection);
                return Read(archive);
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                return new GogArchiveManifestSnapshot(StatusFor(ex));
            }
        }, ct);

    internal Task<GogArchiveManifestWriteResult> SaveAsync(DownloadSettings selection,
        GogArchiveManifestSnapshot expected, GogArchiveAssignment assignment) =>
        Task.Run(() => Change(selection, expected, assignment.ProductId, assignment, restore: false));

    internal Task<GogArchiveManifestWriteResult> ChangeFolderAsync(DownloadSettings selection,
        GogArchiveManifestSnapshot expected, GogArchiveAssignment assignment) =>
        Task.Run(() => Change(selection, expected, assignment.ProductId, assignment, restore: false, changeFolder: true));

    internal static GogArchiveAssignment WithFolder(GogArchiveAssignment entry, string folder) => entry with
    {
        RelativePath = folder,
        InstallerSets = entry.BoundInstallers.Where(reference => ContainsDirectory(folder, reference.Directory)).ToImmutableArray()
    };

    internal Task<GogArchiveManifestWriteResult> RemoveAsync(DownloadSettings selection,
        GogArchiveManifestSnapshot expected, string productId) =>
        Task.Run(() => Change(selection, expected, productId, assignment: null, restore: false));

    internal Task<GogArchiveManifestWriteResult> RestoreAsync(DownloadSettings selection,
        GogArchiveManifestSnapshot expected, LinuxFileSystemHelper.FileStamp? previous = null) =>
        Task.Run(() => Change(selection, expected, productId: null, assignment: null, restore: true, previous: previous));

    internal Task<LinuxFileSystemHelper.FileStamp?> ReadPreviousManifestAsync(DownloadSettings selection,
        GogArchiveManifestSnapshot expected) => Task.Run<LinuxFileSystemHelper.FileStamp?>(() =>
    {
        try
        {
            using var archive = Open(selection);
            return IsSameArchive(archive, expected) && SameSnapshot(Read(archive), expected)
                ? ReadPreviousManifest(archive) : null;
        }
        catch (Exception ex) when (IsFileError(ex)) { return null; }
    });

    private static LinuxFileSystemHelper.FileStamp? ReadPreviousManifest(Archive archive)
    {
        try
        {
            return archive.Directory.ObserveFile(GogArchiveManifest.BackupName) is { } stamp &&
                ReadDocument(archive, GogArchiveManifest.BackupName).Status == GogArchiveManifestStatus.Ready &&
                archive.Directory.ObserveFile(GogArchiveManifest.BackupName) == stamp ? stamp : null;
        }
        catch (Exception ex) when (IsFileError(ex)) { return null; }
    }

    internal Task<string?> ResolveAssignmentFolderAsync(DownloadSettings selection,
        GogArchiveManifestSnapshot expected, string productId, CancellationToken ct) => Task.Run(() =>
    {
        try
        {
            using var archive = Open(selection);
            if (!IsSameArchive(archive, expected) || !SameSnapshot(Read(archive), expected) ||
                expected.Assignments.FirstOrDefault(entry => entry.ProductId == productId) is not { } assignment ||
                archive.FindDirectory(assignment.RelativePath) == null)
                return null;
            return Path.GetFullPath(assignment.RelativePath, archive.Root);
        }
        catch (Exception ex) when (IsFileError(ex)) { return null; }
    }, ct);

    internal Task<GogArchiveManifestWriteResult> AddImportAssignmentsAsync(DownloadSettings selection,
        GogArchiveManifestSnapshot expected, IReadOnlyList<GogArchiveImportChoice> choices,
        Func<bool> isAccountCurrent, CancellationToken ct)
    {
        var entries = choices.ToArray();
        return Task.Run(() => Change(selection, expected, productId: null, assignment: null, restore: false,
            import: entries, isAccountCurrent: isAccountCurrent, ct: ct), ct);
    }

    private GogArchiveManifestWriteResult Change(DownloadSettings selection, GogArchiveManifestSnapshot expected,
        string? productId, GogArchiveAssignment? assignment, bool restore,
        GogArchiveImportChoice[]? import = null, Func<bool>? isAccountCurrent = null, CancellationToken ct = default,
        ImportIgnoreChange? ignore = null, bool changeFolder = false, LinuxFileSystemHelper.FileStamp? previous = null)
    {
        // Check before taking the lease to avoid creating coordination files on a newly selected archive.
        if (restore ? expected.Status != GogArchiveManifestStatus.Recoverable &&
            !(expected.Status == GogArchiveManifestStatus.Ready && previous != null) :
            expected.Status is not (GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing))
            return new(GogArchiveManifestWriteStatus.Blocked);

        var primaryPublished = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (isAccountCurrent?.Invoke() == false)
                return new(GogArchiveManifestWriteStatus.Stale);
            using var archive = Open(selection);
            if (archive.Directory.Identity != expected.DirectoryIdentity || archive.Id != expected.ArchiveId ||
                !FileSystemPathIdentity.Equals(archive.Root, expected.Root))
                return new(GogArchiveManifestWriteStatus.Stale);

            using var lease = archive.TryLease();
            if (lease == null)
                return new(GogArchiveManifestWriteStatus.Busy);

            var current = Read(archive);
            if (!SameSnapshot(current, expected))
                return new(GogArchiveManifestWriteStatus.Stale, current);
            // The assignment is part of an interrupted automatic removal's
            // authority. Do not detach it while the receipt owns captured files.
            // Only inspect the receipt inventory when a private workspace exists.
            if (archive.Directory.EnumerateNames().Any(name => name.StartsWith(".retromind-removal-", StringComparison.Ordinal)))
            {
                var active = ReadOverview(archive, ct, checkMissingReceipts: false);
                if (active.Issues.Count != 0 || active.Receipts.Any(r => r.Cleanup?.Workspace != null))
                    return new(GogArchiveManifestWriteStatus.Blocked, current);
            }
            // An ignore-only first write uses the complete preview's receipt discovery.
            // Revalidate the chosen files and their receipt directories without rescanning the archive.
            if (current.Status == GogArchiveManifestStatus.Missing && (ignore == null
                ? HasOrphanedArchiveReceipts(archive, ct) : ignore.Preview?.CanInitializeIgnoreManifest != true))
                return new(GogArchiveManifestWriteStatus.Blocked, current);

            GogArchiveManifest next;
            LinuxFileSystemHelper.EntryIdentity? assignedDirectory = null;
            if (restore)
            {
                if (previous is { } reviewed)
                {
                    if (archive.Directory.ObserveFile(GogArchiveManifest.BackupName) != reviewed ||
                        ReadDocument(archive, GogArchiveManifest.BackupName).Document is not { } validated ||
                        archive.Directory.ObserveFile(GogArchiveManifest.BackupName) != reviewed)
                        return new(GogArchiveManifestWriteStatus.Stale, current);
                    next = validated;
                }
                else
                    next = current.Document!;
            }
            else if (ignore != null)
            {
                var change = ApplyIgnoreChange(archive, current, ignore, ct);
                if (change.Entries.IsDefault)
                    return new(change.Status, current);
                next = WithAssignments(current, archive.Id, current.Assignments) with
                {
                    IgnoredImports = change.Entries.IsEmpty ? default : change.Entries
                };
            }
            else if (import != null)
            {
                var entries = ApplyImportChoices(current, import);
                if (entries.IsDefault)
                    return new(GogArchiveManifestWriteStatus.InvalidAssignment);
                if (!ImportDirectoriesCurrent())
                    return new(GogArchiveManifestWriteStatus.Stale);
                next = WithAssignments(current, archive.Id, entries);
                if (Validate(archive, next) != GogArchiveManifestStatus.Ready)
                    return new(GogArchiveManifestWriteStatus.InvalidAssignment);
            }
            else
            {
                if (assignment == null && !current.Assignments.Any(item => item.ProductId == productId))
                    return new(GogArchiveManifestWriteStatus.InvalidAssignment);
                if (assignment != null)
                {
                    if (!IsAssignment(assignment))
                        return new(GogArchiveManifestWriteStatus.InvalidAssignment);
                    assignedDirectory = archive.FindDirectory(assignment.RelativePath);
                    if (assignedDirectory == null)
                        return new(GogArchiveManifestWriteStatus.InvalidAssignment);
                }

                var entries = current.Assignments.Where(item => item.ProductId != productId);
                if (assignment != null)
                {
                    var existing = current.Assignments.FirstOrDefault(item => item.ProductId == assignment.ProductId);
                    if (changeFolder)
                    {
                        if (existing == null)
                            return new(GogArchiveManifestWriteStatus.InvalidAssignment);
                        assignment = WithFolder(existing, assignment.RelativePath);
                    }
                    else if (existing != null && !existing.BoundInstallers.IsEmpty)
                    {
                        if (existing.RelativePath != assignment.RelativePath)
                            return new(GogArchiveManifestWriteStatus.InvalidAssignment);
                        assignment = assignment with { InstallerSets = existing.InstallerSets, DirectoryWide = existing.DirectoryWide };
                    }
                    entries = entries.Append(assignment);
                }
                next = WithAssignments(current, archive.Id,
                    entries.OrderBy(item => item.ProductId, StringComparer.Ordinal).ToImmutableArray());
                if (Validate(archive, next) != GogArchiveManifestStatus.Ready)
                    return new(GogArchiveManifestWriteStatus.InvalidAssignment);
                if (current.Document != null && current.Assignments.SequenceEqual(next.Assignments))
                {
                    primaryPublished = true;
                    var visibleStamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
                    if (visibleStamp == null || visibleStamp.Value.Identity != current.PrimaryIdentity)
                        return new(GogArchiveManifestWriteStatus.Stale);
                    SynchronizeExistingMetadata(archive.Directory, GogArchiveManifest.FileName, visibleStamp.Value);
                    archive.VerifyLease();
                    if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != visibleStamp || !SameSnapshot(Read(archive), current))
                        return new(GogArchiveManifestWriteStatus.Stale);
                    return new(GogArchiveManifestWriteStatus.Saved, current);
                }
            }

            if (archive.Directory.ObserveFile(SuppressionsFile) != null)
                next = next with { SuppressionsRequired = true };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(next, JsonOptions);
            if (bytes.Length > MaxManifestBytes)
                return new(GogArchiveManifestWriteStatus.InvalidAssignment);
            archive.VerifyLease();
            archive.Directory.Flush();

            if (!restore && current.Document != null)
            {
                // Commit the previous valid document before replacing the primary. An unsafe backup
                // path or failed backup synchronization blocks the primary write.
                var backup = archive.Directory.ReadRegularFile(GogArchiveManifest.BackupName);
                if (backup != null && ReadDocument(archive, GogArchiveManifest.BackupName).Status is
                    GogArchiveManifestStatus.UnsupportedVersion or GogArchiveManifestStatus.ArchiveMismatch)
                    return new(GogArchiveManifestWriteStatus.Blocked);
                Write(archive, GogArchiveManifest.BackupName, backup,
                    JsonSerializer.SerializeToUtf8Bytes(current.Document, JsonOptions), () => { });
            }

            Write(archive, GogArchiveManifest.FileName, current.PrimaryIdentity, bytes, () => primaryPublished = true, () =>
            {
                ct.ThrowIfCancellationRequested();
                if (!SameSnapshot(Read(archive), current) ||
                    previous is { } backupStamp && archive.Directory.ObserveFile(GogArchiveManifest.BackupName) != backupStamp ||
                    assignment != null && archive.FindDirectory(assignment.RelativePath) != assignedDirectory ||
                    Validate(archive, next) != GogArchiveManifestStatus.Ready || !ImportDirectoriesCurrent() ||
                    ignore != null && !IgnoreFilesCurrent(archive, ignore, ct, current) ||
                    isAccountCurrent?.Invoke() == false)
                    throw new IOException("The manifest or an assigned directory changed before publication.");
            });
            var result = Read(archive);
            var stamp = ignore == null ? null : archive.Directory.ObserveFile(GogArchiveManifest.FileName);
            if (ignore != null && (stamp == null || result.PrimaryIdentity != stamp.Value.Identity ||
                !SameIgnoredImports(result.IgnoredImports, next.IgnoredImports.IsDefault ? [] : next.IgnoredImports)))
                return new(GogArchiveManifestWriteStatus.Uncertain, result);
            if (checks != null && result.Status == GogArchiveManifestStatus.Ready && !restore)
            {
                var ids = import?.Select(choice => choice.Assignment.ProductId).ToHashSet(StringComparer.Ordinal) ??
                    (productId == null ? [] : new HashSet<string>(StringComparer.Ordinal) { productId });
                var folders = current.Assignments.Concat(result.Assignments)
                    .Where(entry => ids.Contains(entry.ProductId)).SelectMany(entry =>
                        entry.BoundInstallers.Select(reference => reference.Directory).Append(entry.RelativePath));
                if (ignore != null)
                    folders = folders.Concat(ignore.References.Select(reference => reference.Directory));
                RecordArchiveCheckChanges(selection, archive, folders);
            }
            return result.Status == GogArchiveManifestStatus.Ready
                ? new(GogArchiveManifestWriteStatus.Saved, result, stamp)
                : new(GogArchiveManifestWriteStatus.Uncertain, result);

            bool ImportDirectoriesCurrent() => import == null || import.All(choice =>
                (choice.Remove || choice.DirectoryIdentity != null) &&
                archive.FindDirectory(choice.Assignment.RelativePath) == choice.DirectoryIdentity &&
                (choice.Installer == null || choice.Remove || InstallerCurrent(archive, choice.Installer)));
        }
        catch (Exception ex) when (IsFileError(ex))
        {
            return new(primaryPublished ? GogArchiveManifestWriteStatus.Uncertain : GogArchiveManifestWriteStatus.Failed,
                primaryPublished ? null : new GogArchiveManifestSnapshot(StatusFor(ex)),
                StorageFailure: GogArchivePublication.StorageFailure(ex));
        }
    }

    private static bool InstallerCurrent(Archive archive, GogArchiveLocalInstallerSet installer)
    {
        using var directory = archive.OpenDirectory(installer.Reference.Directory);
        return directory != null && directory.ReadEntry(installer.Reference.FileName, out var links) is { IsRegularFile: true } file &&
            links == 1 && file == installer.PrimaryIdentity;
    }

    private static ImmutableArray<GogArchiveAssignment> ApplyImportChoices(GogArchiveManifestSnapshot current,
        GogArchiveImportChoice[] choices)
    {
        if (choices.Length == 0)
            return default;
        var entries = current.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
        var owners = current.Assignments.SelectMany(entry => entry.BoundInstallers.Select(reference => (reference, entry.ProductId)))
            .ToDictionary(item => item.reference, item => item.ProductId);
        var changed = new HashSet<GogArchiveInstallerReference>();
        foreach (var choice in choices)
        {
            var assignment = choice.Assignment;
            if (!IsAssignment(assignment) || !assignment.BoundInstallers.IsEmpty)
                return default;
            if (choice.Installer is not { Reference: var reference })
            {
                if (choice.Remove || choice.PreviousProductId != null || !entries.TryAdd(assignment.ProductId, assignment))
                    return default;
                continue;
            }
            if (!changed.Add(reference) || !IsRelativeDirectory(reference.Directory) || !IsReceiptPart(reference.FileName) ||
                owners.GetValueOrDefault(reference) != choice.PreviousProductId)
                return default;

            if (choice.PreviousProductId is { } previousId)
            {
                var previous = entries[previousId];
                if (choice.Remove || previousId != assignment.ProductId)
                {
                    var remaining = previous.BoundInstallers.Remove(reference);
                    if (remaining.IsEmpty && !previous.HasDirectoryScope)
                        entries.Remove(previousId);
                    else
                        entries[previousId] = previous with { InstallerSets = remaining };
                }
            }
            else if (choice.Remove)
                return default;

            if (choice.Remove)
                continue;
            if (entries.TryGetValue(assignment.ProductId, out var existing))
            {
                if (existing.RelativePath != assignment.RelativePath ||
                    existing.BaseProductId != null && assignment.BaseProductId != null &&
                    existing.BaseProductId != assignment.BaseProductId)
                    return default;
                if (!existing.BoundInstallers.Contains(reference))
                    entries[existing.ProductId] = existing with
                    {
                        InstallerSets = existing.BoundInstallers.Add(reference),
                        DirectoryWide = existing.HasDirectoryScope
                    };
            }
            else
                entries.Add(assignment.ProductId, assignment with { InstallerSets = [reference] });
        }
        return entries.Values.OrderBy(entry => entry.ProductId, StringComparer.Ordinal).ToImmutableArray();
    }

    private void Write(Archive archive, string target, LinuxFileSystemHelper.EntryIdentity? expected,
        byte[] bytes, Action published, Action? verifyAssignment = null,
        LinuxFileSystemHelper.DirectoryHandle? destination = null, Action<LinuxFileSystemHelper.FileStamp>? beforeReplace = null) =>
        WriteMetadata(destination ?? archive.Directory, target, expected, bytes, published, archive.VerifyLease,
            verifyAssignment, publishNew: destination != null && expected == null, beforeReplace);

    internal void PublishNewVolumeMarker(LinuxFileSystemHelper.DirectoryHandle directory, byte[] bytes, Action verify) =>
        WriteMetadata(directory, GogArchiveVolume.MarkerName, null, bytes, () => { }, verify, publishNew: true);

    private void SynchronizeExistingMetadata(LinuxFileSystemHelper.DirectoryHandle directory, string name,
        LinuxFileSystemHelper.FileStamp stamp, byte[]? expectedBytes = null, Action? verifyLocation = null,
        string? expectedSha256 = null)
    {
        using var file = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
        var actualBytes = expectedBytes == null ? null : new byte[expectedBytes.Length];
        Verify();
        if (expectedSha256 != null)
        {
            var receiptBytes = new byte[checked((int)stamp.Size)];
            file.ReadExactly(receiptBytes);
            if (file.ReadByte() != -1 || !string.Equals(
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(receiptBytes)), expectedSha256, StringComparison.Ordinal))
                throw new GogStagingArchiveChanged();
        }
        if (expectedBytes != null)
            checkpoint?.Invoke(GogArchiveManifestCheckpoint.BeforeFileSync, name);
        GogArchivePublication.FlushFile(file, name, null);
        checkpoint?.Invoke(GogArchiveManifestCheckpoint.BeforeDirectorySync, name);
        verifyLocation?.Invoke();
        directory.Flush();
        Verify();

        void Verify()
        {
            verifyLocation?.Invoke();
            if (actualBytes != null)
            {
                file.Position = 0;
                file.ReadExactly(actualBytes);
                if (file.ReadByte() != -1 || !actualBytes.AsSpan().SequenceEqual(expectedBytes))
                    throw new IOException("Archive metadata no longer matches the backup.");
            }
            if (directory.ObserveOpenedFile(file) != stamp || directory.ObserveFile(name) != stamp)
                throw new IOException("Archive metadata changed during synchronization.");
        }
    }

    internal void ConfirmStagingReceipt(LinuxFileSystemHelper.DirectoryHandle directory, string name,
        LinuxFileSystemHelper.FileStamp stamp, GogStagingReceiptReplacement replacement, Action? verifyLocation = null)
    {
        if (!replacement.IsValid || !replacement.Matches(stamp))
            throw new GogStagingArchiveChanged();
        GogArchivePublication.RequirePersistentFileSystem(directory);
        SynchronizeExistingMetadata(directory, name, stamp, verifyLocation: verifyLocation, expectedSha256: replacement.Sha256);
    }

    private void WriteMetadata(LinuxFileSystemHelper.DirectoryHandle directory, string target,
        LinuxFileSystemHelper.EntryIdentity? expected, byte[] bytes, Action published, Action verifyLease,
        Action? verifyAssignment = null, bool publishNew = false, Action<LinuxFileSystemHelper.FileStamp>? beforeReplace = null)
    {
        var temporary = ".retromind-archive." + Guid.NewGuid().ToString("N") + ".tmp";
        LinuxFileSystemHelper.EntryIdentity? created = null;
        LinuxFileSystemHelper.FileStamp? prepared = null;
        try
        {
            verifyLease();
            using (var stream = directory.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null,
                       out var identity))
            {
                created = identity;
                stream.Write(bytes);
                checkpoint?.Invoke(GogArchiveManifestCheckpoint.BeforeFileSync, target);
                GogArchivePublication.FlushFile(stream, target, null);
                if (beforeReplace != null)
                    prepared = directory.ObserveOpenedFile(stream);
            }

            checkpoint?.Invoke(GogArchiveManifestCheckpoint.BeforeRename, target);
            verifyAssignment?.Invoke();
            if (prepared is { } stamp)
            {
                var location = directory.ObserveDirectory();
                beforeReplace!(stamp);
                if (directory.ObserveFile(temporary) != stamp || directory.ObserveDirectory() != location)
                    throw new IOException("The prepared archive receipt changed before publication.");
            }
            verifyLease();
            if (publishNew)
                directory.PublishNew(temporary, created.Value, target);
            else
                directory.Replace(temporary, created.Value, target, expected);
            created = null;
            published();
            checkpoint?.Invoke(GogArchiveManifestCheckpoint.AfterRename, target);
            checkpoint?.Invoke(GogArchiveManifestCheckpoint.BeforeDirectorySync, target);
            verifyLease();
            directory.Flush();
            verifyLease();
            checkpoint?.Invoke(GogArchiveManifestCheckpoint.Synced, target);
        }
        finally
        {
            if (created is { } ownTemporary)
            {
                try { directory.RemoveTemporary(temporary, ownTemporary); }
                catch (Exception ex) when (IsFileError(ex)) { }
            }
        }
    }

    private static GogArchiveManifestSnapshot Read(Archive archive, bool verifyDirectories = true, bool showRemoval = false)
    {
        archive.Verify();
        var primary = ReadDocument(archive, GogArchiveManifest.FileName, verifyDirectories, showRemoval);
        var status = primary.Status;
        var document = primary.Document;
        LinuxFileSystemHelper.EntryIdentity? backupIdentity = null;
        GogArchiveManifestStatus? recoveryCause = null;
        if (status is GogArchiveManifestStatus.Missing or GogArchiveManifestStatus.Damaged or GogArchiveManifestStatus.Conflict)
        {
            var backup = ReadDocument(archive, GogArchiveManifest.BackupName, verifyDirectories);
            backupIdentity = backup.Identity;
            if (backup.Status == GogArchiveManifestStatus.Ready)
            {
                recoveryCause = status;
                status = GogArchiveManifestStatus.Recoverable;
                document = backup.Document;
            }
            else if (status == GogArchiveManifestStatus.Missing)
            {
                status = backup.Status;
            }
        }
        if (status == GogArchiveManifestStatus.Missing && archive.Directory.EnumerateNames().Any(n => n.StartsWith(".retromind-gog-original", StringComparison.Ordinal)))
            status = GogArchiveManifestStatus.UnsupportedVersion;
        if (document?.SuppressionsRequired == true && archive.Directory.ObserveFile(SuppressionsFile) == null)
            status = GogArchiveManifestStatus.UnsupportedVersion;
        archive.Verify();
        return new GogArchiveManifestSnapshot(status, archive.Root, archive.Id, document, archive.Directory.Identity,
            primary.Identity, backupIdentity, recoveryCause);
    }

    private static DocumentRead ReadDocument(Archive archive, string name, bool verifyDirectories = true, bool showRemoval = false)
    {
        var identity = archive.Directory.ReadRegularFile(name);
        if (identity == null)
            return new(GogArchiveManifestStatus.Missing);

        try
        {
            using var stream = archive.Directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, identity, out _);
            var length = stream.Length;
            if (length is <= 0 or > MaxManifestBytes)
                return new(GogArchiveManifestStatus.Damaged, Identity: identity);
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1 || archive.Directory.ReadRegularFile(name) != identity)
                throw new IOException("Archive metadata changed during the read.");

            var result = DecodeManifest(bytes, archive.Id, verifyDirectories ? archive : null);
            if (showRemoval && result.Status == GogArchiveManifestStatus.UnsupportedVersion)
                result = ReadRemoval(bytes, archive, verifyDirectories) ?? result;
            return result with { Identity = identity };
        }
        catch (Exception ex) when (ex is JsonException or EndOfStreamException)
        {
            return new(GogArchiveManifestStatus.Damaged, Identity: identity);
        }
    }

    private static DocumentRead DecodeManifest(byte[] bytes, string archiveId, Archive? archive = null)
    {
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("schemaVersion", out var schema) ||
            schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version))
            return new(GogArchiveManifestStatus.Damaged);
        if (version != GogArchiveManifest.CurrentSchema)
            return new(GogArchiveManifestStatus.UnsupportedVersion);
        var manifest = json.RootElement.Deserialize<GogArchiveManifest>(JsonOptions);
        if (manifest == null || !Guid.TryParseExact(manifest.ArchiveId, "N", out _) || manifest.Assignments.IsDefault)
            return new(GogArchiveManifestStatus.Damaged);
        if (manifest.ArchiveId != archiveId)
            return new(GogArchiveManifestStatus.ArchiveMismatch);
        var status = Validate(archive, manifest);
        return new(status, status == GogArchiveManifestStatus.Ready ? manifest : null);
    }

    private static bool SameSnapshot(GogArchiveManifestSnapshot latest, GogArchiveManifestSnapshot expected) =>
        latest.Status == expected.Status && latest.PrimaryIdentity == expected.PrimaryIdentity &&
        latest.BackupIdentity == expected.BackupIdentity && latest.RecoveryCause == expected.RecoveryCause &&
        latest.Document?.SuppressionsRequired == expected.Document?.SuppressionsRequired && latest.Assignments.SequenceEqual(expected.Assignments) && SameIgnoredImports(latest.IgnoredImports, expected.IgnoredImports);

    private static GogArchiveManifest WithAssignments(GogArchiveManifestSnapshot snapshot, string archiveId,
        ImmutableArray<GogArchiveAssignment> assignments) => snapshot.Document is { } manifest
        ? manifest with { Assignments = assignments }
        : new(GogArchiveManifest.CurrentSchema, archiveId, assignments);

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException;
    private static GogArchiveManifestStatus StatusFor(Exception ex) => ex switch
    {
        DirectoryNotFoundException or GogArchiveVolumeException { Reason: DownloadReason.ArchiveVolumeMissing } =>
            GogArchiveManifestStatus.VolumeMissing,
        GogArchiveVolumeException { Reason: DownloadReason.ArchiveVolumeDifferent } => GogArchiveManifestStatus.VolumeDifferent,
        GogArchiveVolumeException { Reason: DownloadReason.ArchiveVolumeUnverified } => GogArchiveManifestStatus.Unconfirmed,
        _ => GogArchiveManifestStatus.Unavailable
    };

    private static Archive Open(DownloadSettings selection) => Open(GogArchiveVolume.Validate(selection));

    private static Archive Open(GogArchiveVolume volume)
    {
        if (volume.ArchiveId is not { } id)
            throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeUnverified);
        var root = StoreDirectoryDeletionHelper.CaptureDirectory(volume.Root);
        volume.VerifyPath(root.Path);
        var directory = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
        try
        {
            volume.VerifyPath(root.Path);
            return new Archive(volume, directory, id);
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    private sealed record DocumentRead(GogArchiveManifestStatus Status, GogArchiveManifest? Document = null,
        LinuxFileSystemHelper.EntryIdentity? Identity = null);

    private static FileStream? TryTakeArchiveLease(LinuxFileSystemHelper.DirectoryHandle directory,
        out LinuxFileSystemHelper.EntryIdentity opened, Guid? transfer = null)
    {
        var name = GogArchiveManifest.LeaseName;
        var expected = directory.ReadRegularFile(name);
        FileStream stream;
        try
        {
            stream = directory.OpenRegularFile(name, expected == null ? FileMode.CreateNew : FileMode.Open,
                FileAccess.ReadWrite, expected, out opened);
        }
        catch (IOException) when (expected == null && directory.ReadRegularFile(name) != null)
        {
            opened = default;
            return null; // Another writer created the lease between the probe and O_EXCL.
        }
        try
        {
            if (LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(stream) && ArchiveTransferGuard.Allows(directory, transfer))
                return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        stream.Dispose();
        return null;
    }

    private sealed class Archive(GogArchiveVolume volume, LinuxFileSystemHelper.DirectoryHandle directory, string id) : IDisposable
    {
        private LinuxFileSystemHelper.EntryIdentity? _lease;

        internal string Root => volume.Root;
        internal string Id => id;
        internal LinuxFileSystemHelper.DirectoryHandle Directory => directory;

        internal void Verify() => volume.VerifyPath(Root);

        internal FileStream? TryLease(Guid? transfer = null)
        {
            Verify();
            var stream = TryTakeArchiveLease(directory, out var opened, transfer);
            if (stream == null)
                return null;
            try
            {
                _lease = opened;
                VerifyLease();
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        internal FileStream? TryExistingLease(bool exclusive, out bool exists)
        {
            Verify();
            var name = GogArchiveManifest.LeaseName;
            var expected = directory.ReadRegularFile(name);
            exists = expected != null;
            if (expected == null)
                return null;
            var stream = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, expected, out var opened);
            try
            {
                if ((exclusive ? LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(stream) :
                    LinuxFileSystemHelper.DirectoryHandle.TryTakeSharedLease(stream)) &&
                    (!exclusive || ArchiveTransferGuard.Allows(directory)))
                {
                    _lease = opened;
                    VerifyLease();
                    return stream;
                }
            }
            catch
            {
                stream.Dispose();
                throw;
            }
            stream.Dispose();
            return null;
        }

        internal void VerifyLease()
        {
            Verify();
            if (_lease == null || directory.ReadRegularFile(GogArchiveManifest.LeaseName) != _lease)
                throw new IOException("The archive lease was replaced.");
        }

        internal LinuxFileSystemHelper.EntryIdentity? FindDirectory(string relativePath)
        {
            using var opened = OpenDirectory(relativePath);
            return opened?.Identity;
        }

        internal LinuxFileSystemHelper.DirectoryHandle? OpenDirectory(string relativePath)
        {
            if (!IsRelativeDirectory(relativePath))
                throw new IOException("Invalid relative archive directory.");
            LinuxFileSystemHelper.DirectoryHandle? current = directory.Duplicate();
            try
            {
                foreach (var component in relativePath == "." ? [] : relativePath.Split('/'))
                {
                    var entry = current.ReadEntry(component, out _);
                    if (entry == null)
                        return null;
                    var next = current.OpenChildDirectory(component, entry.Value);
                    current.Dispose();
                    current = next;
                }
                var result = current;
                current = null;
                return result;
            }
            finally
            {
                current?.Dispose();
            }
        }

        public void Dispose() => directory.Dispose();
    }
}
