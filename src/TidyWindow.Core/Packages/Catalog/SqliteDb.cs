using System.Runtime.InteropServices;

namespace TidyWindow.Next.Core;

/// <summary>
/// A minimal read-only view of a SQLite file through <c>winsqlite3.dll</c>, the copy of SQLite that ships with Windows 10 and later. TidyWindow.Core takes no NuGet packages, and the
/// only database it reads is WinGet's own package index, so this is the whole surface needed: open read-only, run a query with text parameters, read text columns.
/// Opening is always <c>immutable</c> and read-only, so reading never takes a lock WinGet could wait on.
/// </summary>
internal sealed class SqliteDb : IDisposable
{
    private const int FlagReadOnly = 0x01, OpenReadWrite = 0x02, OpenCreate = 0x04, OpenUri = 0x40, Row = 100, Done = 101;
    private static readonly IntPtr Transient = new(-1);
    private IntPtr db;
    private readonly Lock gate = new();

    private SqliteDb(IntPtr handle) => db = handle;

    /// <summary>The database opened read-only without locking it, or null when it is missing, unreadable, or this PC has no <c>winsqlite3.dll</c>.</summary>
    public static SqliteDb? OpenImmutable(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !File.Exists(path)) return null;
            var uri = new Uri(Path.GetFullPath(path)).AbsoluteUri + "?immutable=1";
            return sqlite3_open_v2(uri, out var handle, FlagReadOnly | OpenUri, IntPtr.Zero) == 0 ? new(handle) : Close(handle);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or IOException or UnauthorizedAccessException or UriFormatException)
        { return null; }
    }

    /// <summary>
    /// A database another program may be writing, opened read-only the ordinary way (not <c>immutable</c>, which would ignore a write-ahead log WinGet has just written), waiting at most a tenth of a second
    /// for a lock. Null when it is missing, locked, unreadable, or this PC has no <c>winsqlite3.dll</c>: the caller then asks the program itself. The handle must be closed at the end of the read.
    /// </summary>
    public static SqliteDb? OpenReadOnly(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !File.Exists(path)) return null;
            var uri = new Uri(Path.GetFullPath(path)).AbsoluteUri + "?mode=ro";
            if (sqlite3_open_v2(uri, out var handle, FlagReadOnly | OpenUri, IntPtr.Zero) != 0) return Close(handle);
            var db = new SqliteDb(handle);
            try { db.Execute("PRAGMA busy_timeout=100; PRAGMA query_only=1;"); return db; }
            catch (InvalidOperationException) { db.Dispose(); return null; }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or IOException or UnauthorizedAccessException or UriFormatException)
        { return null; }
    }

    private static SqliteDb? Close(IntPtr handle) { if (handle != IntPtr.Zero) sqlite3_close_v2(handle); return null; }

    /// <summary>Creates (or opens) a writable database. Only tests need this, to build a small index with WinGet's table layout.</summary>
    internal static SqliteDb Create(string path)
    {
        if (sqlite3_open_v2(path, out var handle, OpenReadWrite | OpenCreate, IntPtr.Zero) != 0) { Close(handle); throw new IOException("The test database could not be created."); }
        return new(handle);
    }

    internal void Execute(string sql)
    {
        lock (gate)
        {
            var code = sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out var error);
            if (code != 0) throw new InvalidOperationException($"SQLite error {code}: {(error == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(error))}");
        }
    }

    /// <summary>Every row of the query, each column as text (null for SQL NULL). A query that fails (a missing table, a different schema) returns null so a caller can treat it as "no answer".</summary>
    public List<string?[]>? Query(string sql, params string[] parameters)
    {
        lock (gate)
        {
            if (db == IntPtr.Zero) return null;
            if (sqlite3_prepare_v2(db, sql, -1, out var statement, IntPtr.Zero) != 0) { if (statement != IntPtr.Zero) sqlite3_finalize(statement); return null; }
            try
            {
                for (var i = 0; i < parameters.Length; i++)
                    if (sqlite3_bind_text(statement, i + 1, parameters[i], -1, Transient) != 0) return null;
                var rows = new List<string?[]>();
                var columns = sqlite3_column_count(statement);
                int code;
                while ((code = sqlite3_step(statement)) == Row)
                {
                    var row = new string?[columns];
                    for (var c = 0; c < columns; c++) row[c] = Marshal.PtrToStringUTF8(sqlite3_column_text(statement, c));
                    rows.Add(row);
                }
                return code == Done ? rows : null;
            }
            finally { sqlite3_finalize(statement); }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (db == IntPtr.Zero) return;
            sqlite3_close_v2(db);
            db = IntPtr.Zero;
        }
    }

    private const string Library = "winsqlite3";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr argument, out IntPtr error);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr statement, IntPtr tail);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_bind_text(IntPtr statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int length, IntPtr destructor);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_step(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_column_count(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_finalize(IntPtr statement);
}
