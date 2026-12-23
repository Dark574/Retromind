using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal enum ItchStagingCleanupPhase { SharedStaging, InstallCandidate, LegacyTarget, LegacyStaging }

internal sealed partial class ItchInstallation
{
    private const string OwnerName = "owner.json";
    private static readonly string[] PackageFiles = ["package", "partial.json", "package.json"];
    private string WorkName => job.Id.ToString("N");
    private string MigrationName => $".prepare-{WorkName}";
    private string LegacyWorkName => $".download-{WorkName}";
    private string StagingPath => Path.Combine(dataRoot, "State", "Downloads", "Itch");
    private sealed record WorkOwner(Guid Job);

    internal async Task<StoreDirectoryDeletionHelper.DirectoryIdentity> OpenWorkAsync(
        StoreDirectoryDeletionHelper.DirectoryIdentity target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var staging = StoreDirectoryDeletionHelper.PrepareDirectory(StagingPath);
        // Make the destination reachable after a crash before relocating any legacy bytes.
        LinuxFileSystemHelper.FlushDirectory(Path.Combine(dataRoot, "State", "Downloads"));
        LinuxFileSystemHelper.FlushDirectory(Path.Combine(dataRoot, "State"));
        LinuxFileSystemHelper.FlushDirectory(dataRoot);
        staging.Verify();
        using var destination = new LinuxFileSystemHelper.DirectoryHandle(staging.Path, staging.Entry);
        RemovePreparation(staging, destination);
        var legacy = Plan.SharedStagingOnly ? null : TryOpenOwnedDirectory(target, LegacyWorkName, finishCleanup: true);
        if (TryOpenOwnedDirectory(staging, WorkName) is { } current)
        {
            // A completed migration remains authoritative even if cleanup was interrupted.
            if (legacy is { } old)
            {
                destination.Flush();
                ReleaseLegacy(target, old);
            }
            return current;
        }

        LinuxFileSystemHelper.FileStamp? legacyStamp = null;
        ItchLocalPackage? legacyPackage = null;
        ItchPackageTransfer.PartialIdentity? legacyPartial = null;
        if (legacy is { } source)
        {
            using var sourceParent = new LinuxFileSystemHelper.DirectoryHandle(target.Path, target.Entry);
            using var sourceDirectory = sourceParent.OpenChildDirectory(LegacyWorkName, source.Entry);
            DeleteCandidate(target, source);
            legacyStamp = sourceDirectory.ObserveFile("package");
            var length = legacyStamp?.Size;
            legacyPackage = ReadLegacyProof<ItchLocalPackage>(source, "package.json");
            if (legacyPackage is { } package && (package.Length != length || package.Length is <= 0 or > ItchPackageTransfer.MaxPackageBytes ||
                    !ItchPackageTransfer.IsValidHash(package.Sha256)))
                legacyPackage = null;
            if (legacyPackage?.LaunchTargets is { } hints && hints.Any(hint => hint?.IsSafe() != true))
                legacyPackage = legacyPackage with { LaunchTargets = null };
            legacyPartial = ReadLegacyProof<ItchPackageTransfer.PartialIdentity>(source, "partial.json");
            if (legacyPartial is { } partial && (length is not > 0 || length > partial.Length || partial.Length > ItchPackageTransfer.MaxPackageBytes ||
                    !ItchPackageTransfer.IsValidHash(partial.Resource) || !ItchPackageTransfer.IsValidHash(partial.Validator)))
                legacyPartial = null;
            var knownFiles = sourceDirectory.EnumerateNames().All(IsWorkFile) &&
                HasCanonicalRecord(sourceDirectory, OwnerName, new WorkOwner(job.Id)) &&
                HasCanonicalRecord(sourceDirectory, "package.json", legacyPackage) &&
                HasCanonicalRecord(sourceDirectory, "partial.json", legacyPartial);
            if (knownFiles && target.Entry.MountId == staging.Entry.MountId)
            {
                target.Verify();
                staging.Verify();
                ct.ThrowIfCancellationRequested();
                if (sourceDirectory.ObserveFile("package") != legacyStamp)
                    throw new ItchException(ItchFailure.Storage);
                sourceParent.PublishNewDirectory(LegacyWorkName, source.Entry, WorkName, destination);
                destination.Flush();
                sourceParent.Flush();
                return TryOpenOwnedDirectory(staging, WorkName) ?? throw new ItchException(ItchFailure.Storage);
            }
        }

        using var preparedHandle = destination.CreateChildDirectory(MigrationName);
        var prepared = new StoreDirectoryDeletionHelper.DirectoryIdentity(Path.Combine(staging.Path, MigrationName), preparedHandle.Identity);
        var published = false;
        try
        {
            using (var marker = preparedHandle.OpenRegularFile(OwnerName, FileMode.CreateNew, FileAccess.Write, null, out _))
            {
                JsonSerializer.Serialize(marker, new WorkOwner(job.Id));
                marker.Flush(flushToDisk: true);
            }
            if (legacy is { } old)
            {
                await CopyLegacyAsync(old, prepared, preparedHandle, legacyStamp, ct).ConfigureAwait(false);
                if (legacyPackage != null)
                    ItchPackageTransfer.WriteRecord(prepared, Path.Combine(prepared.Path, "package.json"), legacyPackage, ItchPackageTransfer.MaxPackageRecordBytes);
                if (legacyPartial != null)
                    ItchPackageTransfer.WriteRecord(prepared, Path.Combine(prepared.Path, "partial.json"), legacyPartial);
            }
            ct.ThrowIfCancellationRequested();
            preparedHandle.Flush();
            staging.Verify();
            destination.PublishNewDirectory(MigrationName, prepared.Entry, WorkName);
            published = true;
            destination.Flush();
        }
        finally
        {
            if (!published)
                RemovePreparation(staging, destination);
        }

        if (legacy is { } copied)
            ReleaseLegacy(target, copied);
        return TryOpenOwnedDirectory(staging, WorkName) ?? throw new ItchException(ItchFailure.Storage);
    }

