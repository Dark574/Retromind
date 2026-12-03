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
    string? ValidationError = null);

public sealed record MetadataBackupContent(string LibraryJson, string SettingsJson);

/// <summary>
/// Creates and validates small, versioned backups of Retromind's library and settings JSON.
/// Media, games, themes and portable HOME data are intentionally outside this backup scope.
/// </summary>
public sealed class MetadataBackupService
{
    private const int BackupFormatVersion = 1;
    private const int AutomaticBackupRetention = 10;
    internal const long MaximumJsonEntryBytes = 512L * 1024 * 1024;
    private const long MaximumManifestBytes = 64L * 1024;
    private const string ArchivePrefix = "RetromindMetadata-";
    private const string LibraryEntryName = "retromind_tree.json";
    private const string SettingsEntryName = "app_settings.json";
    private const string ManifestEntryName = "backup-manifest.json";

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _dataRoot;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly SemaphoreSlim _ioGate = new(1, 1);

    public MetadataBackupService()
        : this(AppPaths.DataRoot)
    {
    }

    internal MetadataBackupService(string dataRoot, Func<DateTimeOffset>? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
            throw new ArgumentException("A data root is required.", nameof(dataRoot));

        _dataRoot = Path.GetFullPath(dataRoot);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public string BackupDirectory => Path.Combine(_dataRoot, "Backups");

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

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporaryPath = null;
        LinuxFileSystemHelper.EntryIdentity? temporaryEntry = null;
        StoreDirectoryDeletionHelper.DirectoryIdentity directory = default;
        try
        {
            directory = StoreDirectoryDeletionHelper.PrepareDirectory(BackupDirectory);

            var createdUtc = _utcNow().ToUniversalTime();
            var finalPath = BuildUniqueArchivePath(createdUtc);
            temporaryPath = Path.Combine(
                directory.Path,
                $".{Path.GetFileName(finalPath)}.{Guid.NewGuid():N}.tmp");

            directory.Verify();
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite,
                             FileShare.None, bufferSize: 81920, useAsync: true))
            {
                temporaryEntry = StoreDirectoryDeletionHelper.ReadRegularChild(directory, temporaryPath, singleLink: true);
                await WriteBackupContentArchiveAsync(stream, content, reason, createdUtc, cancellationToken).ConfigureAwait(false);
            }

