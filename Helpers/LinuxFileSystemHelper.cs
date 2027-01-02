using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Retromind.Helpers;

internal static partial class LinuxFileSystemHelper
{
    private const int CurrentDirectory = -100; // AT_FDCWD
    private const uint FileType = 0x0001; // STATX_TYPE
    private const uint LinkCount = 0x0004; // STATX_NLINK
    private const uint Inode = 0x0100; // STATX_INO
    private const uint Mount = 0x1000; // STATX_MNT_ID
    private const uint UniqueMount = 0x4000; // STATX_MNT_ID_UNIQUE, available since Linux 6.8
    private const int NoFollowNoAutomount = 0x900; // AT_SYMLINK_NOFOLLOW | AT_NO_AUTOMOUNT
    private const int EmptyPath = 0x1000; // AT_EMPTY_PATH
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

    internal static ulong? ReadUniqueMountId(string path) => ReadUniqueMountId(CurrentDirectory, path, NoFollowNoAutomount);

    private static ulong? ReadUniqueMountId(int fd, string path, int flags) =>
        Statx(fd, path, flags, UniqueMount, out var status) == 0 && (status.Mask & UniqueMount) != 0
            ? status.MountId : null;

    // Older kernels only expose reusable mount numbers. /proc/self/mounts signals namespace
    // changes without pinning any archive mount or holding any archive files open.
    internal sealed class MountChangeWatch : IDisposable
    {
        private readonly SafeFileHandle _mounts;
        private bool _changed;

        private MountChangeWatch(SafeFileHandle mounts) => _mounts = mounts;

        internal static MountChangeWatch? Open()
        {
            var fd = LinuxFileSystemHelper.Open("/proc/self/mounts", 0x80000, 0); // O_CLOEXEC
            return fd < 0 ? null : new(new SafeFileHandle(new IntPtr(fd), ownsHandle: true));
        }

        internal bool IsCurrent()
        {
            if (_mounts.IsClosed || _changed)
                return false;
            var descriptor = new PollDescriptor { FileDescriptor = _mounts.DangerousGetHandle().ToInt32(), Events = 0x002 }; // POLLPRI
            _changed = Poll(ref descriptor, 1, 0) != 0;
            return !_changed;
        }

        public void Dispose() => _mounts.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        internal int FileDescriptor;
        internal short Events;
        internal short ReturnedEvents;
    }

    [LibraryImport("libc", EntryPoint = "poll")]
    private static partial int Poll(ref PollDescriptor descriptor, nuint count, int timeout);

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

