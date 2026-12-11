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
                receipt.Revision == payloadRevision && receipt.Files.All(file => file != null &&
                    directory.ObserveFile(file.Name) is { } part && part.Size == file.Size))
                return true;
        }
        return false;
    }

    private static string GetFlatPackageMarker(string directory, GogInstallerPackage package) =>
        Path.Combine(directory, FlatPackageMarkerPrefix + GetPackageKey(package));

    private static string GetPackageKey(GogInstallerPackage package, string? revision = null) =>
        $"{GetGameDirectoryName(package)}-{GetPlatformName(package.Platform)}-{revision ?? GetRevision(package)}";

    internal static string GetArchiveRoot(DownloadSettings settings)
    {
        var root = string.IsNullOrWhiteSpace(settings.GogArchiveDirectory)
            ? DefaultRoot
            : AppPaths.ResolveDataPath(settings.GogArchiveDirectory);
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

    internal static string GetStagingDirectory(GogInstallerPackage package) =>
        Path.Combine(QueueRoot,
            GetGameDirectoryName(package), GetPlatformName(package.Platform), GetRevision(package));

    internal static GogStagingCleanup DeleteQueuedStagingBestEffort(GogInstallerPackage package) =>
        GogStagingCleanup.RemoveDirectory(GetStagingDirectory(package));

    internal static void DeleteArchivedQueuedFilesBestEffort(GogInstallerPackage package,
        GogDownloadedInstallerPackage downloaded)
    {
        var staging = GetStagingDirectory(package);
        if (!string.Equals(staging, downloaded.StagingDirectory, StringComparison.Ordinal))
            return;

        try
        {
            EnsureSafeDirectory(staging);
            foreach (var file in downloaded.DownloadedFiles)
            {
                if (!string.Equals(staging, Path.GetDirectoryName(file), StringComparison.Ordinal))
                    continue;
                DeleteRegularFile(file);
            }
            if (downloaded.LocalPayload is { } payload)
                DeleteRegularFile(GogInstallerPayload.ReceiptPath(staging, payload.PackageRevision));
            if (!Directory.EnumerateFileSystemEntries(staging).Any())
                Directory.Delete(staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The archive has been published. Any remaining staging files can be left in place.
        }
    }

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

    internal static async Task<string> PublishAsync(string directory, GogInstallerPackage package,
        GogDownloadedInstallerPackage downloaded, CancellationToken ct, GogArchiveVolume? volume = null)
    {
        var names = GetSafeFileNames(package);
        if (!names.Order(StringComparer.Ordinal).SequenceEqual(
                downloaded.DownloadedFiles.Select(Path.GetFileName).Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new IOException("The downloaded files do not match the installer package.");

        VerifyArchiveDirectory(directory);
        var conflictDirectory = GetConflictDirectory(directory, package);
        VerifyArchiveDirectory(conflictDirectory);
        if (Directory.Exists(conflictDirectory))
        {
            if (await MatchesPackageAsync(conflictDirectory).ConfigureAwait(false))
            {
                VerifyArchiveDirectory(conflictDirectory);
                downloaded.LocalPayload?.Write(conflictDirectory);
                VerifyArchiveDirectory(conflictDirectory);
                return conflictDirectory;
            }
            if (downloaded.LocalPayload is not { } payload)
                throw new IOException("An existing archive for this provider revision has different files.");
            // Metadata can describe more than one locally downloaded representation when GOG has no hashes.
            conflictDirectory = GetConflictDirectory(directory, package, payload.Revision);
            VerifyArchiveDirectory(conflictDirectory);
            if (Directory.Exists(conflictDirectory))
            {
                if (!await MatchesPackageAsync(conflictDirectory).ConfigureAwait(false))
                    throw new IOException("An existing archive for this local payload has different files.");
                VerifyArchiveDirectory(conflictDirectory);
                payload.Write(conflictDirectory);
                VerifyArchiveDirectory(conflictDirectory);
                return conflictDirectory;
            }
        }

        var missing = new List<string>();
        var destination = directory;
        foreach (var source in downloaded.DownloadedFiles)
        {
            var target = Path.Combine(directory, Path.GetFileName(source));
            EnsureSafeFile(target);
            if (!File.Exists(target))
                missing.Add(source);
            else if (!await FilesEqualAsync(source, target, ct).ConfigureAwait(false))
            {
                // Keep the entire package together, including any identically named multipart files.
                destination = conflictDirectory;
                missing.Clear();
                missing.AddRange(downloaded.DownloadedFiles);
                break;
            }
        }

        VerifyArchiveDirectory(destination);
        var parent = Path.GetDirectoryName(destination)!;
        VerifyArchiveDirectory(parent);
        Directory.CreateDirectory(parent);
        var temporary = Path.Combine(parent, ".incoming-" + Guid.NewGuid().ToString("N"));
        VerifyArchiveDirectory(temporary);
        Directory.CreateDirectory(temporary);
        VerifyArchiveDirectory(temporary);
        var temporaryIdentity = StoreDirectoryDeletionHelper.CaptureDirectory(temporary);
        try
        {
            var totalBytes = missing.Aggregate(0L,
                (total, path) => StoreDiskSpaceHelper.SaturatingAdd(total, new FileInfo(path).Length));
            if (totalBytes > 0)
                GogInstallSpaceService.EnsureDownloadCanFit(Path.Combine(destination, "installer"), totalBytes);
            VerifyArchiveDirectory(destination);
            foreach (var path in missing)
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                var file = package.Files[Array.IndexOf(names, name)];
                var receipt = downloaded.LocalPayload?.Files.Single(entry => entry.Name == name);
                await CopyFileAsync(path, Path.Combine(temporary, name), ct, verify: candidate => receipt != null
                    ? GogInstallerPayload.MatchesFileAsync(candidate, receipt, ct)
                    : GogInstallService.IsDownloadedFileValidAsync(candidate, file.ExpectedSize, file.Checksum?.Md5, ct),
                    volume: volume).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            VerifyArchiveDirectory(destination);
            VerifyArchiveDirectory(temporary);
            if (destination == conflictDirectory)
            {
                downloaded.LocalPayload?.Write(temporary);
                Directory.Move(temporary, conflictDirectory);
                VerifyArchiveDirectory(conflictDirectory);
                return conflictDirectory;
            }

            var marker = GetFlatPackageMarker(directory, package);
            EnsureSafeFile(marker);
            Directory.CreateDirectory(directory);
            foreach (var source in Directory.GetFiles(temporary))
            {
                ct.ThrowIfCancellationRequested();
                var target = Path.Combine(directory, Path.GetFileName(source));
                VerifyArchiveDirectory(directory);
                VerifyArchiveDirectory(temporary);
                EnsureSafeFile(target);
                File.Move(source, target);
            }

            ct.ThrowIfCancellationRequested();
            VerifyArchiveDirectory(directory);
            EnsureSafeFile(marker);
            if (!File.Exists(marker))
            {
                using var registration = LinuxFileSystemHelper.OpenRegularFile(marker, FileMode.CreateNew, FileAccess.Write, null);
                registration.Flush(flushToDisk: true);
            }
            downloaded.LocalPayload?.Write(directory);
            VerifyArchiveDirectory(directory);
            return directory;
        }
        finally
        {
            if (LinuxFileSystemHelper.ReadEntryIdentity(temporary) == temporaryIdentity.Entry)
                StoreDirectoryDeletionHelper.DeleteDirectoryTreeWithoutFollowingLinks(temporary);
        }

        void VerifyArchiveDirectory(string path)
        {
            volume?.VerifyPath(path);
            EnsureSafeDirectory(path);
        }

        async Task<bool> MatchesPackageAsync(string candidate)
        {
            VerifyArchiveDirectory(candidate);
            foreach (var source in downloaded.DownloadedFiles)
                if (!await MatchesExistingFileAsync(source, candidate, ct).ConfigureAwait(false))
                    return false;
            return true;
        }
    }

    private static async Task<bool> MatchesExistingFileAsync(string source, string directory, CancellationToken ct)
    {
        var target = Path.Combine(directory, Path.GetFileName(source));
        EnsureSafeFile(target);
        return File.Exists(target) && await FilesEqualAsync(source, target, ct).ConfigureAwait(false);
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

    internal static async Task CopyFileAsync(string source, string target, CancellationToken ct,
        bool allowReplace = false, Func<string, Task<bool>>? verify = null, GogArchiveVolume? volume = null)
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
                if (volume == null)
                    await input.CopyToAsync(output, ct).ConfigureAwait(false);
                else
                    await CopyToVerifiedArchiveAsync(input, output, volume, parent, ct).ConfigureAwait(false);
                volume?.VerifyPath(parent);
                await output.FlushAsync(ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            if (verify != null && !await verify(temporary).ConfigureAwait(false))
                throw new IOException("The copied installer could not be verified.");
            ct.ThrowIfCancellationRequested();
            volume?.VerifyPath(parent);
            if (created == null || EnsureSafeFile(temporary) != created || EnsureSafeFile(target) != original)
                throw new IOException("The installer copy source or destination changed.");
            File.Move(temporary, target, overwrite: allowReplace);
        }
        finally
        {
            if (created != null && EnsureSafeFile(temporary) == created)
                File.Delete(temporary);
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

    internal static void DeleteRegularFile(string path)
    {
        if (EnsureSafeFile(path) != null)
            LinuxFileSystemHelper.Unlink(path);
    }

    internal static void WriteMetadata<T>(string path, T metadata)
    {
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
        StoreDirectoryDeletionHelper.WriteRegularChildAtomically(directory, path, stream =>
        {
            JsonSerializer.Serialize(stream, metadata);
            ((FileStream)stream).Flush(flushToDisk: true);
        }, singleLink: true);
    }

    private static string GetGameDirectoryName(GogInstallerPackage package) =>
        !string.IsNullOrWhiteSpace(package.GameId) && package.GameId.All(char.IsAsciiDigit)
            ? package.GameId
            : Hash(package.GameId);

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool Overlaps(string first, string second) =>
        IsInside(first, second) || IsInside(second, first);

    private static bool IsInside(string candidate, string root)
    {
        var relative = Path.GetRelativePath(root, candidate);
        return relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
}
