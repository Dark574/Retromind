using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;

namespace Retromind.Services;

public sealed partial class MetadataBackupService
{
    private const int ArchiveSectionVersion = 2;
    internal const int MaximumArchiveIndexBytes = 8 * 1024 * 1024;
    internal const string ArchiveIndexEntryName = "gog-archive/index.json";
    internal const string ArchiveFilePrefix = "gog-archive/files/";
    private static readonly JsonSerializerOptions ArchiveIndexOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    private sealed record ArchiveIndex(int Version, string ArchiveId, DateTimeOffset CapturedUtc,
        int Skipped, ArchiveIndexFile[] Files, GogArchiveBackupVolume? Volume);
    private sealed record ArchiveIndexFile(string Path, string Sha256);

    internal static IEnumerable<MetadataBackupInfo> ForArchive(IEnumerable<MetadataBackupInfo> backups, string archiveId) =>
        backups.Where(backup => backup.IsValid && backup.Archive.ArchiveId == archiveId && backup.Archive.CapturedUtc != null &&
            backup.Archive.Status is MetadataArchiveBackupStatus.Complete or MetadataArchiveBackupStatus.Partial)
            .OrderByDescending(backup => backup.Archive.CapturedUtc).ThenByDescending(backup => backup.CreatedUtc);