            // Never publish a partially written or unreadable archive.
            var validated = await ReadBackupCoreAsync(
                    temporaryPath,
                    materializeContent: false,
                    cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (temporaryEntry == null || StoreDirectoryDeletionHelper.ReadRegularChild(directory, temporaryPath, singleLink: true) != temporaryEntry ||
                StoreDirectoryDeletionHelper.ReadRegularChild(directory, finalPath) != null)
                throw new IOException($"The backup directory changed before publication: '{finalPath}'.");
            File.Move(temporaryPath, finalPath, overwrite: false);
            temporaryPath = null;

            var createdBackup = CreateBackupInfo(finalPath, validated.Manifest);
            await PruneAutomaticBackupsCoreAsync(directory, createdBackup, cancellationToken).ConfigureAwait(false);
            // Recheck file metadata after retention without unpacking the archive again.
            return CreateBackupInfo(finalPath, validated.Manifest);
        }
        finally
        {
            if (temporaryPath != null && temporaryEntry != null)
                TryDeleteFile(directory, temporaryPath, temporaryEntry, temporary: true);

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
            var backups = new List<MetadataBackupInfo>();
            foreach (var path in Directory.EnumerateFiles(
                         BackupDirectory,
                         ArchivePrefix + "*.zip",
                         SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (StoreDirectoryDeletionHelper.ReadRegularChild(directory, path) == null)
                        continue;
                    backups.Add(await ReadBackupInfoCoreAsync(path, cancellationToken).ConfigureAwait(false));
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
        var safePath = ResolveManagedBackupPath(backupPath);
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(BackupDirectory);
            if (StoreDirectoryDeletionHelper.ReadRegularChild(directory, safePath) == null)
                throw new FileNotFoundException("The selected backup is missing.", safePath);
            var validated = await ReadBackupCoreAsync(
                    safePath,
                    materializeContent: true,
                    cancellationToken)
                .ConfigureAwait(false);
            return validated.Content
                   ?? throw new InvalidDataException("The metadata backup content was not loaded.");
        }
        finally
        {
            _ioGate.Release();
        }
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
            if (StoreDirectoryDeletionHelper.ReadRegularChild(directory, safePath) != null)
                File.Delete(safePath);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private async Task PruneAutomaticBackupsCoreAsync(
        StoreDirectoryDeletionHelper.DirectoryIdentity directory,
        MetadataBackupInfo createdBackup,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(BackupDirectory))
            return;

        directory.Verify();
        var automaticBackups = new List<(MetadataBackupInfo Backup, LinuxFileSystemHelper.EntryIdentity Entry)>();
        foreach (var path in Directory.EnumerateFiles(
                     BackupDirectory,
                     ArchivePrefix + "*.zip",
                     SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (StoreDirectoryDeletionHelper.ReadRegularChild(directory, path) is not { } entry)
                    continue;
                // Reuse only the archive validated and published by this creation operation.
                // Existing archives must be checked again in case their contents changed.
                var backup = string.Equals(path, createdBackup.FilePath, StringComparison.Ordinal)
                    ? createdBackup
                    : await ReadBackupInfoCoreAsync(path, cancellationToken).ConfigureAwait(false);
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

        foreach (var (obsolete, entry) in automaticBackups
                     .OrderByDescending(backup => backup.Backup.CreatedUtc)
                     .ThenByDescending(backup => backup.Backup.FileName, StringComparer.Ordinal)
                     .Skip(AutomaticBackupRetention))
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryDeleteFile(directory, obsolete.FilePath, entry);
        }
    }

    private static async Task<MetadataBackupInfo> ReadBackupInfoCoreAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var validated = await ReadBackupCoreAsync(
                path,
                materializeContent: false,
                cancellationToken)
            .ConfigureAwait(false);
        return CreateBackupInfo(path, validated.Manifest);
    }

    private static MetadataBackupInfo CreateBackupInfo(string path, MetadataBackupManifest manifest)
    {
        var file = new FileInfo(path);
        return new MetadataBackupInfo(
            file.FullName,
            file.Name,
            manifest.CreatedUtc,
            manifest.Reason,
            manifest.RetromindVersion,
            file.Length,
            IsValid: true);
    }

    private static Task<ValidatedBackup> ReadBackupCoreAsync(
        string path,
        bool materializeContent,
        CancellationToken cancellationToken)
        // ZIP processing, hashing and JSON parsing must also stay off the UI thread
        // when the asynchronous reads complete synchronously from filesystem caches.
        => Task.Run(
            () => ReadBackupArchiveAsync(path, materializeContent, cancellationToken),
            cancellationToken);

    private static async Task<ValidatedBackup> ReadBackupArchiveAsync(
        string path,
        bool materializeContent,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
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
        return new ValidatedBackup(
            manifest,
            content);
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

        if (manifest.FormatVersion != BackupFormatVersion)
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
        CancellationToken cancellationToken)
    {
        var libraryBytes = Encoding.UTF8.GetBytes(content.LibraryJson);
        var settingsBytes = Encoding.UTF8.GetBytes(content.SettingsJson);
        EnsureEntrySize(LibraryEntryName, libraryBytes.LongLength, MaximumJsonEntryBytes);
        EnsureEntrySize(SettingsEntryName, settingsBytes.LongLength, MaximumJsonEntryBytes);

        var manifest = new MetadataBackupManifest
        {
            FormatVersion = BackupFormatVersion,
            CreatedUtc = createdUtc,
            Reason = reason,
            RetromindVersion = ResolveRetromindVersion(),
            LibrarySha256 = ComputeSha256(libraryBytes),
            SettingsSha256 = ComputeSha256(settingsBytes)
        };

        await WriteArchiveAsync(
                stream,
                libraryBytes,
                settingsBytes,
                JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJsonOptions),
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
        CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);

        await WriteEntryAsync(archive, LibraryEntryName, libraryBytes, cancellationToken).ConfigureAwait(false);
        await WriteEntryAsync(archive, SettingsEntryName, settingsBytes, cancellationToken).ConfigureAwait(false);
        await WriteEntryAsync(archive, ManifestEntryName, manifestBytes, cancellationToken).ConfigureAwait(false);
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

    private static void TryDeleteFile(StoreDirectoryDeletionHelper.DirectoryIdentity directory, string path,
        LinuxFileSystemHelper.EntryIdentity? expected, bool temporary = false)
    {
        try
        {
            var entry = StoreDirectoryDeletionHelper.ReadRegularChild(directory, path, singleLink: temporary);
            if (entry != null && entry == expected)
                File.Delete(path);
        }
        catch
        {
            // Best effort for failed temporary files and automatic retention.
        }
    }

    private sealed class MetadataBackupManifest
    {
        public int FormatVersion { get; init; }
        public DateTimeOffset CreatedUtc { get; init; }
        public MetadataBackupReason Reason { get; init; }
        public string RetromindVersion { get; init; } = string.Empty;
        public string LibrarySha256 { get; init; } = string.Empty;
        public string SettingsSha256 { get; init; } = string.Empty;
    }

    private sealed record ValidatedBackup(
        MetadataBackupManifest Manifest,
        MetadataBackupContent? Content);
}
