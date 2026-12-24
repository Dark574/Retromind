using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Retromind.Helpers;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.LocalArchive;

// The original ZIP remains under its shared archive lease. Only this owned,
// temporary directory is expanded and removed by the installation workflow.
internal sealed class LocalArchiveZipWork(Guid operation, StoreDirectoryDeletionHelper.DirectoryIdentity directory,
    LocalInstallerSource source) : IDisposable
{
    private const string Marker = "owner.json";
    private sealed record Owner(Guid Operation, EntryIdentity Directory);
    internal LocalInstallerSource Source { get; } = source;

    private static string Root(string profile) => Path.Combine(profile, "State", "LocalInstallerWork");

    internal static LocalArchiveZipWork Extract(string profile, Guid operation, LocalInstallerSource zip, string entry, CancellationToken ct,
        (string Path, string Relative, FileStamp Stamp)[] companions)
    {
        var root = StoreDirectoryDeletionHelper.PrepareDirectory(Root(profile));
        using var parent = new DirectoryHandle(root.Path, root.Entry);
        var name = "zip-" + operation.ToString("N") + "-" + Guid.NewGuid().ToString("N");
        using var work = parent.CreateChildDirectory(name);
        var directory = new StoreDirectoryDeletionHelper.DirectoryIdentity(Path.Combine(root.Path, name), work.Identity);
        try
        {
            using (var marker = work.OpenRegularFile(Marker, FileMode.CreateNew, FileAccess.Write, null, out _))
            {
                JsonSerializer.Serialize(marker, new Owner(operation, work.Identity));
                marker.Flush(true);
            }
            work.Flush();
            parent.Flush();
            using var content = work.CreateChildDirectory("content");
            var destination = new StoreDirectoryDeletionHelper.DirectoryIdentity(Path.Combine(directory.Path, "content"), content.Identity);
            zip.Verify();
            using (var input = OpenRegularFile(zip.Path, FileMode.Open, FileAccess.Read, zip.Stamp.Identity))
                ItchPackageExtractor.Extract(input, destination, ct);
            zip.Verify();
            var source = LocalInstallerSource.Inspect(Path.Combine(destination.Path, entry));
            if (source == null || source.Platform != zip.Platform)
                throw new LocalArchiveException(LocalArchiveFailure.UnsupportedInstaller, entry);
            if (companions.Length != 0)
            {
                if (!StoreDiskSpaceHelper.TryGetAvailableBytes(source.Directory.Path, out var free) ||
                    free < StoreDiskSpaceHelper.FreeSpaceReserveBytes + (decimal)companions.Sum(part => part.Stamp.Size))
                    throw new LocalArchiveException(LocalArchiveFailure.InsufficientSpace, source.Directory.Path);
                using var output = new DirectoryHandle(source.Directory.Path, source.Directory.Entry);
                var buffer = new byte[128 * 1024];
                foreach (var part in companions)
                {
                    ct.ThrowIfCancellationRequested();
                    using var target = OpenCompanionParent(output, part.Relative, out var fileName);
                    using var input = OpenRegularFile(part.Path, FileMode.Open, FileAccess.Read, part.Stamp.Identity);
                    using var file = target.OpenRegularFile(fileName, FileMode.CreateNew, FileAccess.Write, null, out _);
                    int count;
                    while ((count = input.Read(buffer)) != 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        file.Write(buffer, 0, count);
                    }
                    if (file.Length != part.Stamp.Size) throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Path);
                    file.Flush(true);
                    target.Flush();
                }
            }
            return new(operation, directory, source);
        }
        catch (Exception ex)
        {
            TryRemove(directory, operation);
            if (ex is ItchException { Failure: ItchFailure.InsufficientSpace })
                throw new LocalArchiveException(LocalArchiveFailure.InsufficientSpace, zip.Path, ex);
            if (ex is ItchException or InvalidDataException or EndOfStreamException)
                throw new LocalArchiveException(LocalArchiveFailure.UnsupportedInstaller, zip.Path, ex);
            throw;
        }
    }

    private static DirectoryHandle OpenCompanionParent(DirectoryHandle root, string relative, out string name)
    {
        if (!LocalArchiveStore.TransferPath(relative)) throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile, relative);
        var parts = relative.Split('/');
        var finalName = parts[^1];
        name = finalName;
        var directory = root.Duplicate();
        try
        {
            foreach (var part in parts[..^1])
            {
                if (directory.EnumerateNames().Any(existing => existing != part && existing.Equals(part, StringComparison.OrdinalIgnoreCase)))
                    throw new LocalArchiveException(LocalArchiveFailure.TargetExists, relative);
                var child = directory.ReadEntry(part, out _) is { } identity ? directory.OpenChildDirectory(part, identity) : directory.CreateChildDirectory(part);
                directory.Dispose();
                directory = child;
            }
            if (directory.EnumerateNames().Any(existing => existing.Equals(finalName, StringComparison.OrdinalIgnoreCase)))
                throw new LocalArchiveException(LocalArchiveFailure.TargetExists, relative);
            return directory;
        }
        catch { directory.Dispose(); throw; }
    }

    public void Dispose() => TryRemove(directory, operation);

    internal static void Recover(string profile)
    {
        try
        {
            if (ReadEntryIdentity(Root(profile)) == null) return;
            var root = StoreDirectoryDeletionHelper.CaptureDirectory(Root(profile));
            using var parent = new DirectoryHandle(root.Path, root.Entry);
            foreach (var name in parent.EnumerateNames())
            {
                if (!name.StartsWith("zip-", StringComparison.Ordinal) || parent.ReadEntry(name, out _) is not { IsDirectory: true } identity)
                    continue;
                try
                {
                    using var work = parent.OpenChildDirectory(name, identity);
                    if (work.ObserveFile(Marker) is not { Size: > 0 and <= 4096 } stamp) continue;
                    using var marker = work.OpenRegularFile(Marker, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
                    var owner = JsonSerializer.Deserialize<Owner>(marker);
                    if (owner == null || owner.Operation == Guid.Empty || owner.Directory != work.Identity ||
                        !name.StartsWith("zip-" + owner.Operation.ToString("N") + "-", StringComparison.Ordinal)) continue;
                    TryRemove(new(Path.Combine(root.Path, name), identity), owner.Operation);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static void TryRemove(StoreDirectoryDeletionHelper.DirectoryIdentity directory, Guid operation)
    {
        if (LaunchProcessOwnership.HasRunningSession(operation)) return;
        try { StoreDirectoryDeletionHelper.DeleteDirectoryTree(directory, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }
}
