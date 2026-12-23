using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using static Retromind.Services.Stores.Gog.GogArchiveInventory;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    // Keep an explicit entry bound while supporting large inventories with several
    // generations per product. The byte and encoded index limits remain independent.
    internal const int BackupFileLimit = 32768;
    internal const int BackupBytesLimit = 128 * 1024 * 1024;
    private const int MaxLegacyReceiptBytes = 262144;
    private static readonly JsonSerializerOptions HistoricalJsonOptions = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    internal Task<GogArchiveBackupCapture> CaptureBackupAsync(DownloadSettings selection, Func<DateTimeOffset> clock,
        CancellationToken ct) => Task.Run(() => CaptureBackup(selection, clock, ct), ct);

    private GogArchiveBackupCapture CaptureBackup(DownloadSettings selection, Func<DateTimeOffset> clock, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(selection.EffectiveGogArchiveDirectory) && selection.GogArchiveIdentity == null && !selection.KeepGogInstallers)
            return new(MetadataArchiveBackupStatus.NotConfigured);

        try
        {
            using var archive = Open(selection);
            var leaseEntry = archive.Directory.ReadRegularFile(GogArchiveManifest.LeaseName);
            using var lease = leaseEntry == null ? null : archive.Directory.OpenRegularFile(GogArchiveManifest.LeaseName,
                FileMode.Open, FileAccess.Read, leaseEntry, out _);
            if (lease != null && !LinuxFileSystemHelper.DirectoryHandle.TryTakeSharedLease(lease))
                return new(MetadataArchiveBackupStatus.Failed);

            var observations = new Dictionary<string, GogArchiveDirectoryObservation>(StringComparer.Ordinal);
            var expectedManifest = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
            var emptyRoot = expectedManifest == null ? archive.Directory.ObserveDirectory() : (LinuxFileSystemHelper.FileStamp?)null;
            if (expectedManifest == null && archive.Directory.EnumerateNames().Any(name => name is not
                (GogArchiveVolume.MarkerName or GogArchiveManifest.LeaseName)))
                return new(MetadataArchiveBackupStatus.Partial);
            var bytes = expectedManifest is { } recordedManifest
                ? ReadStableMetadata(archive.Directory, GogArchiveManifest.FileName, MaxManifestBytes, recordedManifest)
                : JsonSerializer.SerializeToUtf8Bytes(new GogArchiveManifest(GogArchiveManifest.CurrentSchema, archive.Id, []), JsonOptions);
            if (DecodeManifest(bytes, archive.Id, archive).Document is not { } manifest || manifest.Assignments.Length > BackupFileLimit)
                return new(MetadataArchiveBackupStatus.Partial);

            const string markerName = GogArchiveVolume.MarkerName;
            var markerStamp = archive.Directory.ObserveFile(markerName) ??
                throw new IOException("The archive volume marker disappeared during backup.");
            var marker = ReadStableMetadata(archive.Directory, markerName, GogArchiveVolume.MarkerSize, markerStamp);
            var volume = ReadBackupVolume(archive.Directory);
            var files = new List<GogArchiveBackupFile> { new(GogArchiveManifest.FileName, bytes), new(markerName, marker) };
            var suppressions = ReadSuppressions(archive, out var suppressionStamp, manifest);
            if (suppressionStamp is { } recordedSuppressions)
                files.Add(new(SuppressionsFile, ReadStableMetadata(archive.Directory, SuppressionsFile, MaxSuppressionBytes, recordedSuppressions)));
            var budget = new BackupBudget();
            foreach (var file in files)
                budget.Add(file);
            var assignments = manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
            var installerBindings = new GogArchiveInstallerBindingIndex(manifest.Assignments);
            var scopes = manifest.Assignments.ToLookup(entry => entry.RelativePath, StringComparer.Ordinal);
            var sources = new Dictionary<string, HashSet<GogArchiveAssignment>>(StringComparer.Ordinal);
            var localPackages = new Dictionary<(string Directory, string Revision), List<GogArchivePackageReceipt>>();
            var skipped = 0;
            foreach (var group in scopes)
            {
                var scope = group.ToArray();
                CaptureDirectory(group.Key, scope, scanPackages: true);
                CaptureVersionFolders(group.Key, scope);
            }
            foreach (var (source, scope) in sources)
            {
                if (!observations.ContainsKey(source))
                    CaptureDirectory(source, scope.ToArray(), scanPackages: false);
            }

            checkpoint?.Invoke(GogArchiveManifestCheckpoint.BackupCaptured, GogArchiveManifest.FileName);
            archive.Verify();
            if (archive.Directory.ReadRegularFile(GogArchiveManifest.LeaseName) != leaseEntry)
                throw new IOException("The archive lease changed during backup.");
            foreach (var (path, recorded) in observations)
            {
                ct.ThrowIfCancellationRequested();
                using var directory = archive.OpenDirectory(path);
                if (directory?.ObserveDirectory() != recorded.Stamp || directory != null &&
                    recorded.Metadata.Any(file => directory.ObserveFile(file.Name) != file.Stamp))
                    throw new IOException("Archive metadata changed during backup.");
            }
            archive.Verify();
            if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != expectedManifest ||
                archive.Directory.ObserveFile(markerName) != markerStamp || !SameSuppressions(archive, suppressionStamp) ||
                emptyRoot != null && archive.Directory.ObserveDirectory() != emptyRoot)
                throw new IOException("The archive manifest or volume marker changed during backup.");

            var status = skipped == 0 ? MetadataArchiveBackupStatus.Complete : MetadataArchiveBackupStatus.Partial;
            var captured = ValidateBackupFiles(archive.Id, clock().ToUniversalTime(), status, skipped, files, volume, ct);
            return new(status, captured);

            void CaptureVersionFolders(string game, GogArchiveAssignment[] scope)
            {
                var versions = FromDirectory(game, VersionsDirectoryName);
                LinuxFileSystemHelper.DirectoryHandle? directory;
                try { directory = archive.OpenDirectory(versions); }
                catch (Exception ex) when (IsFileError(ex)) { skipped++; return; }
                using var held = directory;
                if (directory == null)
                {
                    observations.TryAdd(versions, new(null, []));
                    return;
                }
                observations.TryAdd(versions, new(directory.ObserveDirectory(), []));
                var matched = 0;
                foreach (var name in directory.EnumerateNames())
                {
                    ct.ThrowIfCancellationRequested();
                    var child = FromDirectory(versions, name);
                    if (!IsRelativeDirectory(child) || TryReadFolderKey(child) is not { } key ||
                        !scope.Any(assignment => assignment.ProductId == key.Product))
                        continue;
                    if (++matched > BackupFileLimit)
                        throw new IOException("There are too many archived version directories to back up.");
                    AddSource(child, assignments[key.Product]);
                }
            }

            void AddSource(string path, GogArchiveAssignment assignment)
            {
                if (!sources.TryGetValue(path, out var bound))
                    sources.Add(path, bound = []);
                bound.Add(assignment);
            }

            void CaptureDirectory(string path, GogArchiveAssignment[] scope, bool scanPackages)
            {
                ct.ThrowIfCancellationRequested();
                LinuxFileSystemHelper.DirectoryHandle? directory;
                try { directory = archive.OpenDirectory(path); }
                catch (Exception ex) when (IsFileError(ex)) { skipped++; return; }
                using (directory)
                {
                    if (directory == null)
                    {
                        observations.Add(path, new(null, []));
                        skipped++;
                        return;
                    }
                    var stamp = directory.ObserveDirectory();
                    var observed = new List<GogArchiveReceiptObservation>();
                    var legacy = new List<(string Name, string Revision)>();
                    var keys = new HashSet<PackageKey>();
                    if (TryReadFolderKey(path) is { } folder && scope.Any(item => item.ProductId == folder.Product))
                        keys.Add(folder);
                    foreach (var name in directory.EnumerateNames())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (scanPackages && IsReceiptName(name))
                        {
                            CaptureFile(name, MaxReceiptBytes, data =>
                            {
                                var receipt = DecodePackage(data, archive.Id, path, name).Receipt ??
                                    throw new InvalidDataException("Invalid archive package receipt.");
                                if (receipt.Pending != null)
                                    throw new InvalidDataException("An installer publication is still pending.");
                                if (!assignments.TryGetValue(receipt.Assignment.ProductId, out var assignment) ||
                                    !SameBinding(assignment, receipt.Assignment) ||
                                    !installerBindings.Includes(assignment, receipt.SourceDirectory,
                                        receipt.Files.Select(part => part.RelativePath)))
                                    return null; // An earlier, no longer registered assignment.
                                if (receipt.SourceDirectory != path && !(CanHaveRemovedGenerationDirectory(receipt) &&
                                    archive.FindDirectory(receipt.SourceDirectory) == null))
                                    AddSource(receipt.SourceDirectory, assignment);
                                if (receipt.Evidence == GogArchiveReceiptEvidence.LocalDownload)
                                {
                                    var key = (receipt.SourceDirectory, receipt.PackageRevision);
                                    if (!localPackages.TryGetValue(key, out var packages))
                                        localPackages.Add(key, packages = []);
                                    packages.Add(receipt);
                                }
                                if (receipt.Replacement != null || receipt.Cleanup != null || receipt.ImportCleanupConsent != null)
                                    return JsonSerializer.SerializeToUtf8Bytes(WithoutCleanupAuthority(receipt) with { SourceIdentity = null }, JsonOptions);
                                return data;
                            });
                        }
                        else if (TryReadPackageKey(name, MarkerPrefix) is { } key && scope.Any(item => item.ProductId == key.Product))
                        {
                            if (CaptureFile(name, 0, data => data))
                                keys.Add(key);
                        }
                        else if (TryLegacyRevision(name) is { } revision)
                            legacy.Add((name, revision));
                    }
                    foreach (var (name, revision) in legacy)
                    {
                        var registered = localPackages.GetValueOrDefault((path, revision));
                        if (keys.Count == 0 && registered == null)
                            continue;
                        CaptureFile(name, MaxLegacyReceiptBytes, data =>
                        {
                            var receipt = DecodeLegacy(data, revision);
                            if (registered != null)
                                return registered.Count == 1 && MatchesLocalPackage(registered[0], receipt) ? data : null;
                            var matches = keys.Count(key => LegacyMatches(key, TryReadFolderKey(path), receipt));
                            if (matches > 1)
                                throw new InvalidDataException("Ambiguous historical archive receipt.");
                            return matches == 1 ? data : null;
                        });
                    }
                    if (observations.TryGetValue(path, out var prior) && prior.Stamp != stamp)
                        throw new IOException("An archive directory changed during backup discovery.");
                    observations[path] = new(stamp, observed);

                    bool CaptureFile(string name, int maximum, Func<byte[], byte[]?> include)
                    {
                        GogArchiveBackupFile file;
                        try
                        {
                            var expected = directory.ObserveFile(name) ?? throw new IOException("Archive metadata disappeared.");
                            observed.Add(new(name, expected));
                            var data = ReadStableMetadata(directory, name, maximum, expected);
                            var selected = include(data);
                            if (selected == null) return false;
                            if (selected.Length > maximum) throw new InvalidDataException("The archived receipt is too large.");
                            data = selected;
                            file = new(FromDirectory(path, name), data);
                        }
                        catch (Exception ex) when (IsFileError(ex) || ex is JsonException or InvalidDataException)
                        {
                            skipped++;
                            return false;
                        }
                        budget.Add(file);
                        files.Add(file);
                        return true;
                    }
                }
            }
        }
        catch (GogArchiveVolumeException ex) { return new(BackupVolumeStatus(StatusFor(ex))); }
        catch (Exception ex) when (IsFileError(ex) || ex is JsonException or InvalidDataException) { return new(MetadataArchiveBackupStatus.Failed); }
    }

    internal static GogArchiveBackupData ValidateBackupFiles(string archiveId, DateTimeOffset captured,
        MetadataArchiveBackupStatus status, int skipped, IReadOnlyList<GogArchiveBackupFile> files,
        GogArchiveBackupVolume? volume, CancellationToken ct)
    {
        if (!Guid.TryParseExact(archiveId, "N", out _) || captured == default ||
            status is not (MetadataArchiveBackupStatus.Complete or MetadataArchiveBackupStatus.Partial) ||
            skipped < 0 || (status == MetadataArchiveBackupStatus.Complete) != (skipped == 0))
            throw new InvalidDataException("Invalid archive backup metadata summary.");
        var budget = new BackupBudget();
        var entries = new Dictionary<string, GogArchiveBackupFile>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            budget.Add(file);
            if (file.Bytes.Length > BackupEntrySizeLimit(file.Path) || !entries.TryAdd(file.Path, file))
                throw new InvalidDataException("Duplicate or oversized archive backup entry.");
        }
        if (!entries.Remove(GogArchiveManifest.FileName, out var central) ||
            DecodeManifest(central.Bytes, archiveId).Document is not { } manifest || manifest.Assignments.Length > BackupFileLimit)
            throw new InvalidDataException("The archive backup manifest is invalid.");
        if (entries.Remove(GogArchiveVolume.MarkerName, out var volumeMarker) != (volume != null) ||
            volumeMarker != null && !volumeMarker.Bytes.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(archiveId)))
            throw new InvalidDataException("The archived volume marker does not match the archive ID.");
        if (volume != null &&
            (volume.MountId.HasValue != (volume.BootId != null) ||
             volume.BootId != null && (!Guid.TryParseExact(volume.BootId, "N", out _) || volume.MountId == 0 || volume.FileSystem != null) ||
             volume.FileSystem is { } fs && (fs.Length != 33 || fs[16] != ':' || !IsHex(fs[..16], 16) ||
                !string.Equals(fs[17..], volume.Inode.ToString("X16"), StringComparison.Ordinal))))
            throw new InvalidDataException("The archived volume binding is invalid.");

        if (entries.Remove(SuppressionsFile, out var suppressionFile)) DecodeSuppressions(suppressionFile.Bytes, archiveId);
        else if (manifest.SuppressionsRequired) throw new InvalidDataException("Missing archived suppressions.");
        var assignments = manifest.Assignments.ToDictionary(entry => entry.ProductId, StringComparer.Ordinal);
        var installerBindings = new GogArchiveInstallerBindingIndex(manifest.Assignments);
        var scopes = manifest.Assignments.ToLookup(entry => entry.RelativePath, StringComparer.Ordinal);
        var bindings = new Dictionary<string, GogArchiveBackupBinding>(StringComparer.Ordinal);
        foreach (var (path, file) in entries)
        {
            ct.ThrowIfCancellationRequested();
            var (directory, name) = SplitBackupPath(path);
            if (!IsReceiptName(name))
                continue;
            var receipt = DecodePackage(file.Bytes, archiveId, directory, name).Receipt;
            if (receipt == null || receipt.Pending != null || !assignments.TryGetValue(receipt.Assignment.ProductId, out var assignment) ||
                !SameBinding(assignment, receipt.Assignment) ||
                !installerBindings.Includes(assignment, receipt.SourceDirectory, receipt.Files.Select(part => part.RelativePath)))
                throw new InvalidDataException("The package receipt does not match an archived assignment.");
            bindings.Add(path, new(directory, name, [assignment], receipt.SourceDirectory, receipt));
        }
        var packageCount = bindings.Count;
        var sourceScopes = bindings.Values.ToLookup(binding => binding.SourceDirectory, StringComparer.Ordinal);
        var historical = entries.Where(entry => !bindings.ContainsKey(entry.Key))
            .Select(entry => (entry.Key, entry.Value.Bytes, Parts: SplitBackupPath(entry.Key)))
            .ToLookup(entry => entry.Parts.Directory, StringComparer.Ordinal);
        foreach (var folder in historical)
        {
            ct.ThrowIfCancellationRequested();
            var relative = folder.Key;
            var scope = scopes[relative].Concat(sourceScopes[relative].SelectMany(binding => binding.Assignments)).ToList();
            var folderKey = TryReadFolderKey(relative);
            var parent = ParentOf(relative);
            if (folderKey is { } known && parent != "." && SplitBackupPath(parent).Name == VersionsDirectoryName &&
                assignments.TryGetValue(known.Product, out var registered) && registered.RelativePath == ParentOf(parent))
                scope.Add(registered);

            var markerKeys = new HashSet<PackageKey>();
            if (folderKey is { } anchored && scope.Any(assignment => assignment.ProductId == anchored.Product))
                markerKeys.Add(anchored);
            foreach (var (path, _, parts) in folder)
            {
                if (TryReadPackageKey(parts.Name, MarkerPrefix) is not { } marker)
                    continue;
                var matching = scope.Where(assignment => assignment.ProductId == marker.Product).Distinct().ToArray();
                if (matching.Length != 1)
                    throw new InvalidDataException("An archived historical marker has no matching product assignment.");
                markerKeys.Add(marker);
                bindings.Add(path, new(relative, parts.Name, matching, relative));
            }
            foreach (var (path, bytes, parts) in folder.Where(file => TryLegacyRevision(file.Parts.Name) != null))
            {
                var receipt = DecodeLegacy(bytes, TryLegacyRevision(parts.Name)!);
                var localBindings = sourceScopes[relative].Where(binding => binding.Receipt is
                    { Evidence: GogArchiveReceiptEvidence.LocalDownload } active &&
                    MatchesLocalPackage(active, receipt)).Take(2).ToArray();
                if (localBindings is [var local])
                {
                    bindings.Add(path, new(relative, parts.Name, local.Assignments, relative));
                    continue;
                }
                if (localBindings.Length > 1)
                    throw new InvalidDataException("A local payload receipt has several archive package bindings.");
                var matches = markerKeys.Where(key => LegacyMatches(key, folderKey, receipt)).ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException("An archived historical receipt has no unique package binding.");
                var matching = scope.Where(assignment => assignment.ProductId == matches[0].Product).Distinct().ToArray();
                if (matching.Length != 1)
                    throw new InvalidDataException("An archived historical receipt has no unique product assignment.");
                bindings.Add(path, new(relative, parts.Name, matching, relative));
            }
        }
        return new(new(status, archiveId, captured, manifest.Assignments.Length, packageCount,
            bindings.Count - packageCount, skipped), manifest, files, bindings, volume);
    }

    private static MetadataArchiveBackupStatus BackupVolumeStatus(GogArchiveManifestStatus status) => status switch
    {
        GogArchiveManifestStatus.VolumeMissing => MetadataArchiveBackupStatus.VolumeMissing,
        GogArchiveManifestStatus.VolumeDifferent => MetadataArchiveBackupStatus.VolumeDifferent,
        GogArchiveManifestStatus.Unconfirmed => MetadataArchiveBackupStatus.Unconfirmed,
        _ => MetadataArchiveBackupStatus.Failed
    };

    private static bool SameBinding(GogArchiveAssignment left, GogArchiveAssignment right) =>
        left.ProductId == right.ProductId && left.RelativePath == right.RelativePath && left.BaseProductId == right.BaseProductId;

    private static byte[] ReadStableMetadata(LinuxFileSystemHelper.DirectoryHandle directory, string name, int maximum,
        LinuxFileSystemHelper.FileStamp expected)
    {
        if (expected.Size < 0 || expected.Size > maximum)
            throw new InvalidDataException("The archive metadata exceeds its size limit.");
        using var stream = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, expected.Identity, out _);
        if (directory.ObserveOpenedFile(stream) != expected)
            throw new IOException("Archive metadata changed before it was read.");
        var bytes = new byte[(int)expected.Size];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1 || directory.ObserveOpenedFile(stream) != expected || directory.ObserveFile(name) != expected)
            throw new IOException("Archive metadata changed while it was read.");
        return bytes;
    }

    internal static int BackupEntrySizeLimit(string path)
    {
        if (path == GogArchiveManifest.FileName)
            return MaxManifestBytes;
        if (path == SuppressionsFile) return MaxSuppressionBytes;
        if (path == GogArchiveVolume.MarkerName)
            return GogArchiveVolume.MarkerSize;
        var (_, name) = SplitBackupPath(path);
        if (IsReceiptName(name) && IsHex(name[GogArchivePackageReceipt.Prefix.Length..^5], 64))
            return MaxReceiptBytes;
        if (TryLegacyRevision(name) != null)
            return MaxLegacyReceiptBytes;
        if (TryReadPackageKey(name, MarkerPrefix) != null)
            return 0;
        throw new InvalidDataException("Unexpected archived metadata entry.");
    }

    private static (string Directory, string Name) SplitBackupPath(string path)
    {
        var slash = path.LastIndexOf('/');
        var directory = slash < 0 ? "." : path[..slash];
        var name = path[(slash + 1)..];
        if (path.Length > 4096 || slash == 0 || !IsRelativeDirectory(directory) || path.StartsWith("./", StringComparison.Ordinal) ||
            name.Length == 0 || name.Contains('\\') || name.Any(char.IsControl))
            throw new InvalidDataException("Invalid relative archive metadata path.");
        return (directory, name);
    }

    private static string ParentOf(string path) => path.Contains('/') ? path[..path.LastIndexOf('/')] : ".";

    private static string? TryLegacyRevision(string name) => name.StartsWith(ReceiptPrefix, StringComparison.Ordinal) &&
        name.EndsWith(".json", StringComparison.Ordinal) && IsHex(name[ReceiptPrefix.Length..^5], 64)
        ? name[ReceiptPrefix.Length..^5] : null;

    private static GogInstallerPayload DecodeLegacy(byte[] bytes, string revision)
    {
        var receipt = JsonSerializer.Deserialize<GogInstallerPayload>(bytes, HistoricalJsonOptions);
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (receipt is not { Version: 1, Files.Length: > 0 } || receipt.PackageRevision != revision ||
            receipt.Files.Any(file => file == null || !IsReceiptPart(file.Name) || !names.Add(file.Name) ||
                file.Size <= 0 || !IsHex(file.Sha256, 64)))
            throw new InvalidDataException("Invalid historical archive receipt.");
        return receipt;
    }

    private static bool LegacyMatches(PackageKey key, PackageKey? folderKey, GogInstallerPayload receipt) =>
        key.Revision == receipt.PackageRevision || key == folderKey && key.Revision == receipt.Revision;

    private static bool MatchesLocalPackage(GogArchivePackageReceipt active, GogInstallerPayload receipt) =>
        active.PackageRevision == receipt.PackageRevision && active.PayloadRevision == receipt.Revision &&
        active.Files.Select(file => new GogInstallerPayload.FileDigest(file.RelativePath, file.Size, file.Sha256))
            .OrderBy(file => file.Name, StringComparer.Ordinal).SequenceEqual(receipt.Files.OrderBy(file => file.Name, StringComparer.Ordinal));

    private sealed class BackupBudget
    {
        private int _count;
        private long _bytes;
        private long _indexBytes = 1024;

        internal void Add(GogArchiveBackupFile file)
        {
            // Count the entry name in the budget as well as file bytes.
            var nameBytes = System.Text.Encoding.UTF8.GetByteCount(file.Path);
            _bytes += file.Bytes.Length + nameBytes * 2L + 160;
            // The archive index uses the default JSON encoder. Budget the actual
            // escaped path plus a conservative allowance for the digest and framing.
            _indexBytes += JsonEncodedText.Encode(file.Path).EncodedUtf8Bytes.Length + 160L;
            if (file.Path != GogArchiveVolume.MarkerName)
                _count++;
            if (_count > BackupFileLimit || _bytes > BackupBytesLimit || _indexBytes > MetadataBackupService.MaximumArchiveIndexBytes)
                throw new InvalidDataException("The archive metadata exceeds its backup limit.");
        }
    }
}
