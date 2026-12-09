using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Retromind.Helpers;

internal static partial class LinuxFileSystemHelper
{
    internal sealed class DirectoryHandle : IDisposable
    {
        private const int NoFollowCloseOnExec = 0x20000 | 0x80000;
        private const int DirectoryFlags = NoFollowCloseOnExec | 0x10000;
        private const uint IdentityFields = FileType | Inode | Mount | LinkCount;
        private readonly SafeFileHandle _handle;

        internal EntryIdentity Identity { get; }

        internal DirectoryHandle(string path, EntryIdentity expected)
            : this(Open(path, DirectoryFlags, 0), expected, path) { }

        private DirectoryHandle(int fd, EntryIdentity expected, string label)
        {
            _handle = Own(fd, label);
            try
            {
                Identity = Inspect(fd, label, out _);
                if (!Identity.IsDirectory || Identity != expected)
                    throw new IOException($"The directory changed: '{label}'.");
            }
            catch
            {
                _handle.Dispose();
                throw;
            }
        }

        internal EntryIdentity? ReadEntry(string name, out uint links)
        {
            RequireChildName(name);
            var fd = _handle.DangerousGetHandle().ToInt32();
            links = 0;
            if (Statx(fd, name, NoFollowNoAutomount, IdentityFields, out var status) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 2) // ENOENT
                    return null;
                throw new IOException($"Could not inspect archive entry '{name}' (errno {error}).");
            }
            links = status.NumberOfLinks;
            return ReadIdentity(status, IdentityFields, name);
        }

        internal DirectoryHandle OpenChildDirectory(string name, EntryIdentity expected)
        {
            RequireChildName(name);
            if (!expected.IsDirectory || expected.MountId != Identity.MountId)
                throw new IOException($"The archive directory is linked or mounted: '{name}'.");
            return new DirectoryHandle(OpenAt(_handle, name, DirectoryFlags, 0), expected, name);
        }

        internal EntryIdentity? ReadRegularFile(string name)
        {
            var entry = ReadEntry(name, out var links);
            if (entry is { } file && (!file.IsRegularFile || file.MountId != Identity.MountId || links != 1))
                throw new IOException($"The archive metadata entry is linked, mounted or not regular: '{name}'.");
            return entry;
        }

        internal FileStream OpenRegularFile(string name, FileMode mode, FileAccess access,
            EntryIdentity? expected, out EntryIdentity opened)
        {
            RequireChildName(name);
            var creation = mode switch
            {
                FileMode.Open when expected != null => 0,
                FileMode.CreateNew => 0x40 | 0x80, // O_CREAT | O_EXCL
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
            var fd = OpenAt(_handle, name, NoFollowCloseOnExec | 0x800 | creation | ((int)access - 1), 384);
            var handle = Own(fd, name);
            try
            {
                opened = Inspect(fd, name, out var links);
                if (!opened.IsRegularFile || opened.MountId != Identity.MountId || links != 1 ||
                    expected != null && opened != expected || ReadRegularFile(name) != opened)
                    throw new IOException($"The archive metadata entry changed: '{name}'.");
                return new FileStream(handle, access);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        internal void Replace(string temporary, EntryIdentity created, string target, EntryIdentity? expected)
        {
            if (ReadRegularFile(temporary) != created || ReadRegularFile(target) != expected)
                throw new IOException($"The archive metadata entry changed before publication: '{target}'.");
            if (RenameAt(_handle, temporary, _handle, target) != 0)
                throw new IOException($"Could not publish archive metadata '{target}' (errno {Marshal.GetLastPInvokeError()}).");
        }

        internal void RemoveTemporary(string name, EntryIdentity created)
        {
            if (ReadRegularFile(name) == created && UnlinkAt(_handle, name, 0) != 0)
                throw new IOException($"Could not remove temporary archive metadata '{name}' (errno {Marshal.GetLastPInvokeError()}).");
        }

        internal void Flush()
        {
            if (Fsync(_handle) != 0)
                throw new IOException($"Could not synchronize the archive directory (errno {Marshal.GetLastPInvokeError()}).");
        }

        internal static bool TryTakeExclusiveLease(FileStream stream)
        {
            if (FileLock(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), 2 | 4) == 0) // LOCK_EX | LOCK_NB
                return true;
            var error = Marshal.GetLastPInvokeError();
            if (error == 11) // EWOULDBLOCK
                return false;
            throw new IOException($"Could not lock archive metadata (errno {error}).");
        }

        private static EntryIdentity Inspect(int fd, string label, out uint links)
        {
            if (Statx(fd, "", EmptyPath, IdentityFields, out var status) != 0)
                throw new IOException($"Could not inspect opened archive entry '{label}' (errno {Marshal.GetLastPInvokeError()}).");
            links = status.NumberOfLinks;
            return ReadIdentity(status, IdentityFields, label);
        }

        private static SafeFileHandle Own(int fd, string label)
        {
            if (fd < 0)
                throw new IOException($"Could not open archive entry '{label}' (errno {Marshal.GetLastPInvokeError()}).");
            return new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        }

        private static void RequireChildName(string name)
        {
            if (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\0'))
                throw new ArgumentException("Expected a single archive entry name.", nameof(name));
        }

        public void Dispose() => _handle.Dispose();
    }

    [LibraryImport("libc", EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenAt(SafeFileHandle directory, string name, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "renameat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameAt(SafeFileHandle sourceDirectory, string source, SafeFileHandle targetDirectory, string target);

    [LibraryImport("libc", EntryPoint = "unlinkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int UnlinkAt(SafeFileHandle directory, string name, int flags);
}
