using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Epic;

// Legendary owns file removal. This inventory is used for preflight and independent outcome verification.
internal sealed class EpicUninstallTree
{
    private readonly Dictionary<string, bool> _entries = new(StringComparer.OrdinalIgnoreCase);

    internal static EpicUninstallTree Inspect(StoreDirectoryDeletionHelper.DirectoryIdentity root, CancellationToken ct)
    {
        root.Verify();
        StoreDirectoryDeletionHelper.RequireNoMountedEntries(root.Path, includeRoot: true);
        var tree = new EpicUninstallTree();
        Visit(root.Path);
        root.Verify();
        return tree;

        void Visit(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                var entry = LinuxFileSystemHelper.ReadEntryIdentity(path);
                if (entry == null || entry.Value.MountId != root.Entry.MountId ||
                    !(entry.Value.IsDirectory || entry.Value.IsRegularFile))
                    throw new IOException($"The Epic game directory contains an unsafe entry: '{path}'.");

                var relative = Path.GetRelativePath(root.Path, path);
                if (!tree._entries.TryAdd(WindowsKey(relative), entry.Value.IsDirectory))
                    throw new IOException($"The Epic game directory has ambiguous Windows file names: '{path}'.");
                if (entry.Value.IsDirectory)
                    Visit(path);
            }
        }
    }

    internal static void VerifyManifestPath(string path)
    {
        if (Path.IsPathRooted(path) || path.Any(character => char.IsControl(character) || character is '\\' or ':'))
            throw new IOException("An installed Epic manifest contains an unsafe path.");

        var components = path.Split('/');
        if (components.Any(component => component is "" or "." or "..") ||
            components[0].Equals(EpicInstallService.MarkerFileName, StringComparison.OrdinalIgnoreCase))
            throw new IOException("An installed Epic manifest contains an unsafe path.");
    }

    internal void VerifyManifestFiles(IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            var parent = Path.GetDirectoryName(file);
            while (!string.IsNullOrEmpty(parent))
            {
                if (_entries.TryGetValue(WindowsKey(parent), out var isDirectory) && !isDirectory)
                    throw new IOException("A manifest directory is occupied by a file.");
                parent = Path.GetDirectoryName(parent);
            }

            if (_entries.TryGetValue(WindowsKey(file), out var isDir) && isDir)
                throw new IOException("A manifest file is occupied by a directory.");
        }
    }

    internal bool HasManifestFiles(IEnumerable<string> files) =>
        files.Any(file => _entries.ContainsKey(WindowsKey(file)));

    internal HashSet<string> FindMissingManifestFiles(IEnumerable<string> files) =>
        files.Where(file => !_entries.ContainsKey(WindowsKey(file))).ToHashSet(StringComparer.Ordinal);

    internal static string WindowsKey(string relativePath) =>
        relativePath.Replace("\u0130", "i\u0307", StringComparison.Ordinal).Normalize();
}
