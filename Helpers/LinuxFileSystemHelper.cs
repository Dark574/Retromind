using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Retromind.Helpers;

internal static partial class LinuxFileSystemHelper
{
    private const int CurrentDirectory = -100; // AT_FDCWD
    private const uint FileType = 0x0001; // STATX_TYPE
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

    internal static EntryIdentity? ReadEntryIdentity(string path)
    {
        const uint required = FileType | Inode | Mount;
        if (Statx(CurrentDirectory, path, NoFollowNoAutomount, required, out var status) != 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) // ENOENT
                return null;
            throw new IOException($"Could not inspect '{path}' (errno {error}).");
        }

        if ((status.Mask & required) != required)
            throw new IOException($"The filesystem could not identify the mount and entry at '{path}'.");

        return new EntryIdentity(status.MountId, status.Inode, status.DeviceMajor, status.DeviceMinor,
            (ushort)(status.Mode & FileTypeMask));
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
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
        [FieldOffset(144)] public ulong MountId;
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(int directory, string path, int flags, uint mask, out StatxResult result);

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
