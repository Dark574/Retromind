using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Retromind.Helpers;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

// Issued by a durable archive publication or verification. It stays bound to that exact archive set.
internal sealed record GogStagingArchiveProof(string Path, LinuxFileSystemHelper.EntryIdentity Directory,
    string PackageRevision, string PayloadRevision, IReadOnlyDictionary<string, LinuxFileSystemHelper.FileStamp> Files,
    GogArchiveVolume? Volume, string? ReceiptPath = null, LinuxFileSystemHelper.FileStamp? Receipt = null,
    GogStagingReceiptReplacement? Replacement = null)
{
    internal void Verify()
    {
        Volume?.VerifyPath(Path);
        try
        {
            new StoreDirectoryDeletionHelper.DirectoryIdentity(Path, Directory).Verify();
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(Path, Directory);
            GogInstallerArchive.CheckFiles(directory, Files, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GogStagingArchiveChanged(GogStagingProtection.ArchiveFilesUnconfirmed, ex);
        }
        if (ReceiptPath != null)
        {
            var parent = StoreDirectoryDeletionHelper.CaptureDirectory(System.IO.Path.GetDirectoryName(ReceiptPath)!);
            using var metadata = new LinuxFileSystemHelper.DirectoryHandle(parent.Path, parent.Entry);
            if (metadata.ObserveFile(System.IO.Path.GetFileName(ReceiptPath)) != Receipt)
                throw new GogStagingArchiveChanged();
        }
    }

    internal GogStagingArchiveProof ConfirmReplacement(bool holdsArchiveLease)
    {
        if (Replacement == null || ReceiptPath == null)
            return this;

        var parent = StoreDirectoryDeletionHelper.CaptureDirectory(System.IO.Path.GetDirectoryName(ReceiptPath)!);
        using var metadata = new LinuxFileSystemHelper.DirectoryHandle(parent.Path, parent.Entry);
        var name = System.IO.Path.GetFileName(ReceiptPath);
        var current = metadata.ObserveFile(name);
        if (current == Receipt)
            return this;
        if (!holdsArchiveLease || current is not { } found || !Replacement.Matches(found))
            throw new GogStagingArchiveChanged();

        new GogArchiveManifestStore().ConfirmStagingReceipt(metadata, name, found, Replacement,
            () => { Volume?.VerifyPath(Path); parent.Verify(); });
        return this with { Receipt = found, Replacement = null };
    }
}

internal sealed class GogStagingArchiveChanged(GogStagingProtection protection = GogStagingProtection.ArchiveReceiptChanged,
    Exception? inner = null) : IOException(inner?.Message ?? "The confirmed GOG archive receipt changed.", inner)
{
    internal GogStagingProtection Protection { get; } = protection;
}
