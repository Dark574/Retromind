using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Helpers;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;

namespace Retromind.Services;

public sealed partial class MetadataBackupService
{
    internal const string ItchSectionName = "itch-archive/metadata.json";
    internal const string LocalSectionName = "local-archive/metadata.json";

    private async Task<(GogArchiveBackupCapture Gog, ProviderArchiveCapture Itch, ProviderArchiveCapture Local)> CaptureAllArchivesAsync(string json, CancellationToken ct)
    {
        DownloadSettings settings;
        try
        {
            using var document = JsonDocument.Parse(json);
            settings = document.RootElement.TryGetProperty(nameof(AppSettings.Downloads), out var value) && value.ValueKind != JsonValueKind.Null
                ? value.Deserialize<DownloadSettings>() ?? new() : new();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return (new(MetadataArchiveBackupStatus.Failed), new(MetadataArchiveBackupStatus.Failed), new(MetadataArchiveBackupStatus.Failed));
        }
        // A transfer can cross providers. Compare the central metadata/transfer stamps across the
        // entire capture window, so pre-transfer GOG/itch.io and post-transfer Local are not silently mixed.
        var before = ArchiveRevisions(settings);
        var gog = await CaptureArchiveAsync(settings, ct).ConfigureAwait(false);
        var itch = await new ItchArchiveStore(_dataRoot).CaptureBackupAsync(settings, _utcNow(), ct).ConfigureAwait(false);
        ProviderArchiveCapture local;
        try
        {
            local = settings.GameArchiveRoot != null && settings.LocalArchiveIdentity == null
                ? new(MetadataArchiveBackupStatus.Unconfirmed)
                : await CreateLocalStore(settings).CaptureBackupAsync(_utcNow(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        { local = new(MetadataArchiveBackupStatus.Failed); }
        var after = ArchiveRevisions(settings);
        if (before[0] != after[0] && gog.Data != null) gog = new(MetadataArchiveBackupStatus.Partial);
        if (before[1] != after[1] && itch.Payload != null) itch = new(MetadataArchiveBackupStatus.Partial);
        if (before[2] != after[2] && local.Payload != null) local = new(MetadataArchiveBackupStatus.Partial);
        return (gog, itch, local);
    }

    private sealed record ArchiveRevision(LinuxFileSystemHelper.FileStamp Root, LinuxFileSystemHelper.FileStamp? Marker,
        LinuxFileSystemHelper.FileStamp? Manifest, LinuxFileSystemHelper.FileStamp? Transfer,
        LinuxFileSystemHelper.FileStamp? Journal, LinuxFileSystemHelper.FileStamp? Aux);

    private ArchiveRevision?[] ArchiveRevisions(DownloadSettings settings)
    {
        string? gog;
        try { gog = ResolveArchiveSelection(settings).EffectiveGogArchiveDirectory; }
        catch (Exception ex) when (ex is IOException or ArgumentException) { gog = null; }
        return [
            Read(gog, GogArchiveVolume.MarkerName, GogArchiveManifest.FileName, ArchiveRemoval.ArchiveTransferGuard.Name,
                ArchiveRemoval.ArchiveManifestJournal.Name, GogArchiveManifestStore.SuppressionsFile),
            Read(settings.EffectiveItchArchiveDirectory, ItchArchiveStore.MarkerName, ItchArchiveStore.ManifestName,
                ArchiveRemoval.ArchiveTransferGuard.Name, ArchiveRemoval.ArchiveManifestJournal.Name, null),
            Read(Path.Combine(settings.EffectiveLocalArchiveDirectory, LocalArchiveManifest.MetadataDirectory),
                LocalArchiveStore.MarkerName, LocalArchiveStore.ManifestName, LocalArchiveStore.TransferJournalName,
                ArchiveRemoval.ArchiveManifestJournal.Name, null)
        ];

        ArchiveRevision? Read(string? path, string marker, string manifest, string transfer, string journal, string? aux)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                var root = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetFullPath(path, _dataRoot));
                using var directory = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
                return new(directory.ObserveDirectory(), directory.ObserveFile(marker), directory.ObserveFile(manifest),
                    directory.ObserveFile(transfer), directory.ObserveFile(journal), aux == null ? null : directory.ObserveFile(aux));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
        }
    }

    private LocalArchiveStore CreateLocalStore(DownloadSettings settings)
    {
        var roots = new[] { settings.EffectiveGogArchiveDirectory, settings.EffectiveItchArchiveDirectory, BackupDirectory }
            .Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => Path.GetFullPath(path!, _dataRoot)).ToArray();
        return new(_dataRoot, protectedRoots: roots, sharedSettings: settings);
    }

    internal static string SanitizeBackupSettings(string json)
    {
        var safe = SettingsService.ProtectRestoredArchiveRetention(json);
        if (JsonNode.Parse(safe) is not JsonObject root) return safe;
        var changed = root[nameof(AppSettings.ParentalLockPasswordEncrypted)] != null && root.Remove(nameof(AppSettings.ParentalLockPasswordEncrypted));
        if (root[nameof(AppSettings.Scrapers)] is JsonArray scrapers)
            foreach (var scraper in scrapers.OfType<JsonObject>())
                foreach (var key in new[] { "EncryptedApiKey", "EncryptedPassword", "EncryptedClientSecret", "ApiKey", "Password", "ClientSecret" })
                    changed |= scraper.Remove(key);
        return changed ? root.ToJsonString() : safe;
    }

