using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

/// <summary>
/// Publishes verified installer files into a shared archive folder for a game and its DLCs.
/// Staging is the only destination for downloads, resume files and installer work files.
/// </summary>
internal static class GogInstallerArchive
{
    private const string FlatPackageMarkerPrefix = ".retromind-gog-";
    private const string VersionsDirectoryName = "Versions";

    internal static string DefaultRoot => Path.Combine(AppPaths.DataRoot, "GogOfflineInstallers");
    internal static string QueueRoot => Path.Combine(AppPaths.DataRoot, "State", "Downloads", "Gog");

    internal static string GetPackageDirectory(DownloadSettings settings, GogInstallerPackage package,
        string? baseGameId = null, string? gameTitle = null)
    {
        var root = GetArchiveRoot(settings);
        var id = GetGameDirectoryName(package with { GameId = baseGameId ?? package.GameId });
        var suffix = " (" + id + ")";
        // Keep using the same archive after the library title is edited.
        var existing = Directory.Exists(root)
            ? Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal)
                .FirstOrDefault(path => Path.GetFileName(path).EndsWith(suffix, StringComparison.Ordinal))
            : null;
        var directory = existing ?? Path.Combine(root,
            PrefixPathHelper.SanitizePrefixFolderName(gameTitle ?? package.InstallerName) + suffix);
        EnsureSafeDirectory(directory);
        return directory;
    }

    internal static string GetLegacyPackageDirectory(DownloadSettings settings, GogInstallerPackage package) =>
        Path.Combine(GetArchiveRoot(settings), GetGameDirectoryName(package),
            GetPlatformName(package.Platform), GetLegacyRevision(package));

    internal static string GetConflictDirectory(string gameDirectory, GogInstallerPackage package, string? revision = null) =>
        Path.Combine(gameDirectory, VersionsDirectoryName,
            $"{PrefixPathHelper.SanitizePrefixFolderName(GogInstallerFingerprint.NormalizeVersion(package.Version))} ({GetPackageKey(package, revision)})");

    internal static bool HasFlatPackageMarker(string directory, GogInstallerPackage package, string? revision = null)
    {
        var marker = Path.Combine(directory, FlatPackageMarkerPrefix + GetPackageKey(package, revision));
        return EnsureSafeFile(marker) != null;
    }

    internal static async Task<bool> HasQueuedLegacyInstallerAsync(DownloadSettings settings, GogArchiveVolume volume,
        string productId, string title, GogInstallPlatform platform, string revision, string payloadRevision)
    {
        var product = new GogInstallerPackage(productId, platform, title, string.Empty, []);
        var gameDirectory = GetPackageDirectory(settings, product);
        var versions = Path.Combine(gameDirectory, VersionsDirectoryName);
        volume.VerifyPath(gameDirectory);
        volume.VerifyPath(versions);
        var packageSuffix = $" ({GetPackageKey(product, revision)})";
        var payloadSuffix = $" ({GetPackageKey(product, payloadRevision)})";
        var candidates = Directory.Exists(versions)
            ? Directory.EnumerateDirectories(versions).Where(path => path.EndsWith(packageSuffix, StringComparison.Ordinal) ||
                path.EndsWith(payloadSuffix, StringComparison.Ordinal))
            : [];
        using var fallback = volume.ArchiveId == null ? null :
            new GogArchiveManifestStore.LegacyArchiveLookup(volume, CancellationToken.None);
        foreach (var candidate in candidates.Prepend(gameDirectory))
        {
            volume.VerifyPath(candidate);
            if (LinuxFileSystemHelper.ReadEntryIdentity(candidate) is not { IsDirectory: true } identity)
                continue;
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(candidate, identity);
            if (revision == payloadRevision)
            {
                if ((candidate != gameDirectory || HasFlatPackageMarker(candidate, product, revision)) &&
                    directory.EnumerateNames().Any(name =>
                        (Path.GetExtension(name).ToLowerInvariant() is ".exe" or ".sh" or ".run") &&
                        fallback?.IsProtected(candidate, [name]) != true &&
                        directory.ObserveFile(name) is { Size: > 0 }))
                    return true;
                continue;
            }

            var name = Path.GetFileName(GogInstallerPayload.ReceiptPath(candidate, revision));
            if (directory.ReadRegularFile(name) is not { } entry)
                continue;
            using var stream = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, entry, out _);
            var receipt = await GogInstallerPayload.ReadAsync(stream, CancellationToken.None).ConfigureAwait(false);
            if (receipt is { Version: 1, Files.Length: > 0 } && receipt.PackageRevision == revision &&
                fallback?.IsProtected(candidate, receipt.Files.Where(file => file != null).Select(file => file.Name).ToArray()) != true &&
                receipt.Revision == payloadRevision && receipt.Files.All(file => file != null &&
                    directory.ObserveFile(file.Name) is { } part && part.Size == file.Size))
                return true;
        }
        return false;
    }

    internal static string GetFlatPackageMarker(string directory, GogInstallerPackage package) =>
        Path.Combine(directory, FlatPackageMarkerPrefix + GetPackageKey(package));

    private static string GetPackageKey(GogInstallerPackage package, string? revision = null) =>
        $"{GetGameDirectoryName(package)}-{GetPlatformName(package.Platform)}-{revision ?? GetRevision(package)}";

    internal static string GetArchiveRoot(DownloadSettings settings)
    {
        var root = string.IsNullOrWhiteSpace(settings.EffectiveGogArchiveDirectory)
            ? DefaultRoot
            : AppPaths.ResolveDataPath(settings.EffectiveGogArchiveDirectory);
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (StoreInstallPathSafety.IsDangerousInstallPath(normalized) ||
            Overlaps(normalized, Path.Combine(AppPaths.DataRoot, "State")) ||
            Overlaps(normalized, AppPaths.LibraryRoot) ||
            normalized.Split(Path.DirectorySeparatorChar).Contains(".retromind-gog-installers", StringComparer.Ordinal))
            throw new IOException("The installer archive requires a separate, safe directory.");

        EnsureSafeDirectory(normalized);
        return normalized;
    }

    internal static void EnsureSeparateFromInstallation(string archiveDirectory, string? installPath)
    {
        if (installPath != null && Overlaps(archiveDirectory, installPath))
            throw new IOException("The installer archive overlaps the game installation.");
    }

    internal static string GetStagingDirectory(GogInstallerPackage package, Guid? job = null, int recoveryAttempt = 0) =>
        GogInterruptedStaging.PathForAttempt(Path.Combine(QueueRoot,
            GetGameDirectoryName(package), GetPlatformName(package.Platform), GetRevision(package)), job, recoveryAttempt);

    internal static string? GetKnownStagingDirectory(DownloadJob job) =>
        job is { Store: DownloadStore.Gog, StoreGameId: { Length: > 0 } id,
            Platform: "windows" or "linux", Revision.Length: 64 } && job.Revision.All(Uri.IsHexDigit)
            ? GetQueuedStagingDirectory(id, job.Platform!, job.Revision, job.Id, job.GogRecoveryAttempt)
            : null;

    internal static string GetQueuedStagingDirectory(string id, string platform, string revision, Guid job, int recoveryAttempt) =>
        GogInterruptedStaging.PathForAttempt(Path.Combine(QueueRoot, GetGameDirectoryName(id), platform, revision), job, recoveryAttempt);

    internal static GogStagingCleanup DeleteQueuedStagingBestEffort(GogInstallerPackage package, Guid? evidenceId = null,
        Guid? job = null, int recoveryAttempt = 0) =>
        GogStagingCleanup.RemoveDirectory(GetStagingDirectory(package, job, recoveryAttempt), package, evidenceId, queueJobId: job);

    internal static string GetRevision(GogInstallerPackage package) =>
        GetRevision(package.Version, GogInstallerFingerprint.BuildSignature(package));

    internal static string GetLegacyRevision(GogInstallerPackage package) =>
        GetRevision(package.Version, GogInstallerFingerprint.BuildLegacySignature(package));

    internal static string GetRevision(string? version, string? signature) =>
        Hash(GogInstallerFingerprint.NormalizeVersion(version) + "\n" + signature);

    internal static string GetPlatformName(GogInstallPlatform platform) =>
        platform == GogInstallPlatform.Windows ? "windows" : "linux";

    internal static string[] GetSafeFileNames(GogInstallerPackage package)
    {
        var names = package.Files.Select(file => GogInstallerStagingPathHelper.SanitizeFileName(file.FileName)).ToArray();
        if (names.Length == 0 || names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            names.Intersect(names.Select(name => name + ".part"), StringComparer.Ordinal).Any() ||
            names.Any(name => name is "." or ".." or "retromind-install.log" ||
                              name.StartsWith(FlatPackageMarkerPrefix, StringComparison.OrdinalIgnoreCase) ||
                              name.EndsWith(".part.identity", StringComparison.OrdinalIgnoreCase) ||
                              name.Equals(VersionsDirectoryName, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The installer package has unsafe or conflicting file names.");
        return names;
    }

    private sealed record ArchiveDestination(string Path, LinuxFileSystemHelper.EntryIdentity? Identity, IReadOnlyList<string> Missing,
        Dictionary<string, LinuxFileSystemHelper.FileStamp> Verified);

    internal static async Task<string> PublishAsync(string directory, GogInstallerPackage package,
        GogDownloadedInstallerPackage downloaded, CancellationToken ct, GogArchiveVolume? volume = null,
        Action<GogArchivePublicationStep, string>? checkpoint = null, Action<GogStagingArchiveProof>? confirmed = null)
    {
        var names = GetSafeFileNames(package);
        if (!names.Order(StringComparer.Ordinal).SequenceEqual(
                downloaded.DownloadedFiles.Select(Path.GetFileName).Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new IOException("The downloaded files do not match the installer package.");

        VerifyArchiveDirectory(directory);
        var conflict = GetConflictDirectory(directory, package);
        VerifyArchiveDirectory(conflict);
        var destination = Directory.Exists(conflict) ? await InspectAsync(conflict).ConfigureAwait(false)
            : await InspectAsync(directory).ConfigureAwait(false) ?? await InspectAsync(conflict).ConfigureAwait(false);
        if (destination == null && downloaded.LocalPayload is { } alternative)
            destination = await InspectAsync(GetConflictDirectory(directory, package, alternative.Revision)).ConfigureAwait(false);
        if (destination == null)
            throw new IOException("An existing archive for this installer revision has different files.");

        var finalPath = destination.Path;
        var parent = Path.GetDirectoryName(finalPath)!;
        VerifyArchiveDirectory(parent);
        Directory.CreateDirectory(parent);
        var parentIdentity = StoreDirectoryDeletionHelper.CaptureDirectory(parent);
        using var parentHandle = new LinuxFileSystemHelper.DirectoryHandle(parent, parentIdentity.Entry);
        GogArchivePublication.RequirePersistentFileSystem(parentHandle);
        var finalName = Path.GetFileName(finalPath);
        var existingDirectory = parentHandle.ReadEntry(finalName, out _);
        if (existingDirectory != destination.Identity)
            throw new IOException("The installer archive directory changed before publication.");
        var temporaryName = ".incoming-" + Guid.NewGuid().ToString("N");
        var temporaryPath = Path.Combine(parent, temporaryName);
        using var temporary = destination.Missing.Count > 0 ? parentHandle.CreateChildDirectory(temporaryName) : null;
        var pendingFiles = new Dictionary<string, LinuxFileSystemHelper.FileStamp>(StringComparer.Ordinal);
        try
        {
            if (temporary != null)
            {
                var totalBytes = destination.Missing.Aggregate(0L,
                    (total, path) => StoreDiskSpaceHelper.SaturatingAdd(total, new FileInfo(path).Length));
                GogInstallSpaceService.EnsureDownloadCanFit(Path.Combine(finalPath, "installer"), totalBytes);
                foreach (var source in destination.Missing)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(source);
                    var file = package.Files[Array.IndexOf(names, name)];
                    var receipt = downloaded.LocalPayload?.Files.Single(entry => entry.Name == name);
                    checkpoint?.Invoke(GogArchivePublicationStep.CopyFile, Path.Combine(finalPath, name));
                    await CopyFileAsync(source, Path.Combine(temporaryPath, name), ct, verify: candidate => receipt != null
                        ? GogInstallerPayload.MatchesFileAsync(candidate, receipt, ct)
                        : GogInstallService.IsDownloadedFileValidAsync(candidate, file.ExpectedSize, file.Checksum?.Md5, ct),
                        volume: volume, flush: output => GogArchivePublication.FlushFile(output, Path.Combine(finalPath, name), checkpoint))
                        .ConfigureAwait(false);
                    pendingFiles.Add(name, temporary.ObserveFile(name) ?? throw new IOException("An installer part disappeared."));
                }
            }

            ct.ThrowIfCancellationRequested();
            parentIdentity.Verify();
            VerifyArchiveDirectory(finalPath);
            if (parentHandle.ReadEntry(finalName, out _) != existingDirectory)
                throw new IOException("The installer archive directory changed during publication.");
            if (existingDirectory == null && finalPath != directory && temporary != null)
            {
                parentHandle.PublishNewDirectory(temporaryName, temporary.Identity, finalName);
                existingDirectory = temporary.Identity;
                foreach (var part in pendingFiles)
                    checkpoint?.Invoke(GogArchivePublicationStep.PartPublished, Path.Combine(finalPath, part.Key));
            }

            using var final = existingDirectory is { } identity
                ? parentHandle.OpenChildDirectory(finalName, identity) : parentHandle.CreateChildDirectory(finalName);
            foreach (var (name, stamp) in pendingFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (temporary!.ObserveFile(name) != stamp)
                    throw new IOException("A staged archive part changed during publication.");
                if (final.Identity != temporary.Identity)
                {
                    temporary.MoveEntryTo(name, final, name);
                    checkpoint?.Invoke(GogArchivePublicationStep.PartPublished, Path.Combine(finalPath, name));
                }
                var published = final.ObserveFile(name) ?? throw new IOException("A published archive part disappeared.");
                if (published.Identity != stamp.Identity || published.Size != stamp.Size ||
                    published.WriteSeconds != stamp.WriteSeconds || published.WriteNanoseconds != stamp.WriteNanoseconds)
                    throw new IOException("A published archive part changed.");
                destination.Verified.Add(name, published);
            }

            ConfirmFiles(finalPath, final, destination.Verified, checkpoint, ct, pendingFiles.Keys);
            // The archive metadata must only be published after all names in the package are durable.
            GogArchivePublication.FlushDirectories(finalPath, final.Identity, ct, checkpoint, volume);
            if (finalPath == directory)
                PublishMetadata(Path.GetFileName(GetFlatPackageMarker(directory, package)), []);
            if (downloaded.LocalPayload is { } payload)
                PublishMetadata(Path.GetFileName(GogInstallerPayload.ReceiptPath(finalPath, payload.PackageRevision)),
                    JsonSerializer.SerializeToUtf8Bytes(payload));

            GogArchivePublication.FlushDirectories(finalPath, final.Identity, ct, checkpoint, volume);
            CheckFiles(final, destination.Verified, ct);
            confirmed?.Invoke(new(finalPath, final.Identity, GetRevision(package),
                downloaded.LocalPayload?.Revision ?? GetRevision(package), destination.Verified, volume));
            checkpoint?.Invoke(GogArchivePublicationStep.Durable, finalPath);
            return finalPath;

            void PublishMetadata(string name, byte[] bytes)
            {
                ct.ThrowIfCancellationRequested();
                if (final.ObserveFile(name) is { } previous)
                {
                    using var existing = final.OpenRegularFile(name, FileMode.Open, FileAccess.Read, previous.Identity, out _);
                    var actual = new byte[bytes.Length];
                    if (existing.Length != bytes.Length)
                        throw new IOException("An archive metadata file belongs to a different package.");
                    existing.ReadExactly(actual);
                    if (!actual.AsSpan().SequenceEqual(bytes) || final.ObserveOpenedFile(existing) != previous)
                        throw new IOException("An archive metadata file belongs to a different package.");
                    GogArchivePublication.FlushFile(existing, Path.Combine(finalPath, name), checkpoint);
                    destination.Verified.Add(name, previous);
                    return;
                }

                var pending = ".retromind-" + Guid.NewGuid().ToString("N") + ".tmp";
                LinuxFileSystemHelper.EntryIdentity? created = null;
                try
                {
                    using (var stream = final.OpenRegularFile(pending, FileMode.CreateNew, FileAccess.Write, null, out var opened))
                    {
                        created = opened;
                        stream.Write(bytes);
                        GogArchivePublication.FlushFile(stream, Path.Combine(finalPath, name), checkpoint);
                    }
                    if (final.ReadEntry(pending, out _) != created)
                        throw new IOException("The temporary archive metadata changed.");
                    final.MoveEntryTo(pending, final, name);
                    if (final.ObserveFile(name) is not { } published || published.Identity != created || published.Size != bytes.Length)
                        throw new IOException("The archive metadata changed during publication.");
                    destination.Verified.Add(name, published);
                    checkpoint?.Invoke(GogArchivePublicationStep.MetadataPublished, Path.Combine(finalPath, name));
                }
                finally
                {
                    try
                    {
                        if (created is { } identity && final.ReadEntry(pending, out _) == identity)
                            final.RemoveTemporary(pending, identity);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        finally
        {
            try
            {
                if (temporary != null && parentHandle.ReadEntry(temporaryName, out _) == temporary.Identity)
                {
                    foreach (var (name, stamp) in pendingFiles)
                        if (temporary.ReadEntry(name, out _) == stamp.Identity)
                            temporary.RemoveTemporary(name, stamp.Identity);
                    if (!temporary.EnumerateNames().Any())
                        parentHandle.RemoveEmptyChildDirectory(temporaryName, temporary.Identity);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        void VerifyArchiveDirectory(string path)
        {
            volume?.VerifyPath(path);
            EnsureSafeDirectory(path);
        }

        async Task<ArchiveDestination?> InspectAsync(string candidate)
        {
            VerifyArchiveDirectory(candidate);
            var missing = new List<string>();
            var verified = new Dictionary<string, LinuxFileSystemHelper.FileStamp>(StringComparer.Ordinal);
            if (LinuxFileSystemHelper.ReadEntryIdentity(candidate) is not { } targetIdentity)
                return new(candidate, null, downloaded.DownloadedFiles, verified);
            using var target = new LinuxFileSystemHelper.DirectoryHandle(candidate, targetIdentity);
            foreach (var source in downloaded.DownloadedFiles)
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(source);
                if (target.ObserveFile(name) is not { } before)
                    missing.Add(source);
                else
                {
                    var path = Path.Combine(candidate, name);
                    var receipt = downloaded.LocalPayload?.Files.Single(entry => entry.Name == name);
                    var equal = receipt == null ? await FilesEqualAsync(source, path, ct).ConfigureAwait(false)
                        : await GogInstallerPayload.MatchesFileAsync(path, receipt, ct).ConfigureAwait(false);
                    if (target.ObserveFile(name) != before)
                        throw new IOException("The existing installer part changed during verification.");
                    if (!equal)
                        return null;
                    verified.Add(name, before);
                }
            }
            return new(candidate, target.Identity, missing, verified);
        }
    }

    internal static void ConfirmFiles(string path, LinuxFileSystemHelper.DirectoryHandle directory,
        IReadOnlyDictionary<string, LinuxFileSystemHelper.FileStamp> verified,
        Action<GogArchivePublicationStep, string>? checkpoint, CancellationToken ct, IEnumerable<string>? alreadySynced = null)
    {
        var synced = alreadySynced?.ToHashSet(StringComparer.Ordinal);
        foreach (var (name, expected) in verified)
        {
            ct.ThrowIfCancellationRequested();
            if (synced?.Contains(name) == true)
                continue;
            using var file = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, expected.Identity, out _);
            if (directory.ObserveOpenedFile(file) != expected)
                throw new IOException("An existing installer file changed before synchronization.");
            GogArchivePublication.FlushFile(file, Path.Combine(path, name), checkpoint);
        }
        CheckFiles(directory, verified, ct);
    }

    internal static void CheckFiles(LinuxFileSystemHelper.DirectoryHandle directory,
        IReadOnlyDictionary<string, LinuxFileSystemHelper.FileStamp> verified, CancellationToken ct)
    {
        foreach (var (name, expected) in verified)
        {
            ct.ThrowIfCancellationRequested();
            if (directory.ObserveFile(name) != expected)
                throw new IOException("A verified installer file changed during archive publication.");
        }
    }

    private static async Task<bool> FilesEqualAsync(string first, string second, CancellationToken ct)
    {
        EnsureSafeFile(first);
        EnsureSafeFile(second);
        if (new FileInfo(first).Length != new FileInfo(second).Length)
            return false;
        await using var input = OpenRead(first);
        await using var other = OpenRead(second);
        var hash = await SHA256.HashDataAsync(input, ct).ConfigureAwait(false);
        var otherHash = await SHA256.HashDataAsync(other, ct).ConfigureAwait(false);
        return hash.AsSpan().SequenceEqual(otherHash);
    }

    internal static async Task<LinuxFileSystemHelper.FileStamp?> CopyFileAsync(string source, string target, CancellationToken ct,
        bool allowReplace = false, Func<string, Task<bool>>? verify = null, GogArchiveVolume? volume = null,
        Action<FileStream>? flush = null,
        (StoreDirectoryDeletionHelper.DirectoryIdentity Path, LinuxFileSystemHelper.DirectoryHandle Directory,
            LinuxFileSystemHelper.FileStamp? Original)? stagingTarget = null, bool executable = false)
    {
        var parent = Path.GetDirectoryName(target)!;
        volume?.VerifyPath(parent);
        var original = EnsureSafeFile(target);
        if (original != null && !allowReplace)
            throw new IOException("The installer copy destination already exists.");
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".copy";
        LinuxFileSystemHelper.EntryIdentity? created = null;
        try
        {
            await using (var input = OpenRead(source))
            await using (var output = LinuxFileSystemHelper.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var opened))
            {
                created = opened;
                if (volume != null && opened.MountId != volume.MountId)
                    throw new GogArchiveVolumeException(DownloadReason.ArchiveVolumeDifferent);
                if (EnsureSafeFile(temporary) != opened)
                    throw new IOException("The temporary installer copy changed.");
                if (executable)
                    File.SetUnixFileMode(output.SafeFileHandle, GogInstallerExecutionService.PrivateExecutableMode);
                if (volume == null)
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                else
                    await CopyToVerifiedArchiveAsync(input, output, volume, parent, ct).ConfigureAwait(false);
                volume?.VerifyPath(parent);
                await output.FlushAsync(ct).ConfigureAwait(false);
                if (flush == null)
                    output.Flush(flushToDisk: true);
                else
                    flush(output);
            }
            var tempName = Path.GetFileName(temporary);
            var copied = stagingTarget?.Directory.ObserveFile(tempName);
            if (verify != null && !await verify(temporary).ConfigureAwait(false))
                throw new IOException("The copied installer could not be verified.");
            ct.ThrowIfCancellationRequested();
            volume?.VerifyPath(parent);
            if (created == null || EnsureSafeFile(temporary) != created || EnsureSafeFile(target) != original)
                throw new IOException("The installer copy source or destination changed.");
            if (stagingTarget is { } staging)
            {
                var name = Path.GetFileName(target);
                staging.Path.Verify();
                if (copied?.Identity != created || staging.Directory.ObserveFile(tempName) != copied ||
                    staging.Directory.ObserveFile(name) != staging.Original)
                    throw GogStagingEvidence.Protected();
                if (staging.Original is { } previous)
                    staging.Directory.Replace(tempName, created.Value, name, previous.Identity);
                else
                    staging.Directory.PublishNew(tempName, created.Value, name);
                var published = staging.Directory.ObserveFile(name);
                if (published?.Identity != created || published?.Size != copied?.Size ||
                    published?.WriteSeconds != copied?.WriteSeconds || published?.WriteNanoseconds != copied?.WriteNanoseconds)
                    throw GogStagingEvidence.Protected();
                return published;
            }
            File.Move(temporary, target, overwrite: allowReplace);
            return null;
        }
        finally
        {
            try
            {
                if (created is { } entry && stagingTarget is { } staging)
                {
                    staging.Path.Verify();
                    staging.Directory.RemoveTemporary(Path.GetFileName(temporary), entry);
                }
                else if (created != null && EnsureSafeFile(temporary) == created)
                    File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task CopyToVerifiedArchiveAsync(FileStream input, FileStream output, GogArchiveVolume volume,
        string directory, CancellationToken ct)
    {
        const int verificationInterval = 8 * 1024 * 1024;
        var buffer = new byte[128 * 1024];
        var copiedSinceCheck = verificationInterval;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (copiedSinceCheck >= verificationInterval)
            {
                volume.VerifyPath(directory);
                copiedSinceCheck = 0;
            }
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            copiedSinceCheck += read;
        }
    }

    internal static void EnsureSafeDirectory(string directory)
    {
        if (StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(directory) ||
            LinuxFileSystemHelper.ReadEntryIdentity(directory) is { IsDirectory: false })
            throw new IOException("The installer directory is unsafe.");
    }

    internal static LinuxFileSystemHelper.EntryIdentity? EnsureSafeFile(string path)
    {
        if (StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path))
            throw new IOException("The installer file path is unsafe.");
        var entry = LinuxFileSystemHelper.ReadEntryIdentity(path);
        if (entry == null)
            return null;
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
        return StoreDirectoryDeletionHelper.ReadRegularChild(directory, path);
    }

    internal static FileStream OpenRead(string path) =>
        LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, EnsureSafeFile(path));

    internal static void WriteMetadata<T>(string path, T metadata, bool confirmDurability = false)
    {
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
        StoreDirectoryDeletionHelper.WriteRegularChildAtomically(directory, path, stream =>
        {
            JsonSerializer.Serialize(stream, metadata);
            if (confirmDurability)
                GogArchivePublication.FlushFile((FileStream)stream, path, null);
            else
                ((FileStream)stream).Flush(flushToDisk: true);
        }, singleLink: true);
    }

    private static string GetGameDirectoryName(GogInstallerPackage package) => GetGameDirectoryName(package.GameId);

    private static string GetGameDirectoryName(string id) =>
        !string.IsNullOrWhiteSpace(id) && id.All(char.IsAsciiDigit) ? id : Hash(id);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool Overlaps(string first, string second) =>
        IsInside(first, second) || IsInside(second, first);

    private static bool IsInside(string candidate, string root)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
}
