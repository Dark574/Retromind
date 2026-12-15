using System.Collections.Generic;
using System.IO;
using System.Threading;
using Retromind.Helpers;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

// Issued by a durable archive publication or verification. It stays bound to that exact archive set.
internal sealed record GogStagingArchiveProof(string Path, LinuxFileSystemHelper.EntryIdentity Directory,
    string PackageRevision, string PayloadRevision, IReadOnlyDictionary<string, LinuxFileSystemHelper.FileStamp> Files,
    GogArchiveVolume? Volume, string? ReceiptPath = null, LinuxFileSystemHelper.FileStamp? Receipt = null)
{
    internal void Verify()
    {
        Volume?.VerifyPath(Path);
        new StoreDirectoryDeletionHelper.DirectoryIdentity(Path, Directory).Verify();
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(Path, Directory);
        GogInstallerArchive.CheckFiles(directory, Files, CancellationToken.None);
        if (ReceiptPath != null)
        {
            var parent = StoreDirectoryDeletionHelper.CaptureDirectory(System.IO.Path.GetDirectoryName(ReceiptPath)!);
            using var metadata = new LinuxFileSystemHelper.DirectoryHandle(parent.Path, parent.Entry);
            if (metadata.ObserveFile(System.IO.Path.GetFileName(ReceiptPath)) != Receipt)
                throw new IOException("The confirmed GOG archive receipt changed.");
        }
    }
}