    private static T? ReadLegacyProof<T>(StoreDirectoryDeletionHelper.DirectoryIdentity directory, string name) where T : class
    {
        try { return ItchPackageTransfer.ReadRecord<T>(directory, Path.Combine(directory.Path, name), name == "package.json" ? ItchPackageTransfer.MaxPackageRecordBytes : 16384); }
        catch (ItchException exception) when (exception.Failure == ItchFailure.Storage) { return null; }
    }

    private static bool HasCanonicalRecord<T>(LinuxFileSystemHelper.DirectoryHandle source, string name, T? expected) where T : class
    {
        var entry = source.ReadRegularFile(name);
        if (expected == null || entry == null)
            return expected == null && entry == null;
        using var file = source.OpenRegularFile(name, FileMode.Open, FileAccess.Read, entry, out _);
        if (file.Length > 16384)
            return false;
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return JsonSerializer.SerializeToUtf8Bytes(expected).AsSpan().SequenceEqual(bytes) ||
            expected is ItchLocalPackage { LaunchTargets: null } package &&
            JsonSerializer.SerializeToUtf8Bytes(new { package.Length, package.Sha256, package.LaunchTargets }).AsSpan().SequenceEqual(bytes);
    }

    private static async Task CopyLegacyAsync(StoreDirectoryDeletionHelper.DirectoryIdentity old,
        StoreDirectoryDeletionHelper.DirectoryIdentity prepared, LinuxFileSystemHelper.DirectoryHandle destination,
        LinuxFileSystemHelper.FileStamp? package, CancellationToken ct)
    {
        using var source = new LinuxFileSystemHelper.DirectoryHandle(old.Path, old.Entry);
        if (source.ObserveFile("package") != package)
            throw new ItchException(ItchFailure.Storage);
        if (package == null)
            return;
        if (package.Value.Size > ItchPackageTransfer.MaxPackageBytes)
            throw new ItchException(ItchFailure.InvalidPackage);
        if (!StoreDiskSpaceHelper.TryGetAvailableBytes(prepared.Path, out var free) ||
            free - StoreDiskSpaceHelper.FreeSpaceReserveBytes < package.Value.Size)
            throw new ItchException(ItchFailure.InsufficientDownloadSpace);

        using var input = source.OpenRegularFile("package", FileMode.Open, FileAccess.Read, package.Value.Identity, out _);
        using var output = destination.OpenRegularFile("package", FileMode.CreateNew, FileAccess.Write, null, out _);
        var buffer = new byte[128 * 1024];
        for (var remaining = package.Value.Size; remaining > 0;)
        {
            var count = (int)Math.Min(remaining, buffer.Length);
            await input.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            remaining -= count;
        }
        if (source.ObserveOpenedFile(input) != package || source.ObserveFile("package") != package)
            throw new ItchException(ItchFailure.Storage);
        output.Flush(flushToDisk: true);
        old.Verify();
    }

    internal void ReleaseStaging() => ReleaseStaging(null);

