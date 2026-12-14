using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

internal static class ItchPackageExtractor
{
    private const int MaxEntries = 100_000;
    private const long MaxExpandedBytes = 256L * 1024 * 1024 * 1024;
    internal const string ReceiptName = ".retromind-itch-install.json";

    internal static bool HasGzipHeader(ReadOnlySpan<byte> prefix) =>
        prefix.Length >= 2 && prefix[0] == 0x1f && prefix[1] == 0x8b;

    internal static bool IsSupportedPrefix(byte[] bytes, int count)
    {
        var prefix = bytes.AsSpan(0, count);
        if (HasZipHeader(prefix))
            return true;
        if (!HasGzipHeader(prefix))
            return false;

        try
        {
            using var compressed = new MemoryStream(bytes, 0, count, writable: false);
            using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
            Span<byte> header = stackalloc byte[512];
            return gzip.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length &&
                   header[0] != 0 && ValidTarChecksum(header) &&
                   header[156] is 0 or (byte)'0' or (byte)'5' or (byte)'x' or (byte)'g' or (byte)'L';
        }
        catch (Exception exception) when (exception is InvalidDataException or ItchException)
        {
            return false;
        }
    }

    private static bool HasZipHeader(ReadOnlySpan<byte> prefix) => prefix.StartsWith("PK\x03\x04"u8);

    internal static void Extract(FileStream package, StoreDirectoryDeletionHelper.DirectoryIdentity directory, CancellationToken ct)
    {
        if (!StoreDiskSpaceHelper.TryGetAvailableBytes(directory.Path, out var free))
            throw new ItchException(ItchFailure.InsufficientSpace);
        var budget = free - StoreDiskSpaceHelper.FreeSpaceReserveBytes;
        long totalExpanded = 0;
        using var target = new LinuxFileSystemHelper.DirectoryHandle(directory.Path, directory.Entry);
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var casing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long nameBytes = 0;
        var buffer = new byte[128 * 1024];
        Span<byte> magic = stackalloc byte[4];
        package.ReadExactly(magic);
        package.Position = 0;
        if (HasGzipHeader(magic))
        {
            CheckTar(package, budget, ct);
            using var gzip = new GZipStream(package, CompressionMode.Decompress, leaveOpen: true);
            using var reader = new TarReader(gzip, leaveOpen: true);
            while (reader.GetNextEntry() is { } entry)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.EntryType is not (TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    throw new ItchException(ItchFailure.InvalidPackage);
                var isDirectory = entry.EntryType == TarEntryType.Directory;
                WriteEntry(entry.Name, entry.Length, isDirectory, entry.Mode, entry.DataStream, null);
            }

            // Force verification of the gzip trailer, while bounding any padding after the TAR end.
            var padding = 0L;
            int count;
            while ((count = gzip.Read(buffer)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                padding += count;
                if (padding > 1024 * 1024 || buffer.AsSpan(0, count).ContainsAnyExcept((byte)0))
                    throw new ItchException(ItchFailure.InvalidPackage);
            }
        }
        else if (HasZipHeader(magic))
        {
            CheckZipDirectory(package);
            using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var mode = (uint)entry.ExternalAttributes >> 16;
                var directoryEntry = entry.FullName.EndsWith('/');
                var kind = mode & 0xf000;
                if (kind != 0 && kind != (directoryEntry ? 0x4000u : 0x8000u) ||
                    (entry.ExternalAttributes & 0x400) != 0)
                    throw new ItchException(ItchFailure.InvalidPackage);
                using var input = directoryEntry ? null : entry.Open();
                WriteEntry(entry.FullName, entry.Length, directoryEntry, (UnixFileMode)(mode & 0x1ff), input, entry.Crc32);
            }
        }
        else
        {
            throw new ItchException(ItchFailure.InvalidPackage);
        }

        if (entries.Count == 0)
            throw new ItchException(ItchFailure.InvalidPackage);
        target.Flush();

        void WriteEntry(string name, long length, bool isDirectory, UnixFileMode mode, Stream? stream, uint? crc)
        {
            if (isDirectory && (name is "." or "./") && length == 0)
                return;
            var parts = PathParts(name.TrimEnd('/'));
            var prefix = "";
            foreach (var part in parts)
            {
                prefix = prefix.Length == 0 ? part : $"{prefix}/{part}";
                if (casing.TryAdd(prefix, prefix))
                    nameBytes += 2 * prefix.Length;
                if (nameBytes > 32L * 1024 * 1024 || casing[prefix] != prefix)
                    throw new ItchException(ItchFailure.InvalidPackage);
            }
            if (!entries.Add(string.Join('/', parts)) || entries.Count > MaxEntries ||
                length < 0 || isDirectory && length != 0)
                throw new ItchException(ItchFailure.InvalidPackage);
            if (length > budget)
                throw new ItchException(ItchFailure.InsufficientSpace);
            if (length > MaxExpandedBytes)
                throw new ItchException(ItchFailure.InvalidPackage);
            budget -= length;
            totalExpanded += length;
            if (totalExpanded > MaxExpandedBytes)
                throw new ItchException(ItchFailure.InvalidPackage);

            using var parent = OpenParents(target, parts, isDirectory ? parts.Length : parts.Length - 1);
            if (isDirectory)
                return;
            using var file = parent.OpenRegularFile(parts[^1], FileMode.CreateNew, FileAccess.Write, null, out _);
            var accumulator = crc.HasValue ? new Crc32Accumulator() : null;
            var remaining = length;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                var wanted = (int)Math.Min(remaining, buffer.Length);
                var read = stream?.Read(buffer, 0, wanted) ?? 0;
                if (read == 0)
                    throw new ItchException(ItchFailure.InvalidPackage);
                accumulator?.Append(buffer.AsSpan(0, read));
                file.Write(buffer, 0, read);
                remaining -= read;
            }
            if (stream?.ReadByte() is >= 0 || accumulator != null && accumulator.GetCurrentHash() != crc)
                throw new ItchException(ItchFailure.InvalidPackage);
            if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                File.SetUnixFileMode(file.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            file.Flush(flushToDisk: true);
            parent.Flush();
        }
    }

