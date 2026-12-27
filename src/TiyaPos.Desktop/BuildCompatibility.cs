global using System.IO;

namespace Microsoft.Data.Sqlite;

internal static class SqliteConnectionCompatibility
{
    // Query the native connection directly, preserving the active transaction.
    internal static long LastInsertRowId(this SqliteConnection connection) =>
        SQLitePCL.raw.sqlite3_last_insert_rowid(connection.Handle);
}
