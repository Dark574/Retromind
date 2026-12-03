using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Retromind.Helpers;

internal static partial class LinuxFileSystemHelper
{
    private const int CurrentDirectory = -100; // AT_FDCWD
    private const uint FileType = 0x0001; // STATX_TYPE
    private const uint LinkCount = 0x0004; // STATX_NLINK
    private const uint Inode = 0x0100; // STATX_INO
    private const uint Mount = 0x1000; // STATX_MNT_ID
    private const int NoFollowNoAutomount = 0x900; // AT_SYMLINK_NOFOLLOW | AT_NO_AUTOMOUNT
    private const ushort FileTypeMask = 0xF000;
    private const ushort RegularFile = 0x8000;

    internal readonly record struct EntryIdentity(ulong MountId, ulong Inode, uint DeviceMajor, uint DeviceMinor,
        ushort FileType)
    {
        internal bool IsDirectory => FileType == 0x4000;
        internal bool IsLink => FileType == 0xA000;
        internal bool IsRegularFile => FileType == RegularFile;
    }

    internal static EntryIdentity? ReadEntryIdentity(string path) => ReadEntryIdentity(path, requireLinkCount: false, out _);

    internal static EntryIdentity? ReadEntryIdentity(string path, out uint linkCount) =>
        ReadEntryIdentity(path, requireLinkCount: true, out linkCount);

    private static EntryIdentity? ReadEntryIdentity(string path, bool requireLinkCount, out uint linkCount)
    {
        var required = FileType | Inode | Mount | (requireLinkCount ? LinkCount : 0);
        linkCount = 0;
        if (Statx(CurrentDirectory, path, NoFollowNoAutomount, required, out var status) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) // ENOENT
                return null;
            throw new IOException($"Could not inspect '{path}' (errno {error}).");
        }

        if ((status.Mask & required) != required)
            throw new IOException($"The filesystem could not identify the mount and entry at '{path}'.");

        linkCount = status.NumberOfLinks;
        return new EntryIdentity(status.MountId, status.Inode, status.DeviceMajor, status.DeviceMinor,
            (ushort)(status.Mode & FileTypeMask));
    }

    internal static bool TryRename(string source, string destination)
    {
        if (Rename(source, destination) == 0)
            return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == 18) // EXDEV
            return false;
        throw new IOException($"Could not rename '{source}' to '{destination}' (errno {error}).");
    }

    internal static void Unlink(string path)
    {
        if (UnlinkEntry(path) != 0)
            throw new IOException($"Could not unlink '{path}' (errno {Marshal.GetLastPInvokeError()}).");
    }

    internal static bool IsRegularFile(string path)
    {
        try
        {
            // Follow symlinks as the importer does, while excluding special files and broken links.
            return Statx(CurrentDirectory, path, 0, FileType, out var status) == 0 &&
                   (status.Mask & FileType) != 0 && (status.Mode & FileTypeMask) == RegularFile;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    // The Linux UAPI fixes the size and offsets of struct statx across architectures.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxResult
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint NumberOfLinks;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
        [FieldOffset(144)] public ulong MountId;
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(int directory, string path, int flags, uint mask, out StatxResult result);

    [LibraryImport("libc", EntryPoint = "rename", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Rename(string source, string destination);

    [LibraryImport("libc", EntryPoint = "unlink", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int UnlinkEntry(string path);

    internal static void EnsureExecutableBitBestEffort(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        try
        {
            var currentMode = File.GetUnixFileMode(filePath);
            var executableMode = currentMode |
                                 UnixFileMode.UserExecute |
                                 UnixFileMode.GroupExecute |
                                 UnixFileMode.OtherExecute;

            if (executableMode != currentMode)
                File.SetUnixFileMode(filePath, executableMode);
        }
        catch
        {
            // Best-effort: launch/install workflows must not fail solely on this adjustment.
        }
    }
}
