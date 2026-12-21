using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Retromind.Helpers;

internal static partial class LinuxFileSystemHelper
{
    // Keep the existing IOException contract for callers outside the removal planner.
    private const string UnsafeEntryKey = "Retromind.UnsafeArchiveEntry";
    private static IOException UnsafeEntry(string message) => new(message) { Data = { [UnsafeEntryKey] = true } };
    internal static bool IsUnsafeEntry(IOException error) => error.Data[UnsafeEntryKey] is true;

    internal sealed class DirectoryHandle : IDisposable
    {
        private const int NoFollowCloseOnExec = 0x20000 | 0x80000;
        private const int DirectoryFlags = NoFollowCloseOnExec | 0x10000;
        private const uint IdentityFields = FileType | Inode | Mount | LinkCount;
        private readonly SafeFileHandle _handle;

        internal EntryIdentity Identity { get; }
        internal bool IsClosed => _handle.IsClosed;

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
                var exception = new IOException($"Could not inspect archive entry '{name}' (errno {error}).");
                exception.Data["LinuxErrno"] = error;
                throw exception;
            }
            links = status.NumberOfLinks;
            return ReadIdentity(status, IdentityFields, name);
        }

        internal DirectoryHandle OpenChildDirectory(string name, EntryIdentity expected)
        {
            RequireChildName(name);
            if (!expected.IsDirectory || expected.MountId != Identity.MountId)
                throw UnsafeEntry($"The archive directory is linked or mounted: '{name}'.");
            return new DirectoryHandle(OpenAt(_handle, name, DirectoryFlags, 0), expected, name);
        }

        internal DirectoryHandle CreateChildDirectory(string name)
        {
            RequireChildName(name);
            if (MkdirAt(_handle, name, 448) != 0) // 0700
                throw FileError($"Could not create archive directory '{name}'", Marshal.GetLastPInvokeError());
            var entry = ReadEntry(name, out _) ?? throw new IOException("The new archive directory disappeared.");
            return OpenChildDirectory(name, entry);
        }

        internal void PublishNewDirectory(string temporary, EntryIdentity created, string target, DirectoryHandle? destination = null)
        {
            destination ??= this;
            if (!created.IsDirectory || ReadEntry(temporary, out _) != created || destination.ReadEntry(target, out _) != null)
                throw new IOException($"Could not publish archive directory '{target}'.");
            if (RenameAt2(_handle, temporary, destination._handle, target, 1) != 0)
                throw FileError($"Could not publish archive directory '{target}'", Marshal.GetLastPInvokeError());
        }

        internal void ExchangeDirectories(string first, EntryIdentity firstIdentity, string second, EntryIdentity secondIdentity)
        {
            if (!firstIdentity.IsDirectory || !secondIdentity.IsDirectory || firstIdentity.MountId != Identity.MountId ||
                secondIdentity.MountId != Identity.MountId || ReadEntry(first, out _) != firstIdentity ||
                ReadEntry(second, out _) != secondIdentity || RenameAt2(_handle, first, _handle, second, 2) != 0)
                throw new IOException($"Could not atomically exchange installation directory '{second}'.");
        }

        internal void MoveEntryTo(string name, DirectoryHandle destination, string target)
        {
            RequireChildName(name);
            RequireChildName(target);
            if (RenameAt2(_handle, name, destination._handle, target, 1) != 0)
                throw FileError($"Could not move the verified entry '{name}'", Marshal.GetLastPInvokeError());
        }

        internal static bool TryCloneFile(FileStream source, FileStream destination) =>
            Ioctl(destination.SafeFileHandle, 0x40049409, source.SafeFileHandle.DangerousGetHandle().ToInt32()) == 0;

        internal void SetMode(UnixFileMode mode) => File.SetUnixFileMode(_handle, mode);

        internal void RemoveEmptyChildDirectory(string name, EntryIdentity created)
        {
            if (ReadEntry(name, out _) == created && UnlinkAt(_handle, name, 0x200) != 0)
                throw new IOException($"Could not remove temporary archive directory '{name}'.");
        }

        internal DirectoryHandle Duplicate() => new(OpenAt(_handle, ".", DirectoryFlags, 0), Identity, ".");

        internal System.Collections.Generic.IEnumerable<string> EnumerateNames()
        {
            var handlePath = $"/proc/self/fd/{_handle.DangerousGetHandle().ToInt32()}";
            foreach (var path in Directory.EnumerateFileSystemEntries(handlePath))
                yield return Path.GetFileName(path);
        }

        internal FileStamp? ObserveFile(string name)
        {
            RequireChildName(name);
            return Observe(_handle, name, NoFollowNoAutomount);
        }

        // Presentation only: a hard-linked regular file can contribute its size
        // to an inventory. All operational observations retain the single-link rule.
        internal FileStamp? ObserveFileForDisplay(string name)
        {
            RequireChildName(name);
            return Observe(_handle, name, NoFollowNoAutomount, out _, false, allowMultipleLinks: true);
        }

        // O_PATH pins the object, including an installer with mode 0000, without read access.
        internal SafeFileHandle PinFile(string name, FileStamp expected)
        {
            RequireChildName(name);
            var handle = Own(OpenAt(_handle, name, NoFollowCloseOnExec | 0x200000, 0), name);
            try
            {
                if (ObservePinned(handle) != expected || ObserveFile(name) != expected)
                    throw UnsafeEntry("The selected archive file changed.");
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        internal FileStamp ObservePinned(SafeFileHandle handle) =>
            Observe(handle, "", EmptyPath) ?? throw UnsafeEntry("The pinned file vanished.");

        internal FileStamp ObserveOpenedFile(FileStream stream) =>
            Observe(stream.SafeFileHandle, "", EmptyPath) ?? throw new IOException("The opened archive file vanished.");

        internal FileStamp ObserveDirectory() => Observe(_handle, "", EmptyPath, directory: true) ??
            throw new IOException("The opened archive directory vanished.");

        internal (FileStamp Stamp, string Target) ReadLink(string name)
        {
            RequireChildName(name);
            var before = Observe(_handle, name, NoFollowNoAutomount, symbolicLink: true) ??
                throw new IOException($"The symbolic link disappeared: '{name}'.");
            Span<byte> bytes = stackalloc byte[4096];
            var count = ReadLinkAt(_handle, name, bytes, (nuint)bytes.Length);
            if (count <= 0 || count == bytes.Length || Observe(_handle, name, NoFollowNoAutomount, symbolicLink: true) != before)
                throw new IOException($"The symbolic link changed or could not be read: '{name}'.");
            try { return (before, new UTF8Encoding(false, true).GetString(bytes[..(int)count])); }
            catch (DecoderFallbackException) { throw new IOException($"The symbolic link has an unsupported target: '{name}'."); }
        }

        internal void CreateLink(string name, string target)
        {
            RequireChildName(name);
            if (SymlinkAt(target, _handle, name) != 0)
                throw new IOException($"Could not preserve symbolic link '{name}'.");
        }

        internal bool RemoveVerifiedLink(string name, FileStamp expected)
        {
            RequireChildName(name);
            return Observe(_handle, name, NoFollowNoAutomount, symbolicLink: true) == expected && UnlinkAt(_handle, name, 0) == 0;
        }

        internal FileStamp? ObserveFile(string name, out (long Seconds, uint Nanoseconds)? birth)
        {
            RequireChildName(name);
            return Observe(_handle, name, NoFollowNoAutomount, out birth, includeBirth: true);
        }

        private FileStamp? Observe(SafeFileHandle fd, string name, int flags, bool directory = false, bool symbolicLink = false) =>
            Observe(fd, name, flags, out _, false, directory, symbolicLink);

        private FileStamp? Observe(SafeFileHandle fd, string name, int flags, out (long, uint)? birth,
            bool includeBirth, bool directory = false, bool symbolicLink = false, bool allowMultipleLinks = false)
        {
            const uint birthTime = 0x0800; // STATX_BTIME is optional, even on a successful call.
            birth = null;
            const uint fields = IdentityFields | 0x0200 | 0x0080 | 0x0040 | 0x0002; // size, change time, modification time, mode
            if (Statx(fd.DangerousGetHandle().ToInt32(), name, flags, includeBirth ? fields | birthTime : fields, out var status) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 2)
                    return null;
                var exception = new IOException($"Could not inspect archive file '{name}' (errno {error}).");
                exception.Data["LinuxErrno"] = error;
                throw exception;
            }
            var identity = ReadIdentity(status, fields, name);
            if (identity.MountId != Identity.MountId ||
                (directory ? identity != Identity : !(symbolicLink ? identity.IsLink : identity.IsRegularFile) ||
                    !allowMultipleLinks && status.NumberOfLinks != 1))
                throw UnsafeEntry($"The archive entry is linked, mounted or has an unexpected type: '{name}'.");
            if (includeBirth && (status.Mask & birthTime) != 0)
                birth = (status.BirthSeconds, status.BirthNanoseconds);
            return new FileStamp(identity, checked((long)status.Size), status.ChangeTimeSeconds, status.ChangeTimeNanoseconds,
                status.WriteTimeSeconds, status.WriteTimeNanoseconds, (UnixFileMode)(status.Mode & 0x0fff));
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
                throw FileError($"Could not publish archive metadata '{target}'", Marshal.GetLastPInvokeError());
        }

        internal void PublishNew(string temporary, EntryIdentity created, string target)
        {
            if (ReadRegularFile(temporary) != created || ReadRegularFile(target) != null)
                throw new IOException($"The archive metadata destination is occupied: '{target}'.");
            if (RenameAt2(_handle, temporary, _handle, target, 1) != 0) // RENAME_NOREPLACE
                throw FileError($"Could not publish new archive metadata '{target}'", Marshal.GetLastPInvokeError());
        }

        internal void RemoveTemporary(string name, EntryIdentity created)
        {
            if (ReadRegularFile(name) == created && UnlinkAt(_handle, name, 0) != 0)
                throw new IOException($"Could not remove temporary archive metadata '{name}' (errno {Marshal.GetLastPInvokeError()}).");
        }

        internal VerifiedFileRemoval RemoveVerifiedFile(string name, FileStamp expected)
        {
            var actual = ObserveFile(name);
            if (actual == null)
                return VerifiedFileRemoval.Missing;
            if (actual != expected)
                return VerifiedFileRemoval.Changed;
            // unlinkat binds the directory, but Linux can resolve a different name after this last observation.
            if (UnlinkAt(_handle, name, 0) == 0)
                return VerifiedFileRemoval.Removed;
            return Marshal.GetLastPInvokeError() switch
            {
                2 => VerifiedFileRemoval.Missing, // ENOENT
                1 or 13 or 30 => VerifiedFileRemoval.AccessDenied, // EPERM, EACCES, EROFS
                16 or 26 => VerifiedFileRemoval.Busy, // EBUSY, ETXTBSY
                _ => VerifiedFileRemoval.Failed
            };
        }

        internal bool WasUnlinked(FileStream opened, EntryIdentity expected) =>
            WasUnlinked(opened.SafeFileHandle, expected);

        internal bool WasUnlinked(SafeFileHandle opened, EntryIdentity expected) =>
            Inspect(opened.DangerousGetHandle().ToInt32(), "removed archive file", out var links) == expected &&
            links == 0;

        internal string? ReadExtFileSystemBinding()
        {
            if (IntPtr.Size != 8 || Fstatfs(_handle, out var fileSystem) != 0 ||
                fileSystem.Type != 0xEF53 || fileSystem.Id == 0)
                return null;
            return $"{fileSystem.Id:X16}:{Identity.Inode:X16}";
        }

        internal bool IsVolatileFileSystem()
        {
            if (IntPtr.Size != 8)
                throw new IOException("The filesystem type cannot be verified on this architecture.");
            if (Fstatfs(_handle, out var status) != 0)
                throw new IOException($"Could not verify the archive filesystem type (errno {Marshal.GetLastPInvokeError()}).");
            return status.Type is 0x01021994 or 0x858458f6; // tmpfs or ramfs
        }

        internal ulong? ReadUniqueMountId() =>
            LinuxFileSystemHelper.ReadUniqueMountId(_handle.DangerousGetHandle().ToInt32(), "", EmptyPath);

        internal void Flush() => Synchronize(_handle, "the archive directory");

        internal static bool TryTakeExclusiveLease(FileStream stream) => TryTakeLease(stream, 2);

        internal static bool TryTakeSharedLease(FileStream stream) => TryTakeLease(stream, 1);

        private static bool TryTakeLease(FileStream stream, int kind)
        {
            if (FileLock(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), kind | 4) == 0) // LOCK_NB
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
                throw FileError($"Could not open archive entry '{label}'", Marshal.GetLastPInvokeError());
            return new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        }

        private static void RequireChildName(string name)
        {
            if (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\0'))
                throw new ArgumentException("Expected a single archive entry name.", nameof(name));
        }

        public void Dispose() => _handle.Dispose();
    }

    internal readonly record struct FileStamp(EntryIdentity Identity, long Size, long ChangeSeconds, uint ChangeNanoseconds,
        long WriteSeconds, uint WriteNanoseconds, UnixFileMode Mode = 0);

    internal enum VerifiedFileRemoval { Removed, Missing, Changed, AccessDenied, Busy, Failed }

    [LibraryImport("libc", EntryPoint = "openat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenAt(SafeFileHandle directory, string name, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "renameat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameAt(SafeFileHandle sourceDirectory, string source, SafeFileHandle targetDirectory, string target);

    [LibraryImport("libc", EntryPoint = "renameat2", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int RenameAt2(SafeFileHandle sourceDirectory, string source, SafeFileHandle targetDirectory, string target, uint flags);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int Ioctl(SafeFileHandle file, nuint request, int sourceFd);

    [LibraryImport("libc", EntryPoint = "readlinkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial nint ReadLinkAt(SafeFileHandle directory, string name, Span<byte> buffer, nuint size);

    [LibraryImport("libc", EntryPoint = "symlinkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int SymlinkAt(string target, SafeFileHandle directory, string name);

    [LibraryImport("libc", EntryPoint = "mkdirat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int MkdirAt(SafeFileHandle directory, string name, uint mode);

    [LibraryImport("libc", EntryPoint = "unlinkat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int UnlinkAt(SafeFileHandle directory, string name, int flags);

    [StructLayout(LayoutKind.Explicit, Size = 120)]
    private struct StatFs64
    {
        [FieldOffset(0)] internal long Type;
        [FieldOffset(56)] internal ulong Id;
    }

    [LibraryImport("libc", EntryPoint = "fstatfs", SetLastError = true)]
    private static partial int Fstatfs(SafeFileHandle directory, out StatFs64 status);
}
