using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Helpers;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

// A cleanup ticket is invalidated as soon as another workflow selects the same staging path.
internal sealed class GogInstallerStagingUse
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, WeakReference<GogInstallerStagingUse>> Latest =
        new(FileSystemPathIdentity.Comparer);

    private readonly string _path;
    private StoreDirectoryDeletionHelper.DirectoryIdentity? _directory;

    private GogInstallerStagingUse(string path) => _path = path;

    internal static GogInstallerStagingUse Begin(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var use = new GogInstallerStagingUse(path);
        lock (Gate)
        {
            foreach (var old in Latest.Where(entry => !entry.Value.TryGetTarget(out _)).Select(entry => entry.Key).ToArray())
                Latest.Remove(old);
            Latest[path] = new WeakReference<GogInstallerStagingUse>(use);
        }
        return use;
    }

    internal void Capture(string actualPath)
    {
        if (!FileSystemPathIdentity.Equals(_path, Path.TrimEndingDirectorySeparator(Path.GetFullPath(actualPath))))
            return;
        try { _directory = StoreDirectoryDeletionHelper.CaptureDirectory(_path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal GogStagingCleanup Release()
    {
        lock (Gate)
        {
            if (_directory is not { } expected || !Latest.TryGetValue(_path, out var current) ||
                !current.TryGetTarget(out var use) || !ReferenceEquals(use, this))
                return new(_path, GogStagingCleanupStatus.Retained);

            Latest.Remove(_path);
            return GogInstallerWorkflowService.DeleteStagingDirectoryBestEffort(_path, expected);
        }
    }
}
