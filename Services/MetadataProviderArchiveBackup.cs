using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Retromind.Helpers;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services;

// A provider's manifest already contains its complete canonical registrations.
// A single hashed ZIP entry therefore acts as both index and payload for these providers.
internal sealed record ArchiveBackupMedium(ulong Inode, uint DeviceMajor, uint DeviceMinor,
    string? FileSystem = null, ulong? MountId = null, Guid? BootId = null)
{
    internal static ArchiveBackupMedium Capture(DirectoryHandle directory)
    {
        var identity = directory.Identity;
        var filesystem = directory.ReadExtFileSystemBinding();
        Guid? boot = null;
        var mount = filesystem == null ? directory.ReadUniqueMountId() : null;
        if (mount != null)
        {
            try
            {
                if (Guid.TryParse(File.ReadAllText("/proc/sys/kernel/random/boot_id"), out var id)) boot = id;
            }
            catch (IOException) { }
        }
        return new(identity.Inode, identity.DeviceMajor, identity.DeviceMinor, filesystem, mount, boot);
    }

    internal bool IsValid => Inode != 0 && (FileSystem == null || FileSystem.Length == 33 && FileSystem[16] == ':' &&
        FileSystem[..16].All(Uri.IsHexDigit) && FileSystem[17..] == Inode.ToString("X16")) &&
        (BootId == null || BootId != Guid.Empty && MountId is > 0);

    internal bool Matches(DirectoryHandle directory)
    {
        var current = Capture(directory);
        return Inode == current.Inode && (FileSystem != null ? FileSystem == current.FileSystem :
            MountId is > 0 && BootId != null && current == this);
    }
}

internal sealed record ProviderArchiveSnapshot<T>(int Version, Guid Archive, DateTimeOffset CapturedUtc,
    ArchiveBackupMedium Medium, T Manifest, Guid[]? MissingReceipts = null) where T : class
{
    internal bool IsValid => Version == 1 && Archive != Guid.Empty && CapturedUtc != default &&
        Medium?.IsValid == true && Manifest != null;
}

internal sealed record ProviderArchiveCapture(MetadataArchiveBackupInfo Info, byte[]? Payload = null)
{
    internal ProviderArchiveSnapshot<Stores.Itch.ItchArchiveManifest>? Itch { get; init; }
    internal ProviderArchiveSnapshot<LocalArchive.LocalArchiveManifest>? Local { get; init; }
    internal ProviderArchiveCapture(MetadataArchiveBackupStatus status) : this(new MetadataArchiveBackupInfo(status)) { }
}



internal enum ProviderRestoreState { Identical, Recoverable, MissingFile, Conflict, Protected, AssignmentConflict }
internal sealed record ProviderRestoreEntry(Guid Id, string Path, ProviderRestoreState State);
internal sealed record ProviderArchiveReview(MetadataArchiveBackupStatus Target, FileStamp? ManifestStamp,
    IReadOnlyList<ProviderRestoreEntry> Entries, FileStamp? MarkerStamp = null, bool RebuildManifest = false)
{
    internal bool CanApply => Target == MetadataArchiveBackupStatus.Complete && (RebuildManifest || Entries.Any(entry => entry.State == ProviderRestoreState.Recoverable));
}

internal sealed record PreparedProviderRestore(string BackupPath, string Sha256, ProviderArchiveReview Review);

