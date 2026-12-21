using System;
using System.IO;
using System.Linq;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.LocalArchive;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Itch;

internal sealed partial class ItchArchiveStore
{
    internal LocalTransferLease OpenLocalTransfer(DownloadSettings settings, LocalTransferSource source,
        Guid operation, (string Path, FileStamp Stamp)[] files)
    {
        var (directory, target) = ReadTarget(settings);
        if (target.Id.ToString("N") != source.ArchiveId || directory.Entry != source.Identity || directory.Path != source.Root)
            throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        var root = new DirectoryHandle(directory.Path, directory.Entry);
        FileStream? writer = null;
        FileStream? readers = null;
        try
        {
            writer = Lock(directory, operation);
            readers = Lease(root, MarkerName, exclusive: true, transfer: operation);
            var manifest = ReadManifest(directory, target.Id, out var stamp, out _, initialize: false);
            if (files.Any(file => file.Path.Split('/')[0].Equals("Games", StringComparison.OrdinalIgnoreCase) ||
                manifest.Packages.Any(package => Helpers.FileSystemPathIdentity.Equals(file.Path, package.PackagePath)) ||
                manifest.FileBindings?.Values.Any(binding => ArchiveFileEvidence.SameEntry(file.Stamp.Identity,
                    binding.Stamp.Identity, ArchiveBinding.Remounted)) == true))
                throw new LocalArchiveException(LocalArchiveFailure.AlreadyRegistered);
            return new(root, Verify, Verify, () =>
            {
                readers.Dispose();
                writer.Dispose();
                root.Dispose();
            });

            void Verify()
            {
                if (ReadTarget(settings).Directory != directory || root.ObserveFile(ManifestName) != stamp)
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile);
            }
        }
        catch
        {
            readers?.Dispose();
            writer?.Dispose();
            root.Dispose();
            throw;
        }
    }
}
