using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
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
            var managed = manifest.Packages.Where(package => !package.InPlace).Select(package => Path.GetDirectoryName(package.PackagePath)!)
                .Concat(root.EnumerateNames().Where(IsReservationName).SelectMany(name => new[]
                {
                    Path.GetDirectoryName(ReadPathReservation(directory, name).Receipt.PackagePath)!,
                    name[..^5]
                })).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var registered = manifest.Packages.Select(package => package.PackagePath).ToHashSet(Helpers.FileSystemPathIdentity.Comparer);
            if (files.Any(file => file.Path.Split('/').Any(part => part.StartsWith(".pending-", StringComparison.OrdinalIgnoreCase) ||
                    part.StartsWith(".retromind-", StringComparison.OrdinalIgnoreCase)) || UnderManagedFolder(file.Path, managed) ||
                registered.Contains(file.Path) ||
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

    private static bool UnderManagedFolder(string path, IReadOnlySet<string> managed)
    {
        for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            if (managed.Contains(parent)) return true;
        return false;
    }
}
