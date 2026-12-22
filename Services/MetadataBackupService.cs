using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;

namespace Retromind.Services;

public enum MetadataBackupReason
{
    Unknown,
    Manual,
    BeforeBulkEdit,
    BeforeBulkScrape,
    OnStartup,
    BeforeRestore
}

public sealed record MetadataBackupInfo(
    string FilePath,
    string FileName,
    DateTimeOffset CreatedUtc,
    MetadataBackupReason Reason,
    string RetromindVersion,
    long ArchiveSizeBytes,
    bool IsValid,
    string? ValidationError = null)
{
    public MetadataArchiveBackupInfo Archive { get; init; } = new(MetadataArchiveBackupStatus.Legacy);
    public MetadataArchiveBackupInfo ItchArchive { get; init; } = new(MetadataArchiveBackupStatus.Legacy);
    public MetadataArchiveBackupInfo LocalArchive { get; init; } = new(MetadataArchiveBackupStatus.Legacy);
    public bool IsComplete => IsValid && new[] { Archive, ItchArchive, LocalArchive }.All(area =>
        area.Status is MetadataArchiveBackupStatus.Complete or MetadataArchiveBackupStatus.NotConfigured);
}

public sealed record MetadataBackupContent(string LibraryJson, string SettingsJson);

/// <summary>
/// Creates and validates small, versioned backups of Retromind's library and settings JSON.
/// Media, games, themes and portable HOME data are intentionally outside this backup scope.
/// </summary>
public sealed partial class MetadataBackupService
{
    private const int BackupFormatVersion = 3;
    private const int AutomaticBackupRetention = 10;
    internal const long MaximumJsonEntryBytes = 512L * 1024 * 1024;
    private const long MaximumManifestBytes = 64L * 1024;
    private const string ArchivePrefix = "RetromindMetadata-";
    private const string LibraryEntryName = "retromind_tree.json";
    private const string SettingsEntryName = "app_settings.json";
    private const string ManifestEntryName = "backup-manifest.json";
    private const string BackupLeaseName = ".retromind-metadata-backup.lock";

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _dataRoot;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly GogArchiveManifestStore _archiveStore;
    private readonly Action<MetadataBackupCheckpoint, string>? _checkpoint;

    public MetadataBackupService()
        : this(AppPaths.DataRoot)
    {
    }

    internal MetadataBackupService(string dataRoot, Func<DateTimeOffset>? utcNow = null,
        GogArchiveManifestStore? archiveStore = null, Action<MetadataBackupCheckpoint, string>? checkpoint = null)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
            throw new ArgumentException("A data root is required.", nameof(dataRoot));

