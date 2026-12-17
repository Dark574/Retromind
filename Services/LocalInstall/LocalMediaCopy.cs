using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.Stores;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.Services.LocalInstall;

internal enum LocalCopyScope { File, Folder, Selection }

internal sealed record LocalCopyEntry(string RelativePath, bool IsDirectory, FileStamp Stamp);
internal sealed record LocalCopyPlan(StoreDirectoryDeletionHelper.DirectoryIdentity Source, FileStamp? SourceStamp,
    string EntryFile, string Destination, IReadOnlyList<LocalCopyEntry> Entries)
{
    internal int DirectoryCount => Entries.Count(entry => entry.IsDirectory);
    internal int FileCount => Entries.Count - DirectoryCount;
    internal long Bytes => Entries.Where(entry => !entry.IsDirectory)
        .Aggregate(0L, (total, entry) => StoreDiskSpaceHelper.SaturatingAdd(total, entry.Stamp.Size));
}

internal static class LocalMediaCopy
{
    internal static LocalCopyPlan Plan(string file, string sourceDirectory, string destination,
        LocalCopyScope scope, IReadOnlyList<string> selection, CancellationToken ct)
    {
        file = Path.GetFullPath(file);
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var source = StoreDirectoryDeletionHelper.CaptureDirectory(sourceDirectory);
        if (!StoreMutationSafety.Contains(source.Path, file) || file == source.Path ||
            StoreInstallPathSafety.IsDangerousInstallPath(destination) ||
            scope == LocalCopyScope.Folder && StoreMutationSafety.Contains(source.Path, destination) ||
            StoreMutationSafety.Contains(destination, source.Path) || StoreMutationSafety.Contains(destination, file))
            throw new IOException(Get("CopyOverlap", "Choose a separate destination outside the source folder."));

        using var root = new DirectoryHandle(source.Path, source.Entry);
        FileStamp? sourceStamp = scope == LocalCopyScope.Folder ? root.ObserveDirectory() : null;
        var entries = new Dictionary<string, LocalCopyEntry>(StringComparer.Ordinal);
        var expanded = new HashSet<string>(StringComparer.Ordinal);
        var primary = Path.GetRelativePath(source.Path, file);
        if (scope == LocalCopyScope.Folder)
        {
            foreach (var name in root.EnumerateNames())
                ReadPath(name, recurse: true);
        }
        else
        {
            ReadPath(primary, recurse: false);
            if (scope == LocalCopyScope.Selection)
            {
                foreach (var selected in selection.Select(path => Path.GetFullPath(path)).Distinct(StringComparer.Ordinal))
                {
                    if (!StoreMutationSafety.Contains(source.Path, selected) || selected == source.Path)
                        throw new IOException(Get("OutsideFolder", "Select files or subfolders inside the source folder."));
                    if (StoreMutationSafety.Contains(selected, destination) || StoreMutationSafety.Contains(destination, selected))
                        throw new IOException(Get("CopyOverlap", "Choose a separate destination outside the source folder."));
                    ReadPath(Path.GetRelativePath(source.Path, selected), recurse: true);
                }
            }
        }
        if (!entries.TryGetValue(primary, out var launch) || launch.IsDirectory)
            throw new IOException(Get("SourceChanged", "The selected file has changed."));
        source.Verify();
        if (sourceStamp is { } expected && expected != root.ObserveDirectory())
            throw new IOException(Get("SourceChanged", "The selected files changed."));
        return new(source, sourceStamp, primary, destination,
            entries.Values.OrderBy(entry => entry.RelativePath, StringComparer.Ordinal).ToArray());

        void ReadPath(string relative, bool recurse)
        {
            ct.ThrowIfCancellationRequested();
            var parts = relative.Split(Path.DirectorySeparatorChar);
            Read(root, parts, "", 0, recurse);
        }

        void Read(DirectoryHandle directory, string[] parts, string parent, int index, bool recurse)
        {
            ct.ThrowIfCancellationRequested();
            var name = parts[index];
            var relative = parent.Length == 0 ? name : Path.Combine(parent, name);
            var identity = directory.ReadEntry(name, out _) ??
                throw new IOException(Get("SourceChanged", "The selected files changed."));
            var last = index == parts.Length - 1;
            if (identity.IsDirectory)
            {
                using var child = directory.OpenChildDirectory(name, identity);
                entries[relative] = new(relative, true, child.ObserveDirectory());
                if (!last)
                    Read(child, parts, relative, index + 1, recurse);
                else if (recurse && expanded.Add(relative))
                    foreach (var next in child.EnumerateNames())
                        Read(child, [next], relative, 0, recurse: true);
            }
            else
            {
                if (!last || !identity.IsRegularFile)
                    throw new IOException(Get("CopyUnsupportedEntry", "The selection contains a link, mount or special file."));
                var stamp = directory.ObserveFile(name) ??
                    throw new IOException(Get("SourceChanged", "The selected files changed."));
                if (stamp.Identity != identity)
                    throw new IOException(Get("SourceChanged", "The selected files changed."));
                entries[relative] = new(relative, false, stamp);
            }
        }
    }