        linkCount = status.NumberOfLinks;
        return ReadIdentity(status, required, path);
    }

    private static EntryIdentity ReadIdentity(StatxResult status, uint required, string path)
    {
        if ((status.Mask & required) != required)
            throw new IOException($"The filesystem could not identify the mount and entry at '{path}'.");
        return new EntryIdentity(status.MountId, status.Inode, status.DeviceMajor, status.DeviceMinor,
            (ushort)(status.Mode & FileTypeMask));
    }

    // O_NONBLOCK prevents a swapped FIFO from blocking open, and O_NOFOLLOW rejects a swapped link.
    // Do not truncate before checking the descriptor. Writable callers create a new file or resume in place.
    internal static FileStream OpenRegularFile(string path, FileMode mode, FileAccess access,
        EntryIdentity? expected, bool exclusiveLease = false) =>
        OpenRegularFile(path, mode, access, expected, out _, exclusiveLease);

    internal static FileStream OpenRegularFile(string path, FileMode mode, FileAccess access,
        EntryIdentity? expected, out EntryIdentity opened, bool exclusiveLease = false)
    {
        if (mode == FileMode.Open && expected is not { IsRegularFile: true } ||
            expected is { IsRegularFile: false })
            throw new IOException($"The expected file is unavailable or not regular: '{path}'.");

        const int noFollowNonblockingCloseOnExec = 0x80000 | 0x20000 | 0x800;
        var creation = mode switch
        {
            FileMode.Open => 0,
            FileMode.CreateNew => 0x40 | 0x80, // O_CREAT | O_EXCL
            FileMode.OpenOrCreate => 0x40,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        var fd = Open(path, noFollowNonblockingCloseOnExec | creation | ((int)access - 1), 384); // 0600
        if (fd < 0)
            throw FileError($"Could not open regular file '{path}'", Marshal.GetLastPInvokeError());

        var handle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        try
        {
            const uint fields = FileType | Inode | Mount;
            if (Statx(fd, "", EmptyPath, fields, out var status) != 0)
                throw new IOException($"Could not inspect open file '{path}' (errno {Marshal.GetLastPInvokeError()}).");
            var actual = ReadIdentity(status, fields, path);
            if (!actual.IsRegularFile || (expected.HasValue && expected.Value != actual) ||
                ReadEntryIdentity(path) != actual)
                throw new IOException($"The file changed or is not regular: '{path}'.");
            if (exclusiveLease && FileLock(fd, 2 | 4) != 0) // LOCK_EX | LOCK_NB
                throw new IOException($"Could not acquire the file lease for '{path}'.");
            opened = actual;
            return new FileStream(handle, access, bufferSize: 128 * 1024);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static bool TryRename(string source, string destination)
    {
        if (Rename(source, destination) == 0)
            return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == 18) // EXDEV
            return false;
        throw FileError($"Could not rename '{source}' to '{destination}'", error);
    }

    internal static void FlushDirectory(string path)
    {
        const int directoryCloseOnExec = 0x10000 | 0x80000;
        var fd = Open(path, directoryCloseOnExec, 0);
        if (fd < 0)
            throw new IOException($"Could not open directory '{path}' (errno {Marshal.GetLastPInvokeError()}).");
        using var handle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        Synchronize(handle, $"directory '{path}'");
    }

    internal static void Synchronize(SafeFileHandle handle, string description)
    {
        if (Fsync(handle) != 0)
            throw FileError($"Could not synchronize {description}", Marshal.GetLastPInvokeError());
    }

    private static IOException FileError(string message, int errno) => new($"{message} (errno {errno}).", errno);

    internal static void Unlink(string path)
    {
        if (UnlinkEntry(path) != 0)
            throw new IOException($"Could not unlink '{path}' (errno {Marshal.GetLastPInvokeError()}).");
    }

    internal static bool IsOwnedWithMode(string path, UnixFileMode mode)
    {
        const uint modeAndUser = 0x0002 | 0x0008; // STATX_MODE | STATX_UID
        return Statx(CurrentDirectory, path, NoFollowNoAutomount, modeAndUser, out var status) == 0 &&
               (status.Mask & modeAndUser) == modeAndUser && status.UserId == GetEffectiveUserId() &&
               (status.Mode & ~FileTypeMask) == (int)mode;
    }

    internal static bool IsRegularFile(string path) => TryRegularFile(CurrentDirectory, path, 0) == true;

    // EPERM (filtered syscall), EINVAL, ENOSYS or EOPNOTSUPP.
    private static bool TypeQueryUnavailable(int errno) => errno is 1 or 22 or 38 or 95;

    // A missing type query is distinct from an absent or non-regular file.
    private static bool? TryRegularFile(int directory, string path, int flags)
    {
        try
        {
            if (Statx(directory, path, flags, FileType, out var status) != 0)
                return TypeQueryUnavailable(Marshal.GetLastPInvokeError()) ? null : false;
            return (status.Mask & FileType) == 0 ? null : (status.Mode & FileTypeMask) == RegularFile;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    internal static bool IsRegularImportFile(string path) => IsRegularImportFile(CurrentDirectory, path, 0);

    private static bool IsRegularImportFile(int directory, string path, int flags)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Folder import requires Linux file type checks.");
        if (TryRegularFile(directory, path, flags) is { } regular)
            return regular;

        // Only the folder import permits a legacy type check. Unlike statx, struct stat
        // is ABI-specific. Never guess its layout or turn a missing API into an empty scan.
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Folder import requires statx on this platform.");
        try
        {
            if (FileStatusAt(directory, path, out var status, flags) == 0)
                return (status.Mode & FileTypeMask) == RegularFile;
            if (TypeQueryUnavailable(Marshal.GetLastPInvokeError()))
                throw new PlatformNotSupportedException("Folder import requires statx or fstatat.");
            return false;
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("Folder import requires statx or fstatat.", ex);
        }
    }

    // Follow selected links, but never block on a FIFO swapped in after enumeration.
    // Validate the open descriptor, so a second path lookup cannot redirect the read.
    internal static FileStream OpenImportCue(string path)
    {
        const int flags = 0x80000 | 0x800 | 0x100; // O_CLOEXEC | O_NONBLOCK | O_NOCTTY
        var fd = Open(path, flags, 0);
        if (fd < 0)
            throw FileError("Could not open CUE file", Marshal.GetLastPInvokeError());
        var handle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        try
        {
            if (!IsRegularImportFile(fd, "", EmptyPath))
                throw new IOException("The opened CUE file is not regular.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct LinuxX64Stat
    {
        [FieldOffset(24)] public uint Mode;
    }

    [LibraryImport("libc", EntryPoint = "fstatat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int FileStatusAt(int directory, string path, out LinuxX64Stat status, int flags);

    // The Linux UAPI fixes the size and offsets of struct statx across architectures.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxResult
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint NumberOfLinks;
        [FieldOffset(20)] public uint UserId;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public uint BirthNanoseconds;
        [FieldOffset(96)] public long ChangeTimeSeconds;
        [FieldOffset(104)] public uint ChangeTimeNanoseconds;
        [FieldOffset(112)] public long WriteTimeSeconds;
        [FieldOffset(120)] public uint WriteTimeNanoseconds;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
        [FieldOffset(144)] public ulong MountId;
    }

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUserId();

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(int directory, string path, int flags, uint mask, out StatxResult result);

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int FileLock(int fd, int operation);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(SafeFileHandle fd);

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