        _dataRoot = Path.GetFullPath(dataRoot);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _archiveStore = archiveStore ?? new GogArchiveManifestStore();
        _checkpoint = checkpoint;
    }

    public string BackupDirectory => Path.Combine(_dataRoot, "Backups");
    internal bool HasInterruptedRestore => new MetadataRestoreTransaction(_dataRoot).HasInterruptedAreas;

    public async Task<MetadataBackupInfo> CreateBackupAsync(
        MetadataBackupContent content,
        MetadataBackupReason reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (reason is not (MetadataBackupReason.Manual or
            MetadataBackupReason.BeforeBulkEdit or
            MetadataBackupReason.BeforeBulkScrape or
            MetadataBackupReason.OnStartup or
            MetadataBackupReason.BeforeRestore))
        {
            throw new ArgumentOutOfRangeException(nameof(reason));
        }

        ValidateJson(content.LibraryJson, LibraryEntryName);
        ValidateJson(content.SettingsJson, SettingsEntryName);
        // The archive lease is released before acquiring the backup IO gate or opening the ZIP destination.
        var (archiveCapture, itch, local) = await CaptureAllArchivesAsync(content.SettingsJson, cancellationToken).ConfigureAwait(false);
        content = content with { SettingsJson = SanitizeBackupSettings(content.SettingsJson) };

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporaryName = null;
        LinuxFileSystemHelper.EntryIdentity? temporaryEntry = null;
        LinuxFileSystemHelper.DirectoryHandle? destination = null;
        try
        {
            var directory = StoreDirectoryDeletionHelper.PrepareDirectory(BackupDirectory);
            destination = new(directory.Path, directory.Entry);

            var createdUtc = _utcNow().ToUniversalTime();
            var finalPath = BuildUniqueArchivePath(createdUtc);
            var finalName = Path.GetFileName(finalPath);
            temporaryName = $".{finalName}.{Guid.NewGuid():N}.tmp";

            directory.Verify();
            await using (var stream = destination.OpenRegularFile(temporaryName, FileMode.CreateNew, FileAccess.Write, null,
                             out var opened))
            {
                temporaryEntry = opened;
                await WriteBackupContentArchiveAsync(stream, content, reason, createdUtc, archiveCapture, itch, local, cancellationToken).ConfigureAwait(false);
                _checkpoint?.Invoke(MetadataBackupCheckpoint.BeforeFileSync, finalPath);
                if (archiveCapture.Data != null || itch.Payload != null || local.Payload != null)
                {
                    stream.Flush();
                    LinuxFileSystemHelper.Synchronize(stream.SafeFileHandle, "the metadata backup");
                }
                else
                    stream.Flush(flushToDisk: true);
            }

            // Never publish a partially written or unreadable archive.
            var validated = await ReadBackupCoreAsync(
                    destination, temporaryName, temporaryEntry.Value,
                    materializeContent: false,
                    cancellationToken)
                .ConfigureAwait(false);
            using var publication = await TakeBackupLeaseAsync(directory, destination, cancellationToken).ConfigureAwait(false);
            _checkpoint?.Invoke(MetadataBackupCheckpoint.BeforePublish, finalPath);
            cancellationToken.ThrowIfCancellationRequested();
            VerifyBackupLease(directory, destination, publication);
            // Another instance may have published the same timestamp while this ZIP was being written.
            if (destination.ReadEntry(finalName, out _) != null)
            {
                finalPath = BuildUniqueArchivePath(createdUtc);
                finalName = Path.GetFileName(finalPath);
            }
            destination.PublishNew(temporaryName, temporaryEntry.Value, finalName);
            temporaryName = null;
            _checkpoint?.Invoke(MetadataBackupCheckpoint.BeforeDirectorySync, finalPath);
            destination.Flush();
            VerifyBackupLease(directory, destination, publication);

            var createdBackup = CreateBackupInfo(finalPath, validated);
            await PruneAutomaticBackupsCoreAsync(directory, destination, publication, createdBackup, cancellationToken).ConfigureAwait(false);
            // Recheck file metadata after retention without unpacking the archive again.
            return CreateBackupInfo(finalPath, validated);
        }
        finally
        {
            if (temporaryName != null && temporaryEntry != null && destination != null)
            {
                try { destination.RemoveTemporary(temporaryName, temporaryEntry.Value); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            destination?.Dispose();
            _ioGate.Release();
        }
    }

    public async Task<IReadOnlyList<MetadataBackupInfo>> GetBackupsAsync(
        CancellationToken cancellationToken = default)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(BackupDirectory))
                return Array.Empty<MetadataBackupInfo>();

            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(BackupDirectory);
            using var anchored = new LinuxFileSystemHelper.DirectoryHandle(directory.Path, directory.Entry);
            var backups = new List<MetadataBackupInfo>();
            foreach (var path in Directory.EnumerateFiles(
                         BackupDirectory,
                         ArchivePrefix + "*.zip",
                         SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (anchored.ReadRegularFile(Path.GetFileName(path)) is not { } entry)
                        continue;
                    backups.Add(await ReadBackupInfoCoreAsync(anchored, path, entry, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var file = new FileInfo(path);
                    backups.Add(new MetadataBackupInfo(
                        path,
                        file.Name,
                        file.LastWriteTimeUtc,
                        MetadataBackupReason.Unknown,
                        string.Empty,
                        file.Exists ? file.Length : 0,
                        IsValid: false,
                        ex.Message));
                }
            }

            return backups
                .OrderByDescending(backup => backup.CreatedUtc)
                .ThenByDescending(backup => backup.FileName, StringComparer.Ordinal)
                .ToArray();
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<MetadataBackupContent> ReadBackupAsync(
        string backupPath,
        CancellationToken cancellationToken = default)
    {
        var validated = await ReadManagedBackupAsync(backupPath, materializeContent: true, materializeArchive: false, cancellationToken)
            .ConfigureAwait(false);
        return validated.Content ?? throw new InvalidDataException("The metadata backup content was not loaded.");
    }

    public async Task DeleteBackupAsync(
        string backupPath,
        CancellationToken cancellationToken = default)
    {
        var safePath = ResolveManagedBackupPath(backupPath);
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(BackupDirectory))
                throw new IOException($"The backup directory contains a symbolic link: '{BackupDirectory}'.");
            if (!Directory.Exists(BackupDirectory))
                return;
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(BackupDirectory);
            using var anchored = new LinuxFileSystemHelper.DirectoryHandle(directory.Path, directory.Entry);
            var name = Path.GetFileName(safePath);
            if (anchored.ReadRegularFile(name) == null)
                return;
            using var lease = await TakeBackupLeaseAsync(directory, anchored, cancellationToken).ConfigureAwait(false);
            if (anchored.ReadRegularFile(name) is { } entry)
            {
                VerifyBackupLease(directory, anchored, lease);
                anchored.RemoveTemporary(name, entry);
                anchored.Flush();
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private async Task PruneAutomaticBackupsCoreAsync(
        StoreDirectoryDeletionHelper.DirectoryIdentity directory,
        LinuxFileSystemHelper.DirectoryHandle anchored, FileStream lease,
        MetadataBackupInfo createdBackup,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(BackupDirectory))
            return;

        VerifyBackupLease(directory, anchored, lease);
        var automaticBackups = new List<(MetadataBackupInfo Backup, LinuxFileSystemHelper.EntryIdentity Entry)>();
        var usableArchives = new List<(MetadataBackupInfo Backup, int Area, MetadataArchiveBackupInfo Info)>();
        foreach (var path in Directory.EnumerateFiles(
                     BackupDirectory,
                     ArchivePrefix + "*.zip",
                     SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (anchored.ReadRegularFile(Path.GetFileName(path)) is not { } entry)
                    continue;
                // Reuse only the archive validated and published by this creation operation.
                // Existing archives must be checked again in case their contents changed.
                var backup = string.Equals(path, createdBackup.FilePath, StringComparison.Ordinal)
                    ? createdBackup
                    : await ReadBackupInfoCoreAsync(anchored, path, entry, cancellationToken).ConfigureAwait(false);
                foreach (var (area, info) in new[] { (0, backup.Archive), (1, backup.ItchArchive), (2, backup.LocalArchive) })
                    if (info.CapturedUtc != null && info.Status is (MetadataArchiveBackupStatus.Complete or MetadataArchiveBackupStatus.Partial))
                        usableArchives.Add((backup, area, info));
                if (backup.Reason is MetadataBackupReason.BeforeBulkEdit or
                    MetadataBackupReason.BeforeBulkScrape or
                    MetadataBackupReason.OnStartup)
                    automaticBackups.Add((backup, entry));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Invalid archives stay visible in the manager and are never deleted automatically.
            }
        }

        var retainedArchives = usableArchives.GroupBy(row => (row.Area, row.Info.ArchiveId))
            .Select(group => group.OrderByDescending(row => row.Info.Status == MetadataArchiveBackupStatus.Complete)
                .ThenByDescending(row => row.Info.CapturedUtc)
                .ThenByDescending(row => row.Backup.FileName, StringComparer.Ordinal).First().Backup.FilePath)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (obsolete, entry) in automaticBackups
                     .OrderByDescending(backup => backup.Backup.CreatedUtc)
                     .ThenByDescending(backup => backup.Backup.FileName, StringComparer.Ordinal)
                     .Skip(AutomaticBackupRetention))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!retainedArchives.Contains(obsolete.FilePath))
            {
                VerifyBackupLease(directory, anchored, lease);
                try { anchored.RemoveTemporary(obsolete.FileName, entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static async Task<MetadataBackupInfo> ReadBackupInfoCoreAsync(
        LinuxFileSystemHelper.DirectoryHandle directory, string path, LinuxFileSystemHelper.EntryIdentity entry,
        CancellationToken cancellationToken)
    {
        var validated = await ReadBackupCoreAsync(
                directory, Path.GetFileName(path), entry,
                materializeContent: false,
                cancellationToken)
            .ConfigureAwait(false);
        return CreateBackupInfo(path, validated);
    }

    private static MetadataBackupInfo CreateBackupInfo(string path, ValidatedBackup validated)
    {
        var file = new FileInfo(path);
        var manifest = validated.Manifest;
        return new MetadataBackupInfo(
            file.FullName,
            file.Name,
            manifest.CreatedUtc,
            manifest.Reason,
            manifest.RetromindVersion,
            file.Length,
            IsValid: true) { Archive = validated.ArchiveInfo, ItchArchive = validated.Itch.Info, LocalArchive = validated.Local.Info };
    }

    private static Task<ValidatedBackup> ReadBackupCoreAsync(
        LinuxFileSystemHelper.DirectoryHandle directory, string name, LinuxFileSystemHelper.EntryIdentity entry,
        bool materializeContent,
        CancellationToken cancellationToken, bool materializeArchive = false)
        // ZIP processing, hashing and JSON parsing must also stay off the UI thread
        // when the asynchronous reads complete synchronously from filesystem caches.
        => Task.Run(
            () => ReadBackupArchiveAsync(directory, name, entry, materializeContent, materializeArchive, cancellationToken),
            cancellationToken);

    private static async Task<ValidatedBackup> ReadBackupArchiveAsync(
        LinuxFileSystemHelper.DirectoryHandle directory, string name, LinuxFileSystemHelper.EntryIdentity entry,
        bool materializeContent, bool materializeArchive,
        CancellationToken cancellationToken)
    {
        var stamp = directory.ObserveFile(name);
        await using var stream = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, entry, out _);
        if (directory.ObserveOpenedFile(stream) != stamp)
            throw new IOException("The selected backup changed before it was read.");
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

        var manifest = await ReadAndValidateManifestAsync(archive, cancellationToken).ConfigureAwait(false);

        var libraryJson = await ReadAndValidateJsonEntryAsync(
                archive,
                LibraryEntryName,
                manifest.LibrarySha256,
                MaximumJsonEntryBytes,
                materializeContent,
                cancellationToken)
            .ConfigureAwait(false);
        var settingsJson = await ReadAndValidateJsonEntryAsync(
                archive,
                SettingsEntryName,
                manifest.SettingsSha256,
                MaximumJsonEntryBytes,
                materializeContent,
                cancellationToken)
            .ConfigureAwait(false);

        var content = materializeContent
            ? new MetadataBackupContent(libraryJson!, settingsJson!)
            : null;
        var archiveData = await ReadArchiveSectionAsync(archive, manifest, cancellationToken).ConfigureAwait(false);
        var itch = await ReadProviderSectionAsync(archive, manifest, ItchSectionName, manifest.ItchStatus,
            manifest.ItchSha256, materializeArchive, cancellationToken).ConfigureAwait(false);
        var local = await ReadProviderSectionAsync(archive, manifest, LocalSectionName, manifest.LocalStatus,
            manifest.LocalSha256, materializeArchive, cancellationToken).ConfigureAwait(false);
        if (directory.ObserveFile(name) != stamp || directory.ObserveOpenedFile(stream) != stamp)
            throw new IOException("The selected backup changed while it was read.");
        return new ValidatedBackup(manifest, content, archiveData?.Info ?? new(manifest.FormatVersion == 1
                ? MetadataArchiveBackupStatus.Legacy : manifest.ArchiveStatus),
            materializeArchive ? archiveData : null, itch, local);
    }

    private static async Task<MetadataBackupManifest> ReadAndValidateManifestAsync(
        ZipArchive archive,
        CancellationToken cancellationToken)
    {
        var manifestBytes = await ReadRequiredEntryAsync(
                archive,
                ManifestEntryName,
                MaximumManifestBytes,
                cancellationToken)
            .ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize<MetadataBackupManifest>(manifestBytes, ManifestJsonOptions)
                       ?? throw new InvalidDataException("The backup manifest is empty.");

        if (manifest.FormatVersion is not (1 or 2 or BackupFormatVersion))
        {
            throw new InvalidDataException(
                $"Unsupported metadata backup format {manifest.FormatVersion.ToString(CultureInfo.InvariantCulture)}.");
        }

        if (manifest.CreatedUtc == default ||
            manifest.Reason is not (MetadataBackupReason.Manual or
                MetadataBackupReason.BeforeBulkEdit or
                MetadataBackupReason.BeforeBulkScrape or
                MetadataBackupReason.OnStartup or
                MetadataBackupReason.BeforeRestore) ||
            string.IsNullOrWhiteSpace(manifest.LibrarySha256) ||
            string.IsNullOrWhiteSpace(manifest.SettingsSha256))
        {
            throw new InvalidDataException("The backup manifest is incomplete.");
        }

        ValidateArchiveEntryNames(archive, manifest);
        GetValidatedEntry(archive, LibraryEntryName, MaximumJsonEntryBytes);
        GetValidatedEntry(archive, SettingsEntryName, MaximumJsonEntryBytes);
        return manifest;
    }

    private static ZipArchiveEntry GetValidatedEntry(ZipArchive archive, string entryName, long maximumBytes)
    {
        var matchingEntries = archive.Entries
            .Where(entry => string.Equals(entry.FullName, entryName, StringComparison.Ordinal))
            .ToArray();
        if (matchingEntries.Length != 1)
            throw new InvalidDataException($"The backup must contain exactly one '{entryName}' entry.");

        var entry = matchingEntries[0];
        if (entry.Length < 0 || entry.Length > maximumBytes)
            throw new InvalidDataException($"The backup entry '{entryName}' is too large.");

        return entry;
    }

    private static async Task<byte[]> ReadRequiredEntryAsync(
        ZipArchive archive,
        string entryName,
        long maximumBytes,
        CancellationToken cancellationToken)
    {
        var entry = GetValidatedEntry(archive, entryName, maximumBytes);

        await using var entryStream = entry.Open();
        return await ReadBoundedEntryStreamAsync(
                entryStream,
                entry.Length,
                maximumBytes,
                entryName,
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async Task<byte[]> ReadBoundedEntryStreamAsync(
        Stream source,
        long declaredLength,
        long maximumBytes,
        string entryName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (declaredLength < 0 || declaredLength > maximumBytes || declaredLength > int.MaxValue)
            throw new InvalidDataException($"The backup entry '{entryName}' is too large.");

        var bytes = new byte[checked((int)declaredLength)];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var bytesRead = await source.ReadAsync(bytes.AsMemory(offset), cancellationToken)
                .ConfigureAwait(false);
            if (bytesRead == 0)
            {
                throw new InvalidDataException(
                    $"The backup entry '{entryName}' does not match its declared size.");
            }

            offset += bytesRead;
        }

        var trailingByte = new byte[1];
        if (await source.ReadAsync(trailingByte, cancellationToken).ConfigureAwait(false) != 0)
        {
            throw new InvalidDataException(
                $"The backup entry '{entryName}' exceeds its declared size.");
        }

        return bytes;
    }

    private static async Task<string?> ReadAndValidateJsonEntryAsync(
        ZipArchive archive,
        string entryName,
        string expectedHash,
        long maximumBytes,
        bool materializeContent,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadRequiredEntryAsync(
                archive,
                entryName,
                maximumBytes,
                cancellationToken)
            .ConfigureAwait(false);
        VerifyHash(bytes, expectedHash, entryName);
        ValidateJson(bytes, entryName);
        return materializeContent ? Encoding.UTF8.GetString(bytes) : null;
    }

    private static async Task WriteBackupContentArchiveAsync(
        Stream stream,
        MetadataBackupContent content,
        MetadataBackupReason reason,
        DateTimeOffset createdUtc,
        GogArchiveBackupCapture archiveCapture, ProviderArchiveCapture itch, ProviderArchiveCapture local,
        CancellationToken cancellationToken)
    {
        var libraryBytes = Encoding.UTF8.GetBytes(content.LibraryJson);
        var settingsBytes = Encoding.UTF8.GetBytes(content.SettingsJson);
        EnsureEntrySize(LibraryEntryName, libraryBytes.LongLength, MaximumJsonEntryBytes);
        EnsureEntrySize(SettingsEntryName, settingsBytes.LongLength, MaximumJsonEntryBytes);

        var indexBytes = WriteArchiveIndex(archiveCapture.Data);
        var manifest = new MetadataBackupManifest
        {
            FormatVersion = BackupFormatVersion,
            CreatedUtc = createdUtc,
            Reason = reason,
            RetromindVersion = ResolveRetromindVersion(),
            LibrarySha256 = ComputeSha256(libraryBytes),
            SettingsSha256 = ComputeSha256(settingsBytes),
            ArchiveStatus = archiveCapture.Status,
            ArchiveIndexSha256 = indexBytes == null ? null : ComputeSha256(indexBytes),
            ItchStatus = itch.Info.Status, ItchSha256 = itch.Payload == null ? null : ComputeSha256(itch.Payload),
            LocalStatus = local.Info.Status, LocalSha256 = local.Payload == null ? null : ComputeSha256(local.Payload)
        };

        await WriteArchiveAsync(
                stream,
                libraryBytes,
                settingsBytes,
                JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJsonOptions),
                archiveCapture.Data, indexBytes, itch.Payload, local.Payload,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static void EnsureEntrySize(string entryName, long length, long maximumBytes)
    {
        if (length < 0 || length > maximumBytes)
            throw new InvalidDataException($"The backup entry '{entryName}' is too large.");
    }

    private static async Task WriteArchiveAsync(
        Stream stream,
        byte[] libraryBytes,
        byte[] settingsBytes,
        byte[] manifestBytes,
        GogArchiveBackupData? data, byte[]? indexBytes, byte[]? itch, byte[]? local,
        CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);

        await WriteEntryAsync(archive, LibraryEntryName, libraryBytes, cancellationToken).ConfigureAwait(false);
        await WriteEntryAsync(archive, SettingsEntryName, settingsBytes, cancellationToken).ConfigureAwait(false);
        await WriteEntryAsync(archive, ManifestEntryName, manifestBytes, cancellationToken).ConfigureAwait(false);
        if (data != null && indexBytes != null)
        {
            await WriteEntryAsync(archive, ArchiveIndexEntryName, indexBytes, cancellationToken).ConfigureAwait(false);
            foreach (var file in data.Files)
                await WriteEntryAsync(archive, ArchiveFilePrefix + file.Path, file.Bytes, cancellationToken).ConfigureAwait(false);
        }
        if (itch != null) await WriteEntryAsync(archive, ItchSectionName, itch, cancellationToken).ConfigureAwait(false);
        if (local != null) await WriteEntryAsync(archive, LocalSectionName, local, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteEntryAsync(
        ZipArchive archive,
        string entryName,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var entryStream = entry.Open();
        await entryStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    private string BuildUniqueArchivePath(DateTimeOffset createdUtc)
    {
        var stem = ArchivePrefix + createdUtc.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
        var candidate = Path.Combine(BackupDirectory, stem + ".zip");
        var suffix = 2;
        while (LinuxFileSystemHelper.ReadEntryIdentity(candidate) != null)
        {
            candidate = Path.Combine(
                BackupDirectory,
                stem + "-" + suffix.ToString(CultureInfo.InvariantCulture) + ".zip");
            suffix++;
        }

        return candidate;
    }

    private string ResolveManagedBackupPath(string backupPath)
    {
        if (string.IsNullOrWhiteSpace(backupPath))
            throw new ArgumentException("A backup path is required.", nameof(backupPath));

        var fullPath = Path.GetFullPath(backupPath);
        var backupRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(BackupDirectory));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(fullPath) ?? string.Empty);
        if (!string.Equals(parent, backupRoot, StringComparison.Ordinal) ||
            !Path.GetFileName(fullPath).StartsWith(ArchivePrefix, StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(fullPath), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The selected file is not a managed Retromind metadata backup.");
        }

        return fullPath;
    }

    private static void ValidateJson(string json, string entryName)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException($"The backup entry '{entryName}' is empty.");

        try
        {
            using var _ = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The backup entry '{entryName}' contains invalid JSON.", ex);
        }
    }

    private static void ValidateJson(ReadOnlySpan<byte> json, string entryName)
    {
        if (json.IsEmpty)
            throw new InvalidDataException($"The backup entry '{entryName}' is empty.");

        try
        {
            var reader = new Utf8JsonReader(json, isFinalBlock: true, state: default);
            while (reader.Read())
            {
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The backup entry '{entryName}' contains invalid JSON.", ex);
        }
    }

    private static void VerifyHash(byte[] bytes, string expectedHash, string entryName)
    {
        if (!string.Equals(ComputeSha256(bytes), expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The backup entry '{entryName}' failed its checksum validation.");
    }

    private static string ComputeSha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string ResolveRetromindVersion()
        => typeof(MetadataBackupService).Assembly
               .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
               ?.InformationalVersion
           ?? typeof(MetadataBackupService).Assembly.GetName().Version?.ToString()
           ?? "unknown";

    private static async Task<FileStream> TakeBackupLeaseAsync(StoreDirectoryDeletionHelper.DirectoryIdentity directory,
        LinuxFileSystemHelper.DirectoryHandle anchored, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            directory.Verify();
            var expected = anchored.ReadRegularFile(BackupLeaseName);
            FileStream lease;
            try
            {
                lease = anchored.OpenRegularFile(BackupLeaseName, expected == null ? FileMode.CreateNew : FileMode.Open,
                    FileAccess.ReadWrite, expected, out _);
            }
            catch (IOException) when (expected == null && anchored.ReadRegularFile(BackupLeaseName) != null) { continue; }
            try
            {
                if (LinuxFileSystemHelper.DirectoryHandle.TryTakeExclusiveLease(lease))
                {
                    VerifyBackupLease(directory, anchored, lease);
                    return lease;
                }
            }
            catch
            {
                lease.Dispose();
                throw;
            }
            lease.Dispose();
            await Task.Delay(30, ct).ConfigureAwait(false);
        }
    }

    private static void VerifyBackupLease(StoreDirectoryDeletionHelper.DirectoryIdentity directory,
        LinuxFileSystemHelper.DirectoryHandle anchored, FileStream lease)
    {
        directory.Verify();
        if (anchored.ReadRegularFile(BackupLeaseName) != anchored.ObserveOpenedFile(lease).Identity)
            throw new IOException("The metadata backup lease was replaced.");
    }

    private sealed class MetadataBackupManifest
    {
        public int FormatVersion { get; init; }
        public DateTimeOffset CreatedUtc { get; init; }
        public MetadataBackupReason Reason { get; init; }
        public string RetromindVersion { get; init; } = string.Empty;
        public string LibrarySha256 { get; init; } = string.Empty;
        public string SettingsSha256 { get; init; } = string.Empty;
        public MetadataArchiveBackupStatus ArchiveStatus { get; init; }
        public string? ArchiveIndexSha256 { get; init; }
        public MetadataArchiveBackupStatus? ItchStatus { get; init; }
        public string? ItchSha256 { get; init; }
        public MetadataArchiveBackupStatus? LocalStatus { get; init; }
        public string? LocalSha256 { get; init; }
    }

    private sealed record ValidatedBackup(
        MetadataBackupManifest Manifest,
        MetadataBackupContent? Content, MetadataArchiveBackupInfo ArchiveInfo, GogArchiveBackupData? ArchiveData,
        ProviderArchiveCapture Itch, ProviderArchiveCapture Local);
}

internal enum MetadataBackupCheckpoint { BeforeFileSync, BeforePublish, BeforeDirectorySync, BeforeArchiveManifestPublish, AfterArchiveManifestPublish }
