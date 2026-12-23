using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveManifestStore
{
    private static GogArchiveEmergencyReview ReviewEmergencyRestore(Archive archive, GogArchiveBackupData backup,
        LinuxFileSystemHelper.FileStamp damaged, Dictionary<string, LinuxFileSystemHelper.EntryIdentity?> directories,
        CancellationToken ct)
    {
        if (backup.Info.Status != MetadataArchiveBackupStatus.Complete)
            return new(GogArchiveEmergencyState.IncompleteBackup);
        if (damaged.Size > MaxManifestBytes)
            return new(GogArchiveEmergencyState.ProtectedManifest);
        try
        {
            var original = ReadStableMetadata(archive.Directory, GogArchiveManifest.FileName, MaxManifestBytes, damaged);
            if (HasProtectedManifestHeader(original, archive.Id))
                return new(GogArchiveEmergencyState.ProtectedManifest);

            var previous = archive.Directory.ObserveFile(GogArchiveManifest.BackupName);
            if (ReadDocument(archive, GogArchiveManifest.BackupName).Status == GogArchiveManifestStatus.Ready)
                return new(GogArchiveEmergencyState.LocalBackupAvailable);
            if (archive.Directory.ObserveFile(GogArchiveManifest.BackupName) != previous)
                return new(GogArchiveEmergencyState.UnavailableEvidence);

            foreach (var path in backup.Manifest.Assignments.Select(assignment => assignment.RelativePath).Distinct(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (!directories.TryGetValue(path, out var identity))
                    directories.Add(path, identity = archive.FindDirectory(path));
                if (identity == null)
                    return new(GogArchiveEmergencyState.MissingDirectory);
            }
            if (Validate(archive, backup.Manifest) != GogArchiveManifestStatus.Ready)
                return new(GogArchiveEmergencyState.UnavailableEvidence);

            // This discovery runs only for an explicitly reviewed damaged manifest. The ordinary backup
            // and restore paths continue to use direct metadata lookups in the registered folders.
            var evidence = DiscoverPackages(archive, ct);
            if (evidence.Issues.Any(issue => issue.Problem is GogArchiveReceiptProblem.Unsafe or
                GogArchiveReceiptProblem.ForeignArchive or GogArchiveReceiptProblem.UnsupportedVersion))
                return new(GogArchiveEmergencyState.UnavailableEvidence);
            var saved = backup.Manifest.Assignments.ToDictionary(assignment => assignment.ProductId, StringComparer.Ordinal);
            var installerBindings = new GogArchiveInstallerBindingIndex(backup.Manifest.Assignments);
            var corroborated = new HashSet<string>(StringComparer.Ordinal);
            foreach (var receipt in evidence.Receipts)
            {
                if (!saved.TryGetValue(receipt.Assignment.ProductId, out var assignment) || !SameBinding(assignment, receipt.Assignment) ||
                    !installerBindings.Includes(assignment, receipt.SourceDirectory, receipt.Files.Select(file => file.RelativePath)))
                    return new(GogArchiveEmergencyState.ReceiptsConflict);
                corroborated.Add(assignment.ProductId);
            }
            if (corroborated.Count > 0 && corroborated.Count == saved.Count && backup.Manifest.IgnoredImports.IsDefaultOrEmpty)
                return new(GogArchiveEmergencyState.ReceiptsSufficient);
            return new(GogArchiveEmergencyState.Available, previous);
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException)
        {
            return new(GogArchiveEmergencyState.UnavailableEvidence);
        }
    }

    private GogArchiveRestoreResult RestoreDamagedManifest(Archive archive, GogArchiveRestorePlan reviewed, CancellationToken ct)
    {
        var published = false;
        string? quarantine = null;
        try
        {
            if (reviewed.Emergency is not { State: GogArchiveEmergencyState.Available } approval ||
                reviewed.ManifestStamp is not { } damaged || ReadDocument(archive, GogArchiveManifest.FileName).Status != GogArchiveManifestStatus.Damaged)
                return Result(GogArchiveRestoreStatus.Stale, GogArchiveRestoreOutcome.Skipped);
            var directories = new Dictionary<string, LinuxFileSystemHelper.EntryIdentity?>(StringComparer.Ordinal);
            var current = ReviewEmergencyRestore(archive, reviewed.Backup, damaged, directories, ct);
            if (current != approval || directories.Any(entry => entry.Value != reviewed.Directories.GetValueOrDefault(entry.Key)))
                return Result(GogArchiveRestoreStatus.Stale, GogArchiveRestoreOutcome.Skipped);

            var original = ReadStableMetadata(archive.Directory, GogArchiveManifest.FileName, MaxManifestBytes, damaged);
            var suppressionRequired = MergeBackupSuppressions(archive, reviewed.Backup, null);
            var replacement = suppressionRequired == reviewed.Backup.Manifest.SuppressionsRequired
                ? reviewed.Backup.Files.First(file => file.Path == GogArchiveManifest.FileName).Bytes
                : System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(reviewed.Backup.Manifest with { SuppressionsRequired = suppressionRequired }, JsonOptions);
            var preserved = GogArchiveManifest.FileName + ".corrupt-" + Guid.NewGuid().ToString("N");
            Write(archive, preserved, null, original, () => quarantine = preserved, VerifyTarget, archive.Directory);
            var preservedStamp = archive.Directory.ObserveFile(preserved);
            if (preservedStamp == null || !ReadStableMetadata(archive.Directory, preserved, MaxManifestBytes, preservedStamp.Value)
                .AsSpan().SequenceEqual(original))
                throw new IOException("The damaged manifest quarantine could not be verified.");

            Write(archive, GogArchiveManifest.FileName, damaged.Identity, replacement, () => published = true, () =>
            {
                VerifyTarget();
                if (archive.Directory.ObserveFile(preserved) != preservedStamp)
                    throw new IOException("The damaged manifest quarantine changed before publication.");
            });
            var after = archive.Directory.ObserveFile(GogArchiveManifest.FileName);
            if (after == null || !ReadStableMetadata(archive.Directory, GogArchiveManifest.FileName, MaxManifestBytes, after.Value)
                .AsSpan().SequenceEqual(replacement) || archive.Directory.ObserveFile(preserved) != preservedStamp)
                throw new IOException("The restored manifest or its quarantine changed after publication.");
            archive.VerifyLease();
            return Result(GogArchiveRestoreStatus.Finished, GogArchiveRestoreOutcome.Restored);

            void VerifyTarget()
            {
                ct.ThrowIfCancellationRequested();
                archive.VerifyLease();
                if (archive.Directory.ObserveFile(GogArchiveManifest.FileName) != damaged ||
                    archive.Directory.ObserveFile(GogArchiveManifest.BackupName) != approval.LocalBackupStamp ||
                    directories.Any(entry => archive.FindDirectory(entry.Key) != entry.Value) ||
                    Validate(archive, reviewed.Backup.Manifest) != GogArchiveManifestStatus.Ready)
                    throw new IOException("The archive or a restore destination changed before emergency publication.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Result(GogArchiveRestoreStatus.Cancelled, GogArchiveRestoreOutcome.Cancelled);
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException or EntryPointNotFoundException)
        {
            return Result(GogArchiveRestoreStatus.Failed, published ? GogArchiveRestoreOutcome.Uncertain : GogArchiveRestoreOutcome.Failed)
                with { StorageFailure = GogArchivePublication.StorageFailure(ex) };
        }

        GogArchiveRestoreResult Result(GogArchiveRestoreStatus status, GogArchiveRestoreOutcome outcome) =>
            new(status, [new(GogArchiveEmergencyReview.EntryKey, outcome)], quarantine);
    }

    private static bool HasProtectedManifestHeader(ReadOnlySpan<byte> original, string archiveId)
    {
        // Even when the tail of the document was truncated, a readable foreign ID or future schema
        // remains evidence that this is a protected manifest.
        var json = new Utf8JsonReader(original);
        try
        {
            while (json.Read())
            {
                if (json.TokenType != JsonTokenType.PropertyName || json.CurrentDepth != 1)
                    continue;
                if (json.ValueTextEquals("schemaVersion"u8) && json.Read() && json.TokenType == JsonTokenType.Number &&
                    (!json.TryGetInt32(out var schema) || schema != GogArchiveManifest.CurrentSchema))
                    return true;
                if (json.TokenType == JsonTokenType.PropertyName && json.ValueTextEquals("archiveId"u8) && json.Read() &&
                    json.TokenType == JsonTokenType.String && json.GetString() is { } actual &&
                    Guid.TryParseExact(actual, "N", out _) && actual != archiveId)
                    return true;
            }
        }
        catch (JsonException)
        {
            // A damaged tail does not erase any complete fields already examined.
        }
        return false;
    }
}
