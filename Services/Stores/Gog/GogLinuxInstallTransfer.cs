using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

internal static class GogLinuxInstallTransfer
{
    internal static async Task MoveDirectoryContentsOverwrite(
        StoreDirectoryDeletionHelper.DirectoryIdentity sourceRoot,
        StoreDirectoryDeletionHelper.DirectoryIdentity targetRoot, CancellationToken ct)
    {
        if (StoreMutationSafety.Contains(sourceRoot.Path, targetRoot.Path) ||
            StoreMutationSafety.Contains(targetRoot.Path, sourceRoot.Path) ||
            (sourceRoot.Entry.Inode == targetRoot.Entry.Inode &&
             sourceRoot.Entry.DeviceMajor == targetRoot.Entry.DeviceMajor && sourceRoot.Entry.DeviceMinor == targetRoot.Entry.DeviceMinor))
            throw new IOException("The temporary GOG folder overlaps the destination.");

        var source = GogLinuxInstallTree.Inspect(sourceRoot, ct);
        var target = GogLinuxInstallTree.Inspect(targetRoot, ct);
        var hardLinks = new GogLinuxInstallTree.HardLinkChanges();
        source.TrackHardLinkChanges(hardLinks);
        target.TrackHardLinkChanges(hardLinks);
        foreach (var (name, entry) in source.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var old = target.Get(name);
            if (GogLinuxInstallTree.IsRetromindEntry(name.Split('/')[0]) ||
                (old != null && (old.Identity.FileType != entry.Identity.FileType || old.LinkTarget != entry.LinkTarget)))
                throw new IOException($"The GOG installer cannot replace '{target.FullPath(name)}' safely.");
        }

        var directories = source.Entries.Where(pair => pair.Value.Identity.IsDirectory)
            .OrderBy(pair => pair.Key.Length).ToArray();
        var newDirectories = new Dictionary<string, UnixFileMode>(StringComparer.Ordinal);
        foreach (var (name, entry) in directories)
        {
            ct.ThrowIfCancellationRequested();
            source.Verify(name, entry);
            var old = target.Get(name);
            target.Verify(name, old);
            if (old == null)
            {
                var mode = File.GetUnixFileMode(source.FullPath(name));
                Directory.CreateDirectory(target.FullPath(name), mode | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                target.Remember(name);
                newDirectories.Add(name, mode);
            }
        }

        // Publish regular files first so that relative links can keep their original targets.
        foreach (var (name, entry) in source.Entries.Where(pair => pair.Value.Identity.IsRegularFile)
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var old = target.Get(name);
            source.Verify(name, entry);
            target.Verify(name, old);
            if (entry.Links != 1 || sourceRoot.Entry.MountId != targetRoot.Entry.MountId ||
                !LinuxFileSystemHelper.TryRename(source.FullPath(name), target.FullPath(name)))
                await CopyAndPublishAsync(source, target, name, entry, old, hardLinks, ct).ConfigureAwait(false);
            else
                hardLinks.RecordUnlink(old);
            target.Remember(name);
        }

        foreach (var name in source.LinksInDependencyOrder())
        {
            ct.ThrowIfCancellationRequested();
            var entry = source.Get(name)!;
            var old = target.Get(name);
            source.Verify(name, entry);
            target.VerifyNewLinkTarget(name, entry.LinkTarget!);
            target.Verify(name, old);
            if (old == null)
                File.CreateSymbolicLink(target.FullPath(name), entry.LinkTarget!);
            target.Remember(name);
            source.Verify(name, entry);
            File.Delete(source.FullPath(name));
        }

        // Use the installer mode for directories it supplied. Existing directories retain their mode.
        for (var index = directories.Length - 1; index >= 0; index--)
        {
            ct.ThrowIfCancellationRequested();
            var (name, entry) = directories[index];
            if (newDirectories.TryGetValue(name, out var mode))
            {
                target.Verify(name, target.Get(name));
                File.SetUnixFileMode(target.FullPath(name), mode);
            }
            source.Verify(name, entry);
            Directory.Delete(source.FullPath(name), recursive: false);
        }
        ct.ThrowIfCancellationRequested();
        sourceRoot.Verify();
        if (Directory.EnumerateFileSystemEntries(sourceRoot.Path).Any())
            throw new IOException($"Unexpected files remain in the temporary GOG installation: '{sourceRoot.Path}'.");
    }

    private static async Task CopyAndPublishAsync(GogLinuxInstallTree source, GogLinuxInstallTree target,
        string name, GogLinuxInstallTree.Entry entry, GogLinuxInstallTree.Entry? old,
        GogLinuxInstallTree.HardLinkChanges hardLinks, CancellationToken ct)
    {
        var from = source.FullPath(name);
        var to = target.FullPath(name);
        var relativeTemp = Path.Combine(Path.GetDirectoryName(name)!, $".retromind-gog-{Guid.NewGuid():N}.tmp");
        var temporary = target.FullPath(relativeTemp);
        GogLinuxInstallTree.Entry? tempEntry = null;
        try
        {
            var mode = File.GetUnixFileMode(from);
            var modified = File.GetLastWriteTimeUtc(from);
            await using (var input = File.OpenRead(from))
            {
                ct.ThrowIfCancellationRequested();
                target.Verify(relativeTemp, null);
                await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                target.Remember(relativeTemp);
                tempEntry = target.Get(relativeTemp);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            target.Verify(relativeTemp, tempEntry);
            File.SetUnixFileMode(temporary, mode);
            File.SetLastWriteTimeUtc(temporary, modified);
            source.Verify(name, entry);
            target.Verify(name, old);
            target.Verify(relativeTemp, tempEntry);
            ct.ThrowIfCancellationRequested();
            if (!LinuxFileSystemHelper.TryRename(temporary, to))
                throw new IOException($"Cannot publish the copied GOG file in '{to}'.");
            hardLinks.RecordUnlink(old);
            tempEntry = null;
            ct.ThrowIfCancellationRequested();
            source.Verify(name, entry);
            LinuxFileSystemHelper.Unlink(from);
            hardLinks.RecordUnlink(entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Could not transfer GOG file '{from}' to '{to}'. {ex.Message}", ex);
        }
        finally
        {
            if (tempEntry != null)
            {
                try
                {
                    target.Verify(relativeTemp, tempEntry);
                    File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The recovery directory is retained. Do not remove a changed entry.
                }
            }
        }
    }
}
