using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchOriginalEntry(string Path, long Size, string? Sha256, UnixFileMode Mode)
{
    internal bool Directory => Sha256 == null;
}

internal static class ItchOriginalFiles
{
    internal const int Version = 1;
    internal const string Name = ".retromind-itch-files.json";
    internal const int MaxEntries = 200_000;
    internal const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const int MaxBytes = 96 * 1024 * 1024;

    internal static string Write(StoreDirectoryDeletionHelper.DirectoryIdentity directory, IEnumerable<ItchOriginalEntry> files)
    {
        var path = Path.Combine(directory.Path, Name);
        ItchPackageTransfer.WriteRecord(directory, path, files.OrderBy(entry => entry.Path, StringComparer.Ordinal).ToArray());
        using var stream = Open(directory);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static Dictionary<string, ItchOriginalEntry> Read(StoreDirectoryDeletionHelper.DirectoryIdentity directory,
        ItchInstallReceipt receipt)
    {
        if (receipt.Version == 0 && receipt.FilesSha256 == null)
            return new(StringComparer.Ordinal);
        if (receipt.Version != Version || !ItchPackageTransfer.IsValidHash(receipt.FilesSha256))
            throw new ItchException(ItchFailure.InvalidPackage);

        using var handle = new LinuxFileSystemHelper.DirectoryHandle(directory.Path, directory.Entry);
        var observed = handle.ObserveFile(Name) ?? throw new ItchException(ItchFailure.InvalidPackage);
        using var stream = Open(handle);
        if (Convert.ToHexString(SHA256.HashData(stream)) != receipt.FilesSha256)
            throw new ItchException(ItchFailure.InvalidPackage);
        stream.Position = 0;
        ItchOriginalEntry[]? entries;
        try { entries = JsonSerializer.Deserialize<ItchOriginalEntry[]>(stream); }
        catch (JsonException) { throw new ItchException(ItchFailure.InvalidPackage); }
        if (handle.ObserveOpenedFile(stream) != observed || handle.ObserveFile(Name) != observed)
            throw new ItchException(ItchFailure.ItchTreeChanged);
        if (entries == null || entries.Length > MaxEntries)
            throw new ItchException(ItchFailure.InvalidPackage);
        var originals = new Dictionary<string, ItchOriginalEntry>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (entry?.Path == null || string.Join('/', ItchPackageExtractor.PathParts(entry.Path)) != entry.Path ||
                entry.Size < 0 || (entry.Mode & ~(UnixFileMode)0x1ff) != 0 ||
                (entry.Directory ? entry.Size != 0 : !ItchPackageTransfer.IsValidHash(entry.Sha256)) ||
                !names.Add(entry.Path))
                throw new ItchException(ItchFailure.InvalidPackage);
            originals.Add(entry.Path, entry);
        }
        return originals;
    }

    private static FileStream Open(StoreDirectoryDeletionHelper.DirectoryIdentity directory)
    {
        using var handle = new LinuxFileSystemHelper.DirectoryHandle(directory.Path, directory.Entry);
        return Open(handle);
    }

    private static FileStream Open(LinuxFileSystemHelper.DirectoryHandle handle)
    {
        var entry = handle.ReadRegularFile(Name) ?? throw new ItchException(ItchFailure.InvalidPackage);
        var stream = handle.OpenRegularFile(Name, FileMode.Open, FileAccess.Read, entry, out _);
        if (stream.Length is > 0 and <= MaxBytes)
            return stream;
        stream.Dispose();
        throw new ItchException(ItchFailure.InvalidPackage);
    }
}