    private async Task<GogArchiveBackupCapture> CaptureArchiveAsync(string settings, CancellationToken ct)
    {
        DownloadSettings selection;
        try
        {
            using var json = JsonDocument.Parse(settings);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty(nameof(AppSettings.Downloads), out var value))
                return new(MetadataArchiveBackupStatus.NotConfigured);
            if (value.ValueKind == JsonValueKind.Null)
                return new(MetadataArchiveBackupStatus.NotConfigured);
            selection = ResolveArchiveSelection(value.Deserialize<DownloadSettings>() ?? new DownloadSettings());
        }
        catch (Exception ex) when (ex is JsonException or IOException or ArgumentException)
        {
            return new(MetadataArchiveBackupStatus.Failed);
        }
        if (selection.EffectiveGogArchiveDirectory is { Length: > 0 } root && StoreMutationSafety.Contains(root, BackupDirectory))
            throw new IOException("The metadata backup directory must be outside the configured GOG archive.");
        return await _archiveStore.CaptureBackupAsync(selection, _utcNow, ct).ConfigureAwait(false);
    }

    private DownloadSettings ResolveArchiveSelection(DownloadSettings selection)
    {
        if (selection.GameArchiveRoot is { } common)
            return selection with { GameArchiveRoot = GameArchiveConfiguration.Resolve(common, _dataRoot) };
        if (selection.GogArchiveDirectory is { Length: > 0 } path && !string.IsNullOrWhiteSpace(path))
            return selection with { GogArchiveDirectory = Path.GetFullPath(path, _dataRoot) };
        if (selection.GogArchiveIdentity != null)
            return selection with { GogArchiveDirectory = Path.Combine(_dataRoot, Path.GetFileName(GogInstallerArchive.DefaultRoot)) };
        return selection;
    }

    private static byte[]? WriteArchiveIndex(GogArchiveBackupData? data)
    {
        if (data == null)
            return null;
        var index = new ArchiveIndex(ArchiveSectionVersion, data.Manifest.ArchiveId, data.Info.CapturedUtc!.Value,
            data.Info.Skipped, data.Files.Select(file => new ArchiveIndexFile(file.Path, ComputeSha256(file.Bytes))).ToArray(),
            data.Volume);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(index, ArchiveIndexOptions);
        EnsureEntrySize(ArchiveIndexEntryName, bytes.LongLength, MaximumArchiveIndexBytes);
        return bytes;
    }

    private static async Task<GogArchiveBackupData?> ReadArchiveSectionAsync(ZipArchive zip,
        MetadataBackupManifest manifest, CancellationToken ct)
    {
        if (manifest.FormatVersion == 1)
            return null;
        if (!Enum.IsDefined(manifest.ArchiveStatus) || manifest.ArchiveStatus == MetadataArchiveBackupStatus.Legacy ||
            zip.Entries.Count > GogArchiveManifestStore.BackupFileLimit + 5)
            throw new InvalidDataException("Invalid archive backup status or entry count.");
        if (manifest.ArchiveIndexSha256 == null)
        {
            if (manifest.ArchiveStatus == MetadataArchiveBackupStatus.Complete || zip.Entries.Count != 3)
                throw new InvalidDataException("The archive metadata backup index is missing.");
            return null;
        }
        if (manifest.ArchiveStatus is not (MetadataArchiveBackupStatus.Complete or MetadataArchiveBackupStatus.Partial))
            throw new InvalidDataException("Unexpected archive metadata backup index.");
        var indexBytes = await ReadRequiredEntryAsync(zip, ArchiveIndexEntryName, MaximumArchiveIndexBytes, ct).ConfigureAwait(false);
        VerifyHash(indexBytes, manifest.ArchiveIndexSha256, ArchiveIndexEntryName);
        var index = JsonSerializer.Deserialize<ArchiveIndex>(indexBytes, ArchiveIndexOptions);
        if (index is not { Version: 1 or ArchiveSectionVersion, Files.Length: > 0 } ||
            (index.Version == ArchiveSectionVersion) != (index.Volume != null) ||
            index.Files.Length > GogArchiveManifestStore.BackupFileLimit + (index.Volume != null ? 1 : 0) ||
            index.Files.Length + 4 != zip.Entries.Count)
            throw new InvalidDataException("Invalid or unsupported archive metadata backup index.");

        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
            if (!entries.TryAdd(entry.FullName, entry))
                throw new InvalidDataException("Duplicate archive backup entry.");
        var files = new List<GogArchiveBackupFile>(index.Files.Length);
        long total = 0;
        foreach (var indexed in index.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (indexed?.Path == null || indexed.Sha256 is not { Length: 64 } ||
                !entries.Remove(ArchiveFilePrefix + indexed.Path, out var item))
                throw new InvalidDataException("An archived metadata entry is missing or duplicated.");
            var maximum = GogArchiveManifestStore.BackupEntrySizeLimit(indexed.Path);
            total += Math.Min(item.Length, GogArchiveManifestStore.BackupBytesLimit + 1L);
            if (total > GogArchiveManifestStore.BackupBytesLimit)
                throw new InvalidDataException("The archived metadata exceeds its size limit.");
            await using var input = item.Open();
            var bytes = await ReadBoundedEntryStreamAsync(input, item.Length, maximum, indexed.Path, ct).ConfigureAwait(false);
            VerifyHash(bytes, indexed.Sha256, indexed.Path);
            files.Add(new(indexed.Path, bytes));
        }
        if (!entries.Keys.ToHashSet(StringComparer.Ordinal).SetEquals([LibraryEntryName, SettingsEntryName, ManifestEntryName, ArchiveIndexEntryName]))
            throw new InvalidDataException("Unexpected archive metadata backup entries.");
        return GogArchiveManifestStore.ValidateBackupFiles(index.ArchiveId, index.CapturedUtc, manifest.ArchiveStatus,
            index.Skipped, files, index.Volume, ct);
    }

    private async Task<ValidatedBackup> ReadManagedBackupAsync(string path, bool materializeContent, bool materializeArchive,
        CancellationToken ct)
    {
        var safePath = ResolveManagedBackupPath(path);
        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(BackupDirectory);
            using var anchored = new LinuxFileSystemHelper.DirectoryHandle(directory.Path, directory.Entry);
            var name = Path.GetFileName(safePath);
            if (anchored.ReadRegularFile(name) is not { } entry)
                throw new FileNotFoundException("The selected backup is missing.", safePath);
            var result = await ReadBackupCoreAsync(anchored, name, entry, materializeContent, ct, materializeArchive).ConfigureAwait(false);
            directory.Verify();
            return result;
        }
        finally { _ioGate.Release(); }
    }

    internal async Task<PreparedArchiveRestore?> PreviewArchiveRestoreAsync(string backupPath, DownloadSettings selection,
        CancellationToken ct = default)
    {
        var backup = await ReadManagedBackupAsync(backupPath, materializeContent: false, materializeArchive: true, ct).ConfigureAwait(false);
        if (backup.ArchiveData == null || backup.Manifest.ArchiveIndexSha256 == null)
            return null;
        var plan = await _archiveStore.PreviewBackupRestoreAsync(ResolveArchiveSelection(selection), backup.ArchiveData, ct).ConfigureAwait(false);
        return new(backupPath, backup.Manifest.ArchiveIndexSha256, plan);
    }

    internal async Task<GogArchiveRestoreResult> RestoreArchiveMetadataAsync(PreparedArchiveRestore reviewed, DownloadSettings selection,
        IReadOnlyCollection<string> selected, CancellationToken ct = default)
    {
        try
        {
            var backup = await ReadManagedBackupAsync(reviewed.BackupPath, materializeContent: false, materializeArchive: true, ct)
                .ConfigureAwait(false);
            if (backup.ArchiveData == null || !string.Equals(backup.Manifest.ArchiveIndexSha256, reviewed.IndexSha256, StringComparison.Ordinal))
                return new(GogArchiveRestoreStatus.Stale, []);
            selection = ResolveArchiveSelection(selection);
            // A failed settings save must not revive the previously persisted consent after restart.
            if (selected.Contains(GogArchiveManifestStore.RestoreVolumeMarkerKey) &&
                GogArchiveManifestStore.MarkerRestoreKeepsInstallers(selection) &&
                !await MarkerRestoreRetentionIsSavedAsync(selection, ct).ConfigureAwait(false))
                return new(GogArchiveRestoreStatus.RetentionNotSaved, []);
            return await _archiveStore.RestoreBackupAsync(selection, reviewed.Plan with
                { Backup = backup.ArchiveData }, selected, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(GogArchiveRestoreStatus.Cancelled, []);
        }
    }

    private async Task<bool> MarkerRestoreRetentionIsSavedAsync(DownloadSettings selection, CancellationToken ct)
    {
        try
        {
            await using var stream = MetadataFileStorage.OpenRead(Path.Combine(_dataRoot, SettingsService.FileName));
            if (stream.Length > MaximumJsonEntryBytes)
                return false;
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty(nameof(AppSettings.Downloads), out var value) ||
                value.Deserialize<DownloadSettings>() is not { } persisted)
                return false;
            return persisted.GogArchiveIdentity == selection.GogArchiveIdentity &&
                FileSystemPathIdentity.Equals(ResolveArchiveSelection(persisted).EffectiveGogArchiveDirectory, selection.EffectiveGogArchiveDirectory) &&
                GogArchiveManifestStore.MarkerRestoreKeepsInstallers(persisted);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return false;
        }
    }
}