    internal static async Task<string> CopyAsync(LocalCopyPlan plan, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        plan.Source.Verify();
        var parent = StoreDirectoryDeletionHelper.PrepareDirectory(Path.GetDirectoryName(plan.Destination)!);
        if (StoreDiskSpaceHelper.TryGetAvailableBytes(parent.Path, out var available) && available < plan.Bytes)
            throw new IOException(Get("CopyDiskSpace", "The destination does not have enough free space."));

        using var source = new DirectoryHandle(plan.Source.Path, plan.Source.Entry);
        using var destination = new DirectoryHandle(parent.Path, parent.Entry);
        var target = Path.GetFileName(plan.Destination);
        if (destination.ReadEntry(target, out _) != null)
            throw new IOException(Get("CopyExists", "The destination already exists. Choose a new folder."));

        var stagingName = ".retromind-local-copy-" + Guid.NewGuid().ToString("N");
        using var staging = destination.CreateChildDirectory(stagingName);
        var stagingPath = Path.Combine(parent.Path, stagingName);
        var created = new StoreDirectoryDeletionHelper.DirectoryIdentity(stagingPath, staging.Identity);
        var published = false;
        try
        {
            VerifySource();
            foreach (var entry in plan.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var input = Path.Combine(plan.Source.Path, entry.RelativePath);
                var output = Path.Combine(stagingPath, entry.RelativePath);
                var name = Path.GetFileName(entry.RelativePath);
                if (entry.IsDirectory)
                {
                    StoreDirectoryDeletionHelper.PrepareDirectory(output);
                    continue;
                }

                var from = OpenParent(input, plan.Source);
                using var inputDirectory = new DirectoryHandle(from.Path, from.Entry);
                if (inputDirectory.ObserveFile(name) != entry.Stamp)
                    throw new IOException(Get("SourceChanged", "The selected files changed."));
                await using var read = inputDirectory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, entry.Stamp.Identity, out _);
                var to = OpenParent(output, created);
                using var outputDirectory = new DirectoryHandle(to.Path, to.Entry);
                await using var write = outputDirectory.OpenRegularFile(name, FileMode.CreateNew, FileAccess.Write, null, out _);
                await read.CopyToAsync(write, ct).ConfigureAwait(false);
                File.SetUnixFileMode(write.SafeFileHandle, entry.Stamp.Mode & (UnixFileMode)0x1ff);
                if (inputDirectory.ObserveOpenedFile(read) != entry.Stamp)
                    throw new IOException(Get("SourceChanged", "The selected files changed."));
            }
            VerifySource();
            parent.Verify();
            created.Verify();
            ct.ThrowIfCancellationRequested();
            destination.PublishNewDirectory(stagingName, staging.Identity, target);
            published = true;
            return Path.Combine(plan.Destination, plan.EntryFile);
        }
        finally
        {
            if (!published)
            {
                try { StoreDirectoryDeletionHelper.DeleteDirectoryTree(created, CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        void VerifySource()
        {
            plan.Source.Verify();
            ct.ThrowIfCancellationRequested();
            if (plan.SourceStamp is { } expected && source.ObserveDirectory() != expected)
                throw new IOException(Get("SourceChanged", "The selected files changed."));
            foreach (var entry in plan.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var path = Path.Combine(plan.Source.Path, entry.RelativePath);
                var checkPath = entry.IsDirectory ? path : Path.GetDirectoryName(path)!;
                StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(plan.Source, checkPath);
                var check = StoreDirectoryDeletionHelper.CaptureDirectory(checkPath);
                using var directory = new DirectoryHandle(check.Path, check.Entry);
                var stamp = entry.IsDirectory ? directory.ObserveDirectory() : directory.ObserveFile(Path.GetFileName(path));
                if (stamp != entry.Stamp)
                    throw new IOException(Get("SourceChanged", "The selected files changed."));
            }
        }
    }

    private static StoreDirectoryDeletionHelper.DirectoryIdentity OpenParent(string path,
        StoreDirectoryDeletionHelper.DirectoryIdentity root)
    {
        var parent = Path.GetDirectoryName(path)!;
        StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, parent);
        return StoreDirectoryDeletionHelper.CaptureDirectory(parent);
    }
}
