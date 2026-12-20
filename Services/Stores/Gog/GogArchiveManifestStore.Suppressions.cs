using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveSuppressionReason { Revoked, Consumed, Held }
internal sealed record GogArchiveSuppressionKey(string ProductId, GogArchiveInstallerReference Installer);
internal sealed record GogArchiveSuppression(GogArchiveSuppressionKey Key, GogArchiveSuppressionReason Reason);
internal sealed record GogArchiveSuppressionDocument(int Schema, string ArchiveId,
    ImmutableArray<GogArchiveSuppression> Entries, string Checksum);

internal sealed partial class GogArchiveManifestStore
{
    internal const string SuppressionsFile = ".retromind-gog-suppressions.json";
    private const int MaxSuppressionBytes = 2 * 1024 * 1024;
    private sealed class CleanupInterruption { internal volatile bool Requested; }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CleanupInterruption> ActiveCleanup = new();

    private static string DecisionHash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions)));

    private static Dictionary<GogArchiveSuppressionKey, GogArchiveSuppression> ReadSuppressions(Archive archive,
        out FileStamp? stamp, GogArchiveManifest? manifest = null)
    {
        stamp = archive.Directory.ObserveFile(SuppressionsFile);
        if (stamp == null)
        {
            manifest ??= Read(archive, verifyDirectories: false, showRemoval: true).Document;
            if (manifest?.SuppressionsRequired == true) throw new InvalidDataException("The archive suppression document is missing.");
            return [];
        }
        try { return DecodeSuppressions(ReadStableMetadata(archive.Directory, SuppressionsFile, MaxSuppressionBytes, stamp.Value), archive.Id); }
        catch (JsonException ex) { throw new InvalidDataException("Invalid archive suppression document.", ex); }
    }

    private static Dictionary<GogArchiveSuppressionKey, GogArchiveSuppression> DecodeSuppressions(byte[] bytes, string archiveId)
    {
        var document = JsonSerializer.Deserialize<GogArchiveSuppressionDocument>(bytes, JsonOptions);
        if (document is not { Schema: 1, Entries.IsDefault: false } || document.ArchiveId != archiveId)
            throw new InvalidDataException("Invalid archive suppression document.");
        var result = new Dictionary<GogArchiveSuppressionKey, GogArchiveSuppression>();
        foreach (var item in document.Entries)
        {
            if (item?.Key?.Installer == null || !GogInstallService.IsArchiveProductId(item.Key.ProductId) ||
                !IsRelativeDirectory(item.Key.Installer.Directory) || !IsInstallerEntry(item.Key.Installer.FileName) ||
                !IsReceiptPart(item.Key.Installer.FileName) || !Enum.IsDefined(item.Reason) || !result.TryAdd(item.Key, item))
                throw new InvalidDataException("Invalid archive suppression.");
        }
        if (document.Checksum != SuppressionChecksum(document.ArchiveId, document.Entries)) throw new InvalidDataException("Invalid archive suppression checksum.");
        return result;
    }

    private static string SuppressionChecksum(string archiveId, IEnumerable<GogArchiveSuppression> entries)
    {
        var fields = new List<string> { archiveId };
        foreach (var item in entries.OrderBy(e => e.Key.ProductId, StringComparer.Ordinal).ThenBy(e => e.Key.Installer.Directory, StringComparer.Ordinal)
            .ThenBy(e => e.Key.Installer.FileName, StringComparer.Ordinal))
        {
            fields.Add(item.Key.ProductId);
            fields.Add(item.Key.Installer.Directory);
            fields.Add(item.Key.Installer.FileName);
            fields.Add(((int)item.Reason).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', fields) + "\0")));
    }

    private static bool SameSuppressions(Archive archive, FileStamp? stamp) => archive.Directory.ObserveFile(SuppressionsFile) == stamp;

    private void WriteSuppressions(Archive archive, IEnumerable<GogArchiveSuppression> values, FileStamp? expected)
    {
        var entries = values.OrderBy(e => e.Key.ProductId, StringComparer.Ordinal).ThenBy(e => e.Key.Installer.Directory, StringComparer.Ordinal)
            .ThenBy(e => e.Key.Installer.FileName, StringComparer.Ordinal).ToImmutableArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new GogArchiveSuppressionDocument(1, archive.Id, entries,
            SuppressionChecksum(archive.Id, entries)), JsonOptions);
        if (bytes.Length > MaxSuppressionBytes) throw new IOException("Archive suppression size limit reached.");
        Write(archive, SuppressionsFile, expected?.Identity, bytes, () => { }, () =>
        {
            if (!SameSuppressions(archive, expected)) throw new IOException("Archive suppressions changed.");
        });
    }

    private bool MergeBackupSuppressions(Archive archive, GogArchiveBackupData backup, GogArchiveManifest? live)
    {
        var entries = ReadSuppressions(archive, out var stamp, live);
        if (backup.Files.FirstOrDefault(file => file.Path == SuppressionsFile) is { } file)
        {
            var prior = entries.Count;
            foreach (var (key, value) in DecodeSuppressions(file.Bytes, archive.Id))
                entries.TryAdd(key, value);
            if (entries.Count != prior || stamp == null) WriteSuppressions(archive, entries.Values, stamp);
        }
        else if (backup.Manifest.SuppressionsRequired) throw new InvalidDataException("Backup suppressions missing.");
        return archive.Directory.ObserveFile(SuppressionsFile) != null;
    }

    internal async Task SuppressAutomaticRemovalAsync(DownloadSettings selection, GogArchivePackageReceipt receipt, CancellationToken ct)
    {
        using var archive = Open(selection);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        FileStream? held;
        while ((held = archive.TryExistingLease(true, out var exists)) == null)
        {
            if (!exists || clock.Elapsed >= TimeSpan.FromSeconds(5)) throw new IOException("Archive busy.");
            if (ActiveCleanup.TryGetValue(archive.Id, out var run)) run.Requested = true;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        using var lease = held;
        var manifest = Read(archive);
        if (manifest.Status != GogArchiveManifestStatus.Ready ||
            FindReceipt(archive, receipt.Assignment.RelativePath, receipt.FileName) is not { } current ||
            DecisionHash(current) != DecisionHash(receipt) || current.Origin != GogArchiveReceiptOrigin.Adopted || LocalInstallEntry(current) is not { } entry)
            throw new IOException("Archive package changed.");
        var entries = ReadSuppressions(archive, out var stamp, manifest.Document);
        var key = new GogArchiveSuppressionKey(receipt.Assignment.ProductId, new(receipt.SourceDirectory, entry));
        entries[key] = new(key, GogArchiveSuppressionReason.Revoked);
        ct.ThrowIfCancellationRequested();
        WriteSuppressions(archive, entries.Values, stamp);
        if (!manifest.Document!.SuppressionsRequired)
        {
            var next = manifest.Document with { SuppressionsRequired = true };
            Write(archive, GogArchiveManifest.FileName, manifest.PrimaryIdentity, JsonSerializer.SerializeToUtf8Bytes(next, JsonOptions),
                () => { }, () => { if (!SameSnapshot(Read(archive), manifest)) throw new IOException("Archive manifest changed."); });
        }
    }
}