internal static class ProviderArchiveBackup
{
    internal static byte[] Serialize<T>(ProviderArchiveSnapshot<T> snapshot, JsonSerializerOptions? options, long limit, long manifestLimit) where T : class
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, options);
        if (bytes.LongLength > limit) throw new InvalidDataException("The archive metadata backup exceeds its size limit.");
        ValidateManifestSize(bytes, options, manifestLimit);
        return bytes;
    }

    internal static ProviderArchiveSnapshot<T> Deserialize<T>(byte[] bytes, JsonSerializerOptions? options, long manifestLimit) where T : class
    {
        ValidateManifestSize(bytes, options, manifestLimit);
        var strict = options == null ? new JsonSerializerOptions() : new JsonSerializerOptions(options);
        strict.AllowDuplicateProperties = false;
        var snapshot = JsonSerializer.Deserialize<ProviderArchiveSnapshot<T>>(bytes, strict);
        if (snapshot?.IsValid != true) throw new InvalidDataException("Invalid or unsupported archive metadata backup section.");
        return snapshot;
    }

    private static void ValidateManifestSize(byte[] bytes, JsonSerializerOptions? options, long limit)
    {
        var name = options?.PropertyNamingPolicy?.ConvertName("Manifest") ?? "Manifest";
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("Invalid archive metadata envelope.");
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var manifest = reader.ValueTextEquals(name);
            reader.Read();
            var start = reader.TokenStartIndex;
            reader.Skip();
            if (manifest && reader.BytesConsumed - start > limit) throw new InvalidDataException("The archived manifest exceeds its size limit.");
        }
    }

    internal static bool IsSameReview(ProviderArchiveReview reviewed, ProviderArchiveReview current) =>
        reviewed.Target == current.Target && reviewed.ManifestStamp == current.ManifestStamp &&
        reviewed.MarkerStamp == current.MarkerStamp && reviewed.RebuildManifest == current.RebuildManifest &&
        reviewed.Entries.SequenceEqual(current.Entries);

    // Only emergency recovery of a missing or damaged manifest enumerates the real tree. An
    // unaccounted file could belong to a newer registration, so refuse that replacement.
    internal static bool ContainsOnlyKnownFiles(DirectoryHandle root, HashSet<string> known, int limit, CancellationToken ct)
    {
        var visited = 0;
        return Visit(root, "", 0);

        bool Visit(DirectoryHandle directory, string relative, int depth)
        {
            if (depth > 256) return false;
            foreach (var name in directory.EnumerateNames())
            {
                ct.ThrowIfCancellationRequested();
                if (++visited > limit) return false;
                var path = relative.Length == 0 ? name : relative + "/" + name;
                var entry = directory.ReadEntry(name, out _);
                if (entry == null || entry.Value.MountId != root.Identity.MountId) return false;
                if (entry.Value.IsDirectory)
                {
                    using var child = directory.OpenChildDirectory(name, entry.Value);
                    if (!Visit(child, path, depth + 1)) return false;
                }
                else if (entry.Value.IsRegularFile)
                {
                    if (!known.Contains(path) && !(name.StartsWith(".metadata-restore-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) &&
                        known.Contains((relative.Length == 0 ? "" : relative + "/") + name[".metadata-restore-".Length..^4])) &&
                        !IsQuarantineName(name)) return false;
                    if (directory.ObserveFile(name) == null) return false;
                }
                else return false;
            }
            return true;
        }
    }

    private static bool IsQuarantineName(string name)
    {
        const string prefix = ".metadata-restore-quarantine-";
        if (name.StartsWith(".metadata-restore-" + prefix, StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal))
            name = name[".metadata-restore-".Length..^4];
        return name.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(name[prefix.Length..], "N", out _);
    }

    internal static void ClearStagedMetadata(DirectoryHandle directory, string name)
    {
        if (directory.ObserveFile(name) is not { } stamp) return;
        if (directory.RemoveVerifiedFile(name, stamp) != VerifiedFileRemoval.Removed)
            throw new IOException("An earlier staged metadata file could not safely be removed.");
        directory.Flush();
    }

    internal static bool IsRepairableManifest(DirectoryHandle directory, string name, FileStamp? stamp, long maximum,
        string versionName, Func<int, bool> supports)
    {
        if (stamp == null) return directory.ReadEntry(name, out _) == null;
        if (stamp.Value.Size > maximum) return false;
        try
        {
            using var stream = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, stamp.Value.Identity, out _);
            using var json = JsonDocument.Parse(stream);
            // A well-formed document claiming an unknown version must stay protected.
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(versionName, out var version) &&
                version.TryGetInt32(out var number) && supports(number);
        }
        catch (JsonException) { return directory.ObserveFile(name) == stamp; }
    }

    internal static void PublishManifest(DirectoryHandle directory, string name, FileStamp? expected, byte[] bytes,
        Action verify, bool quarantine = false)
    {
        if (quarantine && expected is { } damaged)
        {
            using var input = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, damaged.Identity, out _);
            var copy = new byte[checked((int)damaged.Size)];
            input.ReadExactly(copy);
            if (directory.ObserveOpenedFile(input) != damaged || directory.ObserveFile(name) != damaged)
                throw new IOException("The damaged manifest changed.");
            PublishManifest(directory, ".metadata-restore-quarantine-" + Guid.NewGuid().ToString("N"), null, copy, verify);
        }
        var temporary = ".metadata-restore-" + name + ".tmp";
        ClearStagedMetadata(directory, temporary);
        EntryIdentity? identity = null;
        try
        {
            using (var stream = directory.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var created))
            {
                identity = created;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            verify();
            if (directory.ObserveFile(name) != expected) throw new IOException("The archive manifest changed during restoration.");
            if (expected is { } previous) directory.Replace(temporary, identity.Value, name, previous.Identity);
            else directory.PublishNew(temporary, identity.Value, name);
            identity = null;
            directory.Flush();
        }
        finally
        {
            if (identity is { } created) directory.RemoveTemporary(temporary, created);
        }
    }
}
