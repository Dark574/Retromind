using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    internal Task<GogArchiveManifestWriteResult> ReadAfterLocalTransferAsync(DownloadSettings selection, CancellationToken ct) =>
        Task.Run(() =>
        {
            using var archive = Open(selection);
            var snapshot = Read(archive, verifyDirectories: false);
            var stamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
            return new GogArchiveManifestWriteResult(GogArchiveManifestWriteStatus.Saved, snapshot, stamp);
        }, ct);

    internal string[] LocalTransferCompanions(DownloadSettings selection, LocalTransferSource source,
        string relative, CancellationToken ct)
    {
        using var archive = Open(selection);
        if (archive.Id != source.ArchiveId || archive.Directory.Identity != source.Identity)
            throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive, source.Root);
        using var lease = archive.TryExistingLease(exclusive: false, out var exists);
        if (exists && lease == null) throw new LocalArchiveException(LocalArchiveFailure.Busy);
        ct.ThrowIfCancellationRequested();
        var current = Read(archive, verifyDirectories: false);
        if (current.Status is not (GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing))
            throw new LocalArchiveException(LocalArchiveFailure.Damaged);
        var directory = Path.GetDirectoryName(relative) is { Length: > 0 } dir ? dir : ".";
        var name = Path.GetFileName(relative);
        return current.IgnoredImports.Where(entry => entry.Directory == directory &&
            entry.Files.Contains(name, StringComparer.Ordinal)).SelectMany(entry => entry.Files)
            .Where(file => file != name).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal LocalTransferLease OpenLocalTransfer(DownloadSettings selection, LocalTransferSource source,
        Guid operation, (string Path, FileStamp Stamp)[] files, bool registered, CancellationToken ct)
    {
        var archive = Open(selection);
        FileStream? lease = null;
        try
        {
            if (archive.Id != source.ArchiveId || archive.Directory.Identity != source.Identity || !FileSystemPathIdentity.Equals(archive.Root, source.Root))
                throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
            lease = archive.TryLease(operation) ?? throw new LocalArchiveException(LocalArchiveFailure.Busy);
            var current = Read(archive, verifyDirectories: false);
            if (current.Status is not (GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing))
                throw new LocalArchiveException(LocalArchiveFailure.Damaged);
            var stamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
            var names = files.Select(file => new GogArchiveInstallerReference(
                Path.GetDirectoryName(file.Path) is { Length: > 0 } dir ? dir : ".", Path.GetFileName(file.Path))).ToHashSet();
            var folders = names.Select(file => file.Directory).Distinct(StringComparer.Ordinal).ToArray();
            if (archive.Directory.EnumerateNames().Any(name => name.StartsWith(".retromind-removal-", StringComparison.Ordinal)) ||
                folders.Any(folder => installerDirectoryInUse?.Invoke(archive.Id, folder) == true))
                throw new LocalArchiveException(LocalArchiveFailure.ActiveInstallation);

            var receipts = new List<GogArchivePackageReceipt>();
            var issues = new List<GogArchiveReceiptIssue>();
            foreach (var dir in folders.SelectMany(IgnoreReceiptDirectories).Distinct(StringComparer.Ordinal))
                ReadPackagesInDirectory(archive, dir, receipts, issues, ct);
            if (issues.Count != 0 || receipts.Any(receipt => receipt.Files.Any(part =>
                    names.Contains(new(receipt.SourceDirectory, part.RelativePath)) ||
                    files.Any(file => ArchiveFileEvidence.SameEntry(file.Stamp.Identity, part.FileIdentity.Identity, ArchiveBinding.Remounted)))))
                throw new LocalArchiveException(LocalArchiveFailure.AlreadyRegistered);

            var ignored = EffectiveIgnoredImportFiles(current.Document, receipts);
            foreach (var assignment in current.Assignments)
            {
                foreach (var bound in assignment.BoundInstallers)
                {
                    if (names.Contains(bound) || InstallerPartNames.MatchCompanions(bound.FileName, names
                        .Where(name => FileSystemPathIdentity.Equals(name.Directory, bound.Directory))
                        .Select(name => name.FileName).ToArray()).Length != 0)
                        throw new LocalArchiveException(LocalArchiveFailure.AlreadyRegistered, bound.FileName);
                }
                // A historical directory-wide assignment with no separate
                // receipt does not establish which unignored files are free.
                if (!registered && assignment.HasDirectoryScope && names.Any(name =>
                    ContainsDirectory(assignment.RelativePath, name.Directory) &&
                    !LocalArchiveZip.IsZip(name.FileName) &&
                    !ignored[name.Directory].Contains(name.FileName, StringComparer.Ordinal) &&
                    !receipts.Any(receipt => receipt.Assignment.ProductId == assignment.ProductId)))
                    throw new LocalArchiveException(LocalArchiveFailure.AlreadyRegistered, assignment.RelativePath);
            }

            return new LocalTransferLease(archive.Directory, Verify, Complete, () =>
            {
                lease.Dispose();
                archive.Dispose();
            });

            void Verify()
            {
                archive.VerifyLease();
                if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != stamp)
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile);
            }

            void Complete()
            {
                Verify();
                // Only remove paths that are now absent. A newly created file at
                // an old source location must retain its ignore entry.
                foreach (var name in names)
                {
                    using var directory = archive.OpenDirectory(name.Directory);
                    if (directory == null || directory.ReadEntry(name.FileName, out _) != null)
                        throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, name.FileName);
                }
                var remaining = current.IgnoredImports.Select(entry => entry with
                {
                    Files = entry.Files.Where(name => !names.Contains(new(entry.Directory, name))).ToImmutableArray()
                }).Where(entry => !entry.Files.IsEmpty).ToImmutableArray();
                if (!SameIgnoredImports(remaining, current.IgnoredImports))
                {
                    var next = current.Document! with { IgnoredImports = remaining };
                    var backup = archive.Directory.ReadRegularFile(GogArchiveManifest.BackupName);
                    if (backup != null && ReadDocument(archive, GogArchiveManifest.BackupName).Status is
                        GogArchiveManifestStatus.UnsupportedVersion or GogArchiveManifestStatus.ArchiveMismatch)
                        throw new LocalArchiveException(LocalArchiveFailure.Damaged);
                    Write(archive, GogArchiveManifest.BackupName, backup,
                        JsonSerializer.SerializeToUtf8Bytes(current.Document, JsonOptions), () => { }, Verify);
                    Write(archive, GogArchiveManifest.FileName, current.PrimaryIdentity,
                        JsonSerializer.SerializeToUtf8Bytes(next, JsonOptions), () => { }, Verify);
                    stamp = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
                    if (!SameIgnoredImports(Read(archive, verifyDirectories: false).IgnoredImports, remaining))
                        throw new LocalArchiveException(LocalArchiveFailure.CannotSave);
                }
                archive.Directory.Flush();
                RecordArchiveCheckChanges(selection, archive, folders);
            }
        }
        catch
        {
            lease?.Dispose();
            archive.Dispose();
            throw;
        }
    }
}