    internal void ReleaseStaging(Action<ItchStagingCleanupPhase>? phaseChanged)
    {
        if (!job.HasItchStagingCleanup)
            throw new InvalidOperationException("Only settled itch.io jobs can release their staged packages.");
        phaseChanged?.Invoke(ItchStagingCleanupPhase.SharedStaging);
        var staging = LinuxFileSystemHelper.ReadEntryIdentity(StagingPath) == null
            ? (StoreDirectoryDeletionHelper.DirectoryIdentity?)null : StoreDirectoryDeletionHelper.CaptureDirectory(StagingPath);
        if (staging is { } local)
        {
            using var parent = new LinuxFileSystemHelper.DirectoryHandle(local.Path, local.Entry);
            RemovePreparation(local, parent);
            if (TryOpenOwnedDirectory(local, WorkName, finishCleanup: true) is { } work)
            {
                // Release the package even if a candidate on an external medium still needs cleanup.
                DeleteWorkFiles(work, PackageFiles);
                if (Plan.Replacement != null && ReadExchange(work) != null)
                {
                    phaseChanged?.Invoke(ItchStagingCleanupPhase.InstallCandidate);
                    KeepOrReleaseExchangedTree(Target(), work, committedCleanup: true);
                }
                if (StoreDirectoryDeletionHelper.ReadRegularChild(work, Path.Combine(work.Path, "candidate.json"), true) != null)
                {
                    phaseChanged?.Invoke(ItchStagingCleanupPhase.InstallCandidate);
                    DeleteCandidate(Target(), work);
                }
                phaseChanged?.Invoke(ItchStagingCleanupPhase.SharedStaging);
                if (Plan.Replacement != null)
                    DeleteWorkFiles(work, [RetiredName]);
                if (!RemoveWorkDirectory(local, work))
                    throw new ItchException(ItchFailure.TargetOccupied);
            }
            parent.Flush();
            local.Verify();
        }
        else
        {
            // Absence must be observed below the accessible managed data root,
            // rather than inferred from a missing or linked ancestor.
            var root = StoreDirectoryDeletionHelper.CaptureDirectory(dataRoot);
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, StagingPath);
            if (LinuxFileSystemHelper.ReadEntryIdentity(StagingPath) != null)
                throw new ItchException(ItchFailure.Storage);
        }
        if (!Plan.SharedStagingOnly)
        {
            phaseChanged?.Invoke(ItchStagingCleanupPhase.LegacyTarget);
            StoreDirectoryDeletionHelper.DirectoryIdentity target;
            try { target = Target(); }
            catch (ItchException exception) when (exception.Failure == ItchFailure.TargetUnavailable)
            {
                if (MissingDefaultLegacyTargetIsConfirmed()) return;
                throw;
            }
            phaseChanged?.Invoke(ItchStagingCleanupPhase.LegacyStaging);
            if (TryOpenOwnedDirectory(target, LegacyWorkName, finishCleanup: true) is { } legacy)
            {
                if (!ReleaseLegacy(target, legacy))
                    throw new ItchException(ItchFailure.TargetOccupied);
            }
            LinuxFileSystemHelper.FlushDirectory(target.Path);
            target.Verify();
        }
    }

    // Historical plans without an explicit path used the managed Library/itchio
    // parent on the data volume. If that entry no longer exists on that same
    // volume, and shared work has been settled, there is nothing at the original
    // location to release. Custom paths and replaced/linked roots remain protected.
    private bool MissingDefaultLegacyTargetIsConfirmed()
    {
        if (Plan.InstallPath != null)
            return false;
        var root = StoreDirectoryDeletionHelper.CaptureDirectory(dataRoot);
        var library = StoreDirectoryDeletionHelper.CaptureDirectory(Path.Combine(root.Path, "Library"));
        if (library.Entry.MountId != root.Entry.MountId || library.Entry.DeviceMajor != Plan.DeviceMajor ||
            library.Entry.DeviceMinor != Plan.DeviceMinor)
            return false;
        using var parent = new LinuxFileSystemHelper.DirectoryHandle(library.Path, library.Entry);
        if (parent.ReadEntry("itchio", out _) != null)
            return false;
        parent.Flush();
        library.Verify();
        root.Verify();
        return parent.ReadEntry("itchio", out _) == null;
    }

    private bool ReleaseLegacy(StoreDirectoryDeletionHelper.DirectoryIdentity target, StoreDirectoryDeletionHelper.DirectoryIdentity legacy)
    {
        DeleteCandidate(target, legacy);
        DeleteWorkFiles(legacy, PackageFiles);
        return RemoveWorkDirectory(target, legacy);
    }

    private StoreDirectoryDeletionHelper.DirectoryIdentity? TryOpenOwnedDirectory(
        StoreDirectoryDeletionHelper.DirectoryIdentity root, string name, bool finishCleanup = false)
    {
        var path = Path.Combine(root.Path, name);
        root.Verify();
        if (LinuxFileSystemHelper.ReadEntryIdentity(path) == null)
            return null;
        StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, path);
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(path);
        if (ItchPackageTransfer.ReadRecord<WorkOwner>(directory, Path.Combine(path, OwnerName))?.Job == job.Id)
            return directory;
        if (finishCleanup)
        {
            using var parent = new LinuxFileSystemHelper.DirectoryHandle(root.Path, root.Entry);
            using var child = parent.OpenChildDirectory(name, directory.Entry);
            if (!child.EnumerateNames().Any())
            {
                parent.RemoveEmptyChildDirectory(name, directory.Entry);
                parent.Flush();
                if (parent.ReadEntry(name, out _) != null)
                    throw new ItchException(ItchFailure.TargetOccupied);
                return null;
            }
        }
        throw new ItchException(ItchFailure.TargetOccupied);
    }

    private void RemovePreparation(StoreDirectoryDeletionHelper.DirectoryIdentity staging, LinuxFileSystemHelper.DirectoryHandle parent)
    {
        if (parent.ReadEntry(MigrationName, out _) is not { } entry)
            return;
        using var handle = parent.OpenChildDirectory(MigrationName, entry);
        var prepared = new StoreDirectoryDeletionHelper.DirectoryIdentity(Path.Combine(staging.Path, MigrationName), entry);
        var contents = handle.EnumerateNames().Take(2).ToArray();
        var owner = ReadLegacyProof<WorkOwner>(prepared, OwnerName);
        if (owner?.Job == job.Id && handle.EnumerateNames().All(name => IsWorkFile(name) || IsTemporaryRecord(name)))
        {
            DeleteWorkFiles(prepared, PackageFiles);
            if (!RemoveWorkDirectory(staging, prepared))
                throw new ItchException(ItchFailure.TargetOccupied);
        }
        else if (owner == null && (contents.Length == 0 || contents is [OwnerName]))
        {
            // No package bytes can be written before the ownership record is flushed.
            if (handle.ReadRegularFile(OwnerName) is { } incomplete)
                handle.RemoveTemporary(OwnerName, incomplete);
            parent.RemoveEmptyChildDirectory(MigrationName, entry);
        }
        else
            throw new ItchException(ItchFailure.TargetOccupied);
        parent.Flush();
        if (parent.ReadEntry(MigrationName, out _) != null)
            throw new ItchException(ItchFailure.TargetOccupied);
    }

    private static bool IsWorkFile(string name) => name is OwnerName or "candidate.json" || PackageFiles.Contains(name, StringComparer.Ordinal);

    private static bool IsTemporaryRecord(string name) => name.Length == 47 &&
        name.StartsWith(".retromind-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(11, 32), "N", out _);

    private static bool RemoveWorkDirectory(StoreDirectoryDeletionHelper.DirectoryIdentity parent,
        StoreDirectoryDeletionHelper.DirectoryIdentity work)
    {
        using var handle = new LinuxFileSystemHelper.DirectoryHandle(work.Path, work.Entry);
        foreach (var name in handle.EnumerateNames().Where(IsTemporaryRecord))
            if (handle.ReadRegularFile(name) is { } temporary)
                handle.RemoveTemporary(name, temporary);
        // The marker is the last file removed so interrupted cleanup can resume safely.
        if (handle.EnumerateNames().Any(name => name != OwnerName))
            return false;
        handle.Flush();
        if (handle.ReadRegularFile(OwnerName) is { } marker)
            handle.RemoveTemporary(OwnerName, marker);
        using var root = new LinuxFileSystemHelper.DirectoryHandle(parent.Path, parent.Entry);
        root.RemoveEmptyChildDirectory(Path.GetFileName(work.Path), work.Entry);
        root.Flush();
        return root.ReadEntry(Path.GetFileName(work.Path), out _) == null;
    }

    private static void DeleteWorkFiles(StoreDirectoryDeletionHelper.DirectoryIdentity work, IEnumerable<string> names)
    {
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(work.Path, work.Entry);
        foreach (var name in names)
            if (directory.ReadRegularFile(name) is { } entry)
                directory.RemoveTemporary(name, entry);
        directory.Flush();
    }
}
