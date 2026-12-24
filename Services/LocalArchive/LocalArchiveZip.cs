using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Helpers;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.LocalArchive;

internal sealed record LocalArchiveZipEntry(string Path, LocalInstallPlatform Platform);

internal static class LocalArchiveZip
{
    internal static bool IsZip(string path) => Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    internal static bool IsInstaller(string path)
    {
        if (!IsZip(path)) return LocalInstallerSource.Inspect(path) != null;
        try
        {
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
            using var parent = new DirectoryHandle(directory.Path, directory.Entry);
            return parent.ObserveFile(Path.GetFileName(path)) is { } stamp && Inspect(path, stamp, CancellationToken.None).Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static LocalArchiveZipEntry[] Inspect(string path, FileStamp expected, CancellationToken ct, bool validateContent = false,
        IReadOnlyList<string>? companions = null)
    {
        try
        {
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
            using var parent = new DirectoryHandle(directory.Path, directory.Entry);
            var name = Path.GetFileName(path);
            using var stream = parent.OpenRegularFile(name, FileMode.Open, FileAccess.Read, expected.Identity, out _);
            if (parent.ObserveFile(name) != expected) throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, path);
            var candidates = new List<LocalArchiveZipEntry>();
            var files = new List<string>();
            var inspected = ItchPackageExtractor.InspectZip(stream, (entry, length, contents) =>
            {
                files.Add(entry);
                var extension = Path.GetExtension(entry).ToLowerInvariant();
                if (extension is not (".exe" or ".sh" or ".run" or "")) return;
                var windows = extension == ".exe";
                var kind = ItchLaunchTarget.InspectExecutable(contents, length, windows ? "windows" : "linux", Path.GetFileName(entry));
                if (kind != ItchExecutableKind.Unknown)
                    candidates.Add(new(entry, windows ? LocalInstallPlatform.Windows : LocalInstallPlatform.Linux));
                if (candidates.Count >= LocalArchiveManifest.MaxPackageFiles)
                    throw new LocalArchiveException(LocalArchiveFailure.UnsupportedInstaller, path);
            }, ct);
            var siblings = files.ToLookup(Path.GetDirectoryName, StringComparer.Ordinal);
            var result = candidates.Where(candidate => candidate.Platform != LocalInstallPlatform.Windows ||
                InstallerPartNames.FirstMissingNumber(Path.GetFileName(candidate.Path),
                    siblings[Path.GetDirectoryName(candidate.Path)].Select(Path.GetFileName).OfType<string>()) == null).ToArray();
            if (companions is { Count: > 0 })
            {
                var existing = inspected.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                result = result.Where(candidate =>
                {
                    var added = new Dictionary<string, (string Path, bool Directory)>(StringComparer.OrdinalIgnoreCase);
                    foreach (var companion in companions)
                    {
                        var target = Path.Combine(Path.GetDirectoryName(candidate.Path) ?? "", companion);
                        var parts = target.Split('/');
                        var path = "";
                        for (var index = 0; index < parts.Length; index++)
                        {
                            path = path.Length == 0 ? parts[index] : path + "/" + parts[index];
                            var directoryEntry = index < parts.Length - 1;
                            if (existing.TryGetValue(path, out var item) && (!directoryEntry || !item.Directory || item.Path != path) ||
                                added.TryGetValue(path, out var previous) && (!directoryEntry || !previous.Directory || previous.Path != path))
                                return false;
                            added.TryAdd(path, (path, directoryEntry));
                        }
                    }
                    return true;
                }).ToArray();
            }
            if (result.Length == 0) throw new LocalArchiveException(LocalArchiveFailure.UnsupportedInstaller, path);
            if (validateContent && ItchPackageExtractor.Validate(stream, ct) != ItchArchiveFormat.Zip)
                throw new LocalArchiveException(LocalArchiveFailure.UnsupportedInstaller, path);
            if (parent.ObserveFile(name) != expected) throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, path);
            return result;
        }
        catch (Exception ex) when (ex is ItchException or InvalidDataException or EndOfStreamException)
        {
            throw new LocalArchiveException(LocalArchiveFailure.UnsupportedInstaller, path, ex);
        }
    }

    internal static LocalInstallerSource Describe(string zip, FileStamp stamp, LocalInstallPlatform platform)
        => new(zip, StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(zip)!), stamp,
            platform, true, null, null);
}