    private static void ValidateArchiveEntryNames(ZipArchive zip, MetadataBackupManifest manifest)
    {
        // Independent limits: adding the two single-entry sections must not reduce the GOG budget.
        if (zip.Entries.Count > GogArchiveManifestStore.BackupFileLimit + 7)
            throw new InvalidDataException("Too many metadata backup entries.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (!names.Add(name) || name is not (LibraryEntryName or SettingsEntryName or ManifestEntryName) &&
                !(manifest.FormatVersion >= 2 && (name == ArchiveIndexEntryName || name.StartsWith(ArchiveFilePrefix, StringComparison.Ordinal))) &&
                !(manifest.FormatVersion >= 3 && name is (ItchSectionName or LocalSectionName)))
                throw new InvalidDataException("Unexpected or duplicate metadata backup entry.");
        }
    }

    private static async Task<ProviderArchiveCapture> ReadProviderSectionAsync(ZipArchive archive, MetadataBackupManifest manifest,
        string name, MetadataArchiveBackupStatus? status, string? hash, bool materialize, CancellationToken ct)
    {
        if (manifest.FormatVersion < 3) return new(MetadataArchiveBackupStatus.Legacy);
        if (status == null || !Enum.IsDefined(status.Value) || status == MetadataArchiveBackupStatus.Legacy)
            throw new InvalidDataException("Invalid provider backup status.");
        if (hash == null)
        {
            if (status == MetadataArchiveBackupStatus.Complete || archive.GetEntry(name) != null)
                throw new InvalidDataException("Missing or unexpected provider backup metadata.");
            return new(status.Value);
        }
        if (status is not (MetadataArchiveBackupStatus.Complete or MetadataArchiveBackupStatus.Partial))
            throw new InvalidDataException("Unexpected provider backup metadata.");
        var itch = name == ItchSectionName;
        var bytes = await ReadRequiredEntryAsync(archive, name, itch ? ItchArchiveStore.BackupSectionLimit : LocalArchiveStore.BackupSectionLimit, ct).ConfigureAwait(false);
        VerifyHash(bytes, hash, name);
        try
        {
            var itchSnapshot = itch ? ItchArchiveStore.ValidateBackup(bytes, listObsoleteLayout: true) : null;
            var localSnapshot = itch ? null : LocalArchiveStore.ValidateBackup(bytes);
            var info = itchSnapshot != null ? ItchArchiveStore.BackupInfo(itchSnapshot) : LocalArchiveStore.BackupInfo(localSnapshot!);
            if (info.Status != status) throw new InvalidDataException("Provider backup summary does not match the metadata.");
            return new(info) { Itch = materialize ? itchSnapshot : null, Local = materialize ? localSnapshot : null };
        }
        catch (ItchArchiveStore.ObsoleteBackupLayout)
        { return new(MetadataArchiveBackupStatus.Legacy); }
        catch (Exception ex) when (ex is ItchException or LocalArchiveException or JsonException or ArgumentException)
        { throw new InvalidDataException("Invalid archived provider metadata.", ex); }
    }

    internal async Task<PreparedProviderRestore?> PreviewProviderRestoreAsync(string backupPath, DownloadSettings settings, bool itch,
        CancellationToken ct = default)
    {
        var backup = await ReadManagedBackupAsync(backupPath, materializeContent: false, materializeArchive: true, ct).ConfigureAwait(false);
        var capture = itch ? backup.Itch : backup.Local;
        if (capture.Itch == null && capture.Local == null) return null;
        var review = itch
            ? await new ItchArchiveStore(_dataRoot).PreviewBackupAsync(settings, capture.Itch!, ct).ConfigureAwait(false)
            : await CreateLocalStore(settings).PreviewBackupAsync(capture.Local!, ct).ConfigureAwait(false);
        return new(backupPath, (itch ? backup.Manifest.ItchSha256 : backup.Manifest.LocalSha256)!, review);
    }

    internal async Task<int> RestoreProviderMetadataAsync(PreparedProviderRestore prepared, DownloadSettings settings, bool itch,
        CancellationToken ct = default)
    {
        var backup = await ReadManagedBackupAsync(prepared.BackupPath, false, true, ct).ConfigureAwait(false);
        var capture = itch ? backup.Itch : backup.Local;
        if (capture.Itch == null && capture.Local == null || (itch ? backup.Manifest.ItchSha256 : backup.Manifest.LocalSha256) != prepared.Sha256)
            throw new InvalidOperationException("The selected backup changed after preview.");
        return itch
            ? await new ItchArchiveStore(_dataRoot).RestoreBackupAsync(settings, capture.Itch!, prepared.Review, ct, _checkpoint).ConfigureAwait(false)
            : await CreateLocalStore(settings).RestoreBackupAsync(capture.Local!, prepared.Review, ct, _checkpoint).ConfigureAwait(false);
    }
}
