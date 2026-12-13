using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

internal sealed class ItchHostState(string? stateHome, string portableRoot)
{
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileModePrivate = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private readonly string _portableRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(portableRoot));

    internal static string? CaptureStateHome()
    {
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (state != null && Path.IsPathFullyQualified(state) && !IsUnder(AppPaths.DataRoot, state))
            return state;

        var home = Environment.GetEnvironmentVariable("HOME");
        if (home == null || !Path.IsPathFullyQualified(home) || IsUnder(AppPaths.DataRoot, home))
            home = EnvironmentPathHelper.TryGetRealUserHomePath();
        return home == null || !Path.IsPathFullyQualified(home) ? null : Path.Combine(home, ".local", "state");
    }

    internal Workspace Open()
    {
        if (!OperatingSystem.IsLinux() || stateHome == null || !Path.IsPathFullyQualified(stateHome))
            throw new ItchException(ItchFailure.Storage);

        try
        {
            var directory = Path.GetFullPath(Path.Combine(stateHome, "retromind", "itchio"));
            if (IsUnder(_portableRoot, directory) || StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(directory))
                throw new ItchException(ItchFailure.Storage);

            Directory.CreateDirectory(directory, DirectoryMode);
            RequirePrivate(directory, DirectoryMode);
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_portableRoot)));
            var instance = Path.Combine(directory, id);
            Directory.CreateDirectory(instance, DirectoryMode);
            RequirePrivate(instance, DirectoryMode);
            var anchor = StoreDirectoryDeletionHelper.CaptureDirectory(instance);
            var leasePath = Path.Combine(instance, "lock");
            var entry = StoreDirectoryDeletionHelper.ReadRegularChild(anchor, leasePath, singleLink: true);
            var lease = LinuxFileSystemHelper.OpenRegularFile(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                entry, exclusiveLease: true);
            try
            {
                RequirePrivate(leasePath, FileModePrivate);
                return new Workspace(anchor, lease);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ItchException(ItchFailure.Storage);
        }
    }

    private static bool IsUnder(string root, string path)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal);
    }

    private static void RequirePrivate(string path, UnixFileMode mode)
    {
        if (!LinuxFileSystemHelper.IsOwnedWithMode(path, mode))
            throw new ItchException(ItchFailure.Storage);
    }

    internal sealed class Workspace(StoreDirectoryDeletionHelper.DirectoryIdentity anchor, FileStream lease) : IDisposable
    {
        internal string PathToSession => Path.Combine(anchor.Path, "session");
        internal string Database => Path.Combine(PathToSession, "butler.db");
        internal string LogoutMarker => Path.Combine(anchor.Path, "logout-pending");

        internal void PrepareSession()
        {
            if (!OperatingSystem.IsLinux())
                throw new ItchException(ItchFailure.Storage);
            anchor.Verify();
            Directory.CreateDirectory(PathToSession, DirectoryMode);
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(anchor, PathToSession);
            RequirePrivate(PathToSession, DirectoryMode);
            var session = StoreDirectoryDeletionHelper.CaptureDirectory(PathToSession);
            foreach (var file in Directory.EnumerateFileSystemEntries(PathToSession))
            {
                if (Path.GetFileName(file) is "butler.db" or "butler.db-wal" or "butler.db-shm" or "butler.db-journal")
                {
                    StoreDirectoryDeletionHelper.ReadRegularChild(session, file, singleLink: true);
                    RequirePrivate(file, FileModePrivate);
                }
            }
        }

        internal bool HasSession() => LinuxFileSystemHelper.ReadEntryIdentity(PathToSession) != null;

        internal ItchCollectionPreference ReadCollectionPreference(long accountId)
        {
            var path = CollectionPreferencePath(accountId);
            var entry = StoreDirectoryDeletionHelper.ReadRegularChild(anchor, path, singleLink: true);
            if (entry == null)
                return ItchCollectionPreference.Disabled;
            RequirePrivate(path, FileModePrivate);
            using var stream = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
            try
            {
                return JsonSerializer.Deserialize<ItchCollectionPreference>(stream)?.Normalize() ?? ItchCollectionPreference.Disabled;
            }
            catch (JsonException)
            {
                throw new ItchException(ItchFailure.Storage);
            }
        }

        internal void SaveCollectionPreference(long accountId, ItchCollectionPreference preference)
        {
            StoreDirectoryDeletionHelper.WriteRegularChildAtomically(anchor, CollectionPreferencePath(accountId), stream =>
            {
                JsonSerializer.Serialize(stream, preference.Normalize());
                ((FileStream)stream).Flush(flushToDisk: true);
            }, singleLink: true);
            LinuxFileSystemHelper.FlushDirectory(anchor.Path);
        }

        private string CollectionPreferencePath(long accountId) => Path.Combine(anchor.Path,
            $"collections-{accountId.ToString(System.Globalization.CultureInfo.InvariantCulture)}.json");

        internal void ClearSession()
        {
            anchor.Verify();
            if (!HasSession())
                return;

            StoreDirectoryDeletionHelper.WriteRegularChildAtomically(anchor, LogoutMarker,
                stream => ((FileStream)stream).Flush(flushToDisk: true), singleLink: true);
            LinuxFileSystemHelper.FlushDirectory(anchor.Path);
            FinishPendingLogout();
        }

        internal void FinishPendingLogout()
        {
            if (StoreDirectoryDeletionHelper.ReadRegularChild(anchor, LogoutMarker, singleLink: true) == null)
                return;

            if (HasSession())
            {
                StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(anchor, PathToSession);
                RequirePrivate(PathToSession, DirectoryMode);
                StoreDirectoryDeletionHelper.DeleteDirectoryTree(
                    StoreDirectoryDeletionHelper.CaptureDirectory(PathToSession), CancellationToken.None);
            }
            anchor.Verify();
            File.Delete(LogoutMarker);
            LinuxFileSystemHelper.FlushDirectory(anchor.Path);
        }

        public void Dispose() => lease.Dispose();
    }
}
