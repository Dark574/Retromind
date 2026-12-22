using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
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

    // Reading the existing random session marker requires neither Butler nor
    // the operation lease. The marker is absent before the first package use.
    internal string? ArchiveAccountContext()
    {
        if (stateHome == null || !Path.IsPathFullyQualified(stateHome)) return null;
        try
        {
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_portableRoot)));
            var instance = Path.Combine(stateHome, "retromind", "itchio", id);
            var session = Path.Combine(instance, "session");
            if (IsUnder(_portableRoot, instance) || StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(session) ||
                !Directory.Exists(session) || File.Exists(Path.Combine(instance, "logout-pending"))) return null;
            RequirePrivate(instance, DirectoryMode);
            RequirePrivate(session, DirectoryMode);
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(session);
            var path = Path.Combine(session, "download-session");
            var entry = StoreDirectoryDeletionHelper.ReadRegularChild(directory, path, singleLink: true);
            if (entry == null) return null;
            RequirePrivate(path, FileModePrivate);
            using var file = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
            if (file.Length != 16) return null;
            Span<byte> bytes = stackalloc byte[16];
            file.ReadExactly(bytes);
            return new Guid(bytes) == Guid.Empty ? null : Convert.ToHexString(SHA256.HashData(bytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ItchException or ArgumentException)
        { return null; }
    }

    internal static string ArchiveAccountContext(Guid session) =>
        Convert.ToHexString(SHA256.HashData(session.ToByteArray()));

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
        private string ApiKeySignInMarker => Path.Combine(PathToSession, "personal-api-key-login");

        internal Guid DownloadSession()
        {
            PrepareSession();
            var session = StoreDirectoryDeletionHelper.CaptureDirectory(PathToSession);
            var path = Path.Combine(session.Path, "download-session");
            var entry = StoreDirectoryDeletionHelper.ReadRegularChild(session, path, singleLink: true);
            if (entry == null)
            {
                var id = Guid.NewGuid();
                StoreDirectoryDeletionHelper.WriteRegularChildAtomically(session, path, stream =>
                {
                    stream.Write(id.ToByteArray());
                    ((FileStream)stream).Flush(flushToDisk: true);
                }, singleLink: true);
                LinuxFileSystemHelper.FlushDirectory(session.Path);
                return id;
            }

            RequirePrivate(path, FileModePrivate);
            using var file = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
            if (file.Length != 16)
                throw new ItchException(ItchFailure.Storage);
            Span<byte> bytes = stackalloc byte[16];
            file.ReadExactly(bytes);
            var existing = new Guid(bytes);
            return existing != Guid.Empty ? existing : throw new ItchException(ItchFailure.Storage);
        }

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

        internal ItchSignInMethod ReadSignInMethod()
        {
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(anchor, PathToSession);
            var session = StoreDirectoryDeletionHelper.CaptureDirectory(PathToSession);
            if (StoreDirectoryDeletionHelper.ReadRegularChild(session, ApiKeySignInMarker, singleLink: true) == null)
                return ItchSignInMethod.Browser;

            RequirePrivate(ApiKeySignInMarker, FileModePrivate);
            return ItchSignInMethod.PersonalApiKey;
        }

        internal void MarkPersonalApiKeySignIn()
        {
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(anchor, PathToSession);
            var session = StoreDirectoryDeletionHelper.CaptureDirectory(PathToSession);
            StoreDirectoryDeletionHelper.WriteRegularChildAtomically(session, ApiKeySignInMarker,
                stream => ((FileStream)stream).Flush(flushToDisk: true), singleLink: true);
            LinuxFileSystemHelper.FlushDirectory(session.Path);
        }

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