    private static LinuxFileSystemHelper.DirectoryHandle OpenParents(LinuxFileSystemHelper.DirectoryHandle root, string[] parts, int count)
    {
        var current = root.Duplicate();
        try
        {
            for (var index = 0; index < count; index++)
            {
                var name = parts[index];
                var child = current.ReadEntry(name, out _) is { } existing
                    ? current.OpenChildDirectory(name, existing)
                    : current.CreateChildDirectory(name);
                using (current)
                    current.Flush();
                current = child;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    internal static string[] PathParts(string name)
    {
        while (name.StartsWith("./", StringComparison.Ordinal))
            name = name[2..];
        var parts = name.Split('/');
        if (name.Length > 2048 || parts.Length > 32 || parts.Any(part => part.Length is 0 or > 255 ||
                part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.') ||
                part.Any(character => char.IsControl(character) || character is '\\' or ':')) ||
            parts[0].Equals(ReceiptName, StringComparison.OrdinalIgnoreCase))
            throw new ItchException(ItchFailure.InvalidPackage);
        return parts;
    }

    // Validate the physical TAR headers before TarReader processes PAX/GNU metadata, and check
    // the gzip trailer even on runtimes that return EOF for a truncated compressed stream.
    private static void CheckTar(Stream source, long budget, CancellationToken ct)
    {
        if (source.Length < 18)
            throw new ItchException(ItchFailure.InvalidPackage);
        Span<byte> trailer = stackalloc byte[8];
        source.Position = source.Length - trailer.Length;
        source.ReadExactly(trailer);
        source.Position = 0;
        using var gzip = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
        var crc = new Crc32Accumulator();
        var buffer = new byte[128 * 1024];
        var header = new byte[512];
        long total = 0;
        for (var index = 0; index < MaxEntries * 2; index++)
        {
            Read(header, header.Length);
            if (!header.AsSpan().ContainsAnyExcept((byte)0))
            {
                Read(header, header.Length);
                if (header.AsSpan().ContainsAnyExcept((byte)0))
                    break;
                int count;
                var padding = 0;
                while ((count = gzip.Read(buffer)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if ((padding += count) > 1024 * 1024 || buffer.AsSpan(0, count).ContainsAnyExcept((byte)0))
                        throw new ItchException(ItchFailure.InvalidPackage);
                    Record(buffer, count);
                }
                if (crc.GetCurrentHash() != BinaryPrimitives.ReadUInt32LittleEndian(trailer) ||
                    unchecked((uint)total) != BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]))
                    break;
                source.Position = 0;
                return;
            }

            if (!ValidTarChecksum(header))
                break;
            var size = ReadTarNumber(header.AsSpan(124, 12));
            var type = header[156];
            if (type is (byte)'x' or (byte)'g' or (byte)'L')
            {
                if (size > 65536)
                    break;
            }
            else if (type is 0 or (byte)'0' or (byte)'5')
            {
                if (type == (byte)'5' && size != 0)
                    break;
                budget -= size;
                if (budget < 0)
                    throw new ItchException(ItchFailure.InsufficientSpace);
            }
            else
            {
                break;
            }

            for (var remaining = (size + 511) & ~511L; remaining > 0;)
            {
                var count = (int)Math.Min(remaining, buffer.Length);
                Read(buffer, count);
                remaining -= count;
            }
        }
        throw new ItchException(ItchFailure.InvalidPackage);

        void Read(byte[] data, int length)
        {
            ct.ThrowIfCancellationRequested();
            gzip.ReadExactly(data.AsSpan(0, length));
            Record(data, length);
        }

        void Record(byte[] data, int length)
        {
            total += length;
            if (total > MaxExpandedBytes + 1024L * 1024 * 1024)
                throw new ItchException(ItchFailure.InvalidPackage);
            crc.Append(data.AsSpan(0, length));
        }
    }

    private static bool ValidTarChecksum(ReadOnlySpan<byte> header)
    {
        var sum = 8 * (int)' ';
        for (var index = 0; index < header.Length; index++)
        {
            if (index is < 148 or >= 156)
                sum += header[index];
        }
        return sum == ReadTarNumber(header.Slice(148, 8));
    }

    private static long ReadTarNumber(ReadOnlySpan<byte> field)
    {
        var binary = (field[0] & 0x80) != 0;
        var result = 0L;
        for (var i = 0; i < field.Length; i++)
        {
            var value = field[i];
            if (binary)
                value = i == 0 ? (byte)(value & 0x7f) : value;
            else if (value is 0 or (byte)' ')
                continue;
            else if (value is >= (byte)'0' and <= (byte)'7')
                value -= (byte)'0';
            else
                throw new ItchException(ItchFailure.InvalidPackage);

            result = result * (binary ? 256 : 8) + value;
            if (result > MaxExpandedBytes)
                throw new ItchException(ItchFailure.InvalidPackage);
        }
        return result;
    }

    // Bound the central directory before ZipArchive allocates its entry table. ZIP64 stores the
    // real counts and sizes in a separate end record.
    private static void CheckZipDirectory(Stream source)
    {
        var tail = new byte[(int)Math.Min(source.Length, 65557)];
        source.Position = source.Length - tail.Length;
        source.ReadExactly(tail);
        for (var offset = tail.Length - 22; offset >= 0; offset--)
        {
            var end = tail.AsSpan(offset);
            if (BinaryPrimitives.ReadUInt32LittleEndian(end) != 0x06054b50 ||
                BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != end.Length - 22)
                continue;
            ulong count = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
            ulong size = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
            if (count == ushort.MaxValue || size == uint.MaxValue ||
                BinaryPrimitives.ReadUInt32LittleEndian(end[16..]) == uint.MaxValue)
            {
                var locatorOffset = source.Length - tail.Length + offset - 20;
                if (locatorOffset < 0)
                    break;
                Span<byte> locator = stackalloc byte[20];
                source.Position = locatorOffset;
                source.ReadExactly(locator);
                var end64Offset = BinaryPrimitives.ReadUInt64LittleEndian(locator[8..]);
                if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != 0x07064b50 ||
                    locatorOffset < 56 || end64Offset > (ulong)(locatorOffset - 56))
                    break;
                Span<byte> end64 = stackalloc byte[56];
                source.Position = (long)end64Offset;
                source.ReadExactly(end64);
                if (BinaryPrimitives.ReadUInt32LittleEndian(end64) != 0x06064b50)
                    break;
                count = BinaryPrimitives.ReadUInt64LittleEndian(end64[32..]);
                size = BinaryPrimitives.ReadUInt64LittleEndian(end64[40..]);
            }
            if (count is > 0 and <= MaxEntries && size is > 0 and <= 64 * 1024 * 1024)
            {
                source.Position = 0;
                return;
            }
            break;
        }
        throw new ItchException(ItchFailure.InvalidPackage);
    }
}
