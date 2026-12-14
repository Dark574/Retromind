using System.Runtime.InteropServices;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchDownloadCredentialTests
{
    [Fact]
    public void ReadsCommittedWalOnlyForTheConfirmedProfileAndSchema()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.GetPath("private.db");
        Assert.Equal(0, Open(path, out var database));
        try
        {
            Execute(database, """
                PRAGMA journal_mode = WAL;
                PRAGMA wal_autocheckpoint = 0;
                CREATE TABLE schema_versions(id TEXT PRIMARY KEY, version INTEGER);
                CREATE TABLE profiles(id INTEGER PRIMARY KEY, user_id INTEGER, api_key TEXT);
                INSERT INTO schema_versions VALUES ('database',1542741863);
                INSERT INTO profiles VALUES (42,42,'wal-fixture-key');
                """);
            Assert.True(File.Exists(path + "-wal"));
            Assert.Equal("wal-fixture-key", ItchDownloadCredential.Read(path, 42));
            Assert.Throws<ItchException>(() => ItchDownloadCredential.Read(path, 21));
            Execute(database, "UPDATE profiles SET user_id = 43");
            Assert.Throws<ItchException>(() => ItchDownloadCredential.Read(path, 42));
            Execute(database, "UPDATE profiles SET user_id = 42; INSERT INTO profiles VALUES (43,43,'other-fixture-key')");
            Assert.Throws<ItchException>(() => ItchDownloadCredential.Read(path, 42));
            Execute(database, "DELETE FROM profiles WHERE id = 43; UPDATE schema_versions SET version = 1542741864");
            Assert.Throws<ItchException>(() => ItchDownloadCredential.Read(path, 42));
        }
        finally { Close(database); }
    }

    internal static void CreateProfile(string path)
    {
        Assert.Equal(0, Open(path, out var database));
        try
        {
            Execute(database, """
                CREATE TABLE schema_versions(id TEXT PRIMARY KEY, version INTEGER);
                CREATE TABLE profiles(id INTEGER PRIMARY KEY, user_id INTEGER, api_key TEXT);
                INSERT INTO schema_versions VALUES ('database',1542741863);
                INSERT INTO profiles VALUES (42,42,'fixture-transfer-key');
                """);
        }
        finally { Close(database); }
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static void Execute(IntPtr connection, string sql) =>
        Assert.Equal(0, Exec(connection, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));

    [DllImport("libsqlite3.so.0", EntryPoint = "sqlite3_open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr database);
    [DllImport("libsqlite3.so.0", EntryPoint = "sqlite3_exec")]
    private static extern int Exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        IntPtr callback, IntPtr args, IntPtr error);
    [DllImport("libsqlite3.so.0", EntryPoint = "sqlite3_close")]
    private static extern int Close(IntPtr database);
}
