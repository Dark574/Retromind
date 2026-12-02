using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Retromind.Helpers;

internal static partial class LinuxFileSystemHelper
{
    private const int CurrentDirectory = -100; // AT_FDCWD
    private const uint FileType = 0x0001; // STATX_TYPE
    private const ushort FileTypeMask = 0xF000;
    private const ushort RegularFile = 0x8000;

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
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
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
