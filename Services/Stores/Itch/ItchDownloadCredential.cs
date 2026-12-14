using System;
using System.Runtime.InteropServices;

namespace Retromind.Services.Stores.Itch;

// Schema of the pinned Butler release. Open normally in read-only mode so SQLite sees committed WAL pages.
internal static class ItchDownloadCredential
{
    internal const long SchemaVersion = 1542741863;
    private const int Row = 100;
    private const int Done = 101;
    private const string Library = "libsqlite3.so.0";

    internal static string Read(string database, long account)
    {
        try
        {
            if (Open(database, out var connection, 0x01000001, IntPtr.Zero) != 0)
            {
                Close(connection);
                throw new ItchException(ItchFailure.Storage);
            }

            try
            {
                const string query = """
                    SELECT s.version, p.id, p.user_id, p.api_key
                    FROM schema_versions s CROSS JOIN profiles p WHERE s.id = 'database' LIMIT 2
                    """;
                if (Prepare(connection, query, -1, out var statement, IntPtr.Zero) != 0)
                    throw new ItchException(ItchFailure.Storage);

                try
                {
                    if (Step(statement) != Row || ColumnType(statement, 0) != 1 ||
                        ColumnLong(statement, 0) != SchemaVersion || ColumnType(statement, 1) != 1 ||
                        ColumnType(statement, 2) != 1 || ColumnLong(statement, 1) != account ||
                        ColumnLong(statement, 2) != account || ColumnType(statement, 3) != 3 ||
                        ColumnBytes(statement, 3) is <= 0 or > 8192)
                        throw new ItchException(ItchFailure.Storage);

                    var key = Marshal.PtrToStringUTF8(ColumnText(statement, 3), ColumnBytes(statement, 3));
                    if (Step(statement) != Done || string.IsNullOrEmpty(key))
                        throw new ItchException(ItchFailure.Storage);
                    foreach (var character in key)
                    {
                        if (character is < '!' or > '~')
                            throw new ItchException(ItchFailure.Storage);
                    }
                    return key;
                }
                finally { FinalizeStatement(statement); }
            }
            finally { Close(connection); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new ItchException(ItchFailure.Unavailable);
        }
    }

    [DllImport(Library, EntryPoint = "sqlite3_open_v2")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr database, int flags, IntPtr vfs);
    [DllImport(Library, EntryPoint = "sqlite3_close")]
    private static extern int Close(IntPtr database);
    [DllImport(Library, EntryPoint = "sqlite3_prepare_v2")]
    private static extern int Prepare(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        int length, out IntPtr statement, IntPtr tail);
    [DllImport(Library, EntryPoint = "sqlite3_step")]
    private static extern int Step(IntPtr statement);
    [DllImport(Library, EntryPoint = "sqlite3_column_type")]
    private static extern int ColumnType(IntPtr statement, int column);
    [DllImport(Library, EntryPoint = "sqlite3_column_int64")]
    private static extern long ColumnLong(IntPtr statement, int column);
    [DllImport(Library, EntryPoint = "sqlite3_column_text")]
    private static extern IntPtr ColumnText(IntPtr statement, int column);
    [DllImport(Library, EntryPoint = "sqlite3_column_bytes")]
    private static extern int ColumnBytes(IntPtr statement, int column);
    [DllImport(Library, EntryPoint = "sqlite3_finalize")]
    private static extern int FinalizeStatement(IntPtr statement);
}
