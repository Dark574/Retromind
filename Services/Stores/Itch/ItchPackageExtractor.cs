using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

internal static class ItchPackageExtractor
{
    private const int MaxEntries = 100_000;
    private const long MaxExpandedBytes = 256L * 1024 * 1024 * 1024;
    internal const string ReceiptName = ".retromind-itch-install.json";

    internal static bool IsSupportedPrefix(byte[] bytes, int count, CancellationToken token = default)
    {
        var prefix = bytes.AsSpan(0, count);
        var format = ItchArchiveReader.FromMagic(prefix);
        try
        {
            Span<byte> header = stackalloc byte[512];
            switch (format)
            {
                case ItchArchiveFormat.Zip:
                    return true;
                case ItchArchiveFormat.SevenZip:
                case ItchArchiveFormat.Rar:
                    return ItchArchiveReader.IsAvailable(format);
                case ItchArchiveFormat.TarGzip:
                    using (var compressed = new MemoryStream(bytes, 0, count, writable: false))
                    using (var gzip = new GZipStream(compressed, CompressionMode.Decompress))
                        return gzip.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length &&
                               IsTarHeader(header);
                case ItchArchiveFormat.TarBzip2:
                case ItchArchiveFormat.TarXz:
                    return ItchArchiveReader.TryReadTarPrefix(format, bytes, count, header, token) && IsTarHeader(header);
                case ItchArchiveFormat.Unknown:
                    return IsTarHeader(prefix);
                default:
                    return false;
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or ItchException)
        {
            return false;
        }
    }

    private static bool IsTarHeader(ReadOnlySpan<byte> data) => data.Length >= 512 && data[0] != 0 &&
        data[156] is 0 or (byte)'0' or (byte)'5' or (byte)'x' or (byte)'g' or (byte)'L' && ValidTarChecksum(data[..512]);

    internal static Dictionary<string, ItchOriginalEntry> Extract(FileStream package,
        StoreDirectoryDeletionHelper.DirectoryIdentity directory, CancellationToken ct) =>
        Process(package, directory, ct).Originals;

    internal static ItchArchiveFormat Validate(FileStream package, CancellationToken ct) =>
        Process(package, null, ct).Format;

    // Enumerate a ZIP using exactly the extraction path and object-type checks.
    // The visitor may inspect an entry's header without expanding its payload.
    internal static Dictionary<string, ItchOriginalEntry> InspectZip(FileStream package, Action<string, long, Stream> visitor, CancellationToken ct) =>
        Process(package, null, ct, visitor).Originals;

    private static (Dictionary<string, ItchOriginalEntry> Originals, ItchArchiveFormat Format) Process(FileStream package,
        StoreDirectoryDeletionHelper.DirectoryIdentity? directory, CancellationToken ct,
        Action<string, long, Stream>? zipVisitor = null)
    {
        var budget = MaxExpandedBytes;
        if (directory is { } destination)
        {
            if (!StoreDiskSpaceHelper.TryGetAvailableBytes(destination.Path, out var free))
                throw new ItchException(ItchFailure.InsufficientSpace);
            budget = free - StoreDiskSpaceHelper.FreeSpaceReserveBytes;
        }
        long totalExpanded = 0;
        using var target = directory is { } output ? new LinuxFileSystemHelper.DirectoryHandle(output.Path, output.Entry) : null;
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var casing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var originals = new Dictionary<string, ItchOriginalEntry>(StringComparer.Ordinal);
        long nameBytes = 0;
        var buffer = new byte[128 * 1024];
        Span<byte> magic = stackalloc byte[8];
        package.Position = 0;
        package.ReadExactly(magic);
        package.Position = 0;
        var format = ItchArchiveReader.FromMagic(magic);
        if (zipVisitor != null && format != ItchArchiveFormat.Zip)
            throw new ItchException(ItchFailure.InvalidPackage);
        if (format is ItchArchiveFormat.TarGzip or ItchArchiveFormat.TarBzip2 or ItchArchiveFormat.TarXz or ItchArchiveFormat.Unknown)
        {
            if (format == ItchArchiveFormat.Unknown)
            {
                CheckTar(package, budget, ct);
                package.Position = 0;
                WriteTar(package);
            }
            else if (format == ItchArchiveFormat.TarGzip)
            {
                if (package.Length < 18)
                    throw new ItchException(ItchFailure.InvalidPackage);
                var trailer = new byte[8];
                package.Position = package.Length - trailer.Length;
                package.ReadExactly(trailer);
                package.Position = 0;
                using (var gzip = new GZipStream(package, CompressionMode.Decompress, leaveOpen: true))
                    CheckTar(gzip, budget, ct, trailer);
                package.Position = 0;
                using var input = new GZipStream(package, CompressionMode.Decompress, leaveOpen: true);
                WriteTar(input);
            }
            else
            {
                using (var verifier = ItchArchiveReader.Open(format, package, ct))
                {
                    CheckTar(verifier.Output, budget, ct);
                    verifier.Complete();
                }
                using var reader = ItchArchiveReader.Open(format, package, ct);
                WriteTar(reader.Output);
                reader.Complete();
            }
        }
        else if (format == ItchArchiveFormat.Zip)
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
        else if (format is ItchArchiveFormat.SevenZip or ItchArchiveFormat.Rar)
        {
            if (format == ItchArchiveFormat.SevenZip)
                CheckSevenZipHeader(package);
            using var reader = ItchArchiveReader.Open(format, package, ct);
            Span<byte> entry = stackalloc byte[16];
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            var name = new byte[8192];
            int length;
            while ((length = reader.Output.ReadAtLeast(entry, entry.Length, throwOnEndOfStream: false)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                if (length != entry.Length)
                    throw new ItchException(ItchFailure.InvalidPackage);
                var nameLength = BinaryPrimitives.ReadInt32LittleEndian(entry);
                var mode = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
                var type = mode & 0xf000;
                if (nameLength is <= 0 or > 8192 || type is not (0x4000 or 0x8000))
                    throw new ItchException(ItchFailure.InvalidPackage);
                reader.Output.ReadExactly(name.AsSpan(0, nameLength));
                string path;
                try { path = utf8.GetString(name, 0, nameLength); }
                catch (DecoderFallbackException) { throw new ItchException(ItchFailure.InvalidPackage); }
                WriteEntry(path, BinaryPrimitives.ReadInt64LittleEndian(entry[8..]),
                    type == 0x4000, (UnixFileMode)(mode & 0x1ff), reader.Output, null, framed: true);
            }
            reader.Complete();
        }
        else
        {
            throw new ItchException(ItchFailure.InvalidPackage);
        }

        if (entries.Count == 0)
            throw new ItchException(ItchFailure.InvalidPackage);
        target?.Flush();
        return (originals, format == ItchArchiveFormat.Unknown ? ItchArchiveFormat.Tar : format);

        void WriteTar(Stream input)
        {
            using var reader = new TarReader(input, leaveOpen: true);
            while (reader.GetNextEntry() is { } entry)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.EntryType is not (TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    throw new ItchException(ItchFailure.InvalidPackage);
                WriteEntry(entry.Name, entry.Length, entry.EntryType == TarEntryType.Directory, entry.Mode, entry.DataStream, null);
            }
            CheckTarPadding(input, buffer, ct);
        }

        void WriteEntry(string name, long length, bool isDirectory, UnixFileMode mode, Stream? stream, uint? crc, bool framed = false)
        {
            if (isDirectory && (name is "." or "./") && length == 0)
                return;
            var parts = PathParts(name.TrimEnd('/'));
            var prefix = "";
            for (var index = 0; index < parts.Length; index++)
            {
                var part = parts[index];
                prefix = prefix.Length == 0 ? part : $"{prefix}/{part}";
                if (casing.TryAdd(prefix, prefix))
                    nameBytes += 2 * prefix.Length;
                if (nameBytes > 32L * 1024 * 1024 || casing[prefix] != prefix)
                    throw new ItchException(ItchFailure.InvalidPackage);
                if (isDirectory || index < parts.Length - 1)
                {
                    if (originals.TryGetValue(prefix, out var existing) && !existing.Directory)
                        throw new ItchException(ItchFailure.InvalidPackage);
                    originals.TryAdd(prefix, new(prefix, 0, null, ItchOriginalFiles.DirectoryMode));
                }
            }
            if (!entries.Add(prefix) || entries.Count > MaxEntries || originals.Count >= ItchOriginalFiles.MaxEntries ||
                length < 0 || isDirectory && length != 0 || !isDirectory && originals.ContainsKey(prefix))
                throw new ItchException(ItchFailure.InvalidPackage);
            if (length > MaxExpandedBytes || target == null && length > budget)
                throw new ItchException(ItchFailure.InvalidPackage);
            if (length > budget)
                throw new ItchException(ItchFailure.InsufficientSpace);
            budget -= length;
            totalExpanded += length;
            if (totalExpanded > MaxExpandedBytes)
                throw new ItchException(ItchFailure.InvalidPackage);

            using var parent = target == null ? null : OpenParents(target, parts, isDirectory ? parts.Length : parts.Length - 1);
            if (isDirectory)
                return;
            if (zipVisitor != null)
            {
                zipVisitor(prefix, length, stream!);
                originals.Add(prefix, new(prefix, length, "", 0));
                return;
            }
            using var file = parent?.OpenRegularFile(parts[^1], FileMode.CreateNew, FileAccess.Write, null, out _);
            using var hash = file == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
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
                hash?.AppendData(buffer.AsSpan(0, read));
                file?.Write(buffer, 0, read);
                remaining -= read;
            }
            if (!framed && stream?.ReadByte() is >= 0 || accumulator != null && accumulator.GetCurrentHash() != crc)
                throw new ItchException(ItchFailure.InvalidPackage);
            if (file != null && (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                File.SetUnixFileMode(file.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            originals.Add(prefix, file != null
                ? new(prefix, length, Convert.ToHexString(hash!.GetHashAndReset()), File.GetUnixFileMode(file.SafeFileHandle))
                : new(prefix, length, "", 0));
            file?.Flush(flushToDisk: true);
            parent?.Flush();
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
            parts[0].Equals(ReceiptName, StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals(ItchOriginalFiles.Name, StringComparison.OrdinalIgnoreCase))
            throw new ItchException(ItchFailure.InvalidPackage);
        return parts;
    }

    // Validate physical TAR headers before TarReader processes PAX/GNU metadata.
    private static void CheckTar(Stream input, long budget, CancellationToken ct, byte[]? gzipTrailer = null)
    {
        var crc = gzipTrailer != null ? new Crc32Accumulator() : null;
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
                CheckTarPadding(input, buffer, ct, Record);
                if (gzipTrailer != null && (crc!.GetCurrentHash() != BinaryPrimitives.ReadUInt32LittleEndian(gzipTrailer) ||
                    unchecked((uint)total) != BinaryPrimitives.ReadUInt32LittleEndian(gzipTrailer.AsSpan(4))))
                    break;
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
            input.ReadExactly(data.AsSpan(0, length));
            Record(data, length);
        }

        void Record(byte[] data, int length)
        {
            total += length;
            if (total > MaxExpandedBytes + 1024L * 1024 * 1024)
                throw new ItchException(ItchFailure.InvalidPackage);
            crc?.Append(data.AsSpan(0, length));
        }
    }

    private static void CheckTarPadding(Stream input, byte[] buffer, CancellationToken ct, Action<byte[], int>? record = null)
    {
        var padding = 0;
        int count;
        while ((count = input.Read(buffer)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            if ((padding += count) > 1024 * 1024 || buffer.AsSpan(0, count).ContainsAnyExcept((byte)0))
                throw new ItchException(ItchFailure.InvalidPackage);
            record?.Invoke(buffer, count);
        }
    }

    private static void CheckSevenZipHeader(FileStream source)
    {
        Span<byte> header = stackalloc byte[32];
        source.ReadExactly(header);
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(header[12..]);
        var length = BinaryPrimitives.ReadUInt64LittleEndian(header[20..]);
        var remaining = (ulong)(source.Length - header.Length);
        if (length == 0 || length > 64 * 1024 * 1024 || offset > remaining || length != remaining - offset)
            throw new ItchException(ItchFailure.InvalidPackage);
        source.Position = 0;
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
