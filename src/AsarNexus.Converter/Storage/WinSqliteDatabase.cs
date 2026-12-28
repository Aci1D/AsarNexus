using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace AsarNexus.Converter.Storage;

public enum WinSqliteType { Integer = 1, Float = 2, Text = 3, Blob = 4, Null = 5 }

public sealed class WinSqliteException(string code, int sqliteCode, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
    public int SqliteCode { get; } = sqliteCode;
}

public sealed partial class WinSqliteDatabase : IDisposable
{
    public const int CatalogAppId = 0x48354958;
    public const int CatalogUserVersion = 2;
    public const int ForgeAppId = 0x48354647;
    public const int ForgeUserVersion = 1;
    public const int AnalysisAppId = 0x4835504C;
    public const int AnalysisUserVersion = 1;
    public const int DefaultBusyTimeoutMs = 5000;

    internal const int SqliteOk = 0;
    internal const int SqliteRow = 100;
    internal const int SqliteDone = 101;
    internal const int SqliteNull = 5;
    internal static readonly nint SqliteStatic = nint.Zero;
    internal static readonly nint SqliteTransient = (nint)(-1);

    private const int SqliteOpenReadOnly = 0x00000001;
    private const int SqliteOpenReadWrite = 0x00000002;
    private const int SqliteOpenCreate = 0x00000004;

    private nint handle;

    private WinSqliteDatabase(nint handle, bool isReadOnly) { this.handle = handle; IsReadOnly = isReadOnly; }

    ~WinSqliteDatabase() => ReleaseHandle();

    public bool IsReadOnly { get; }
    internal bool IsDisposed => Volatile.Read(ref handle) == 0;
    public int Changes
    {
        get
        {
            var result = sqlite3_changes(RequireHandle());
            GC.KeepAlive(this);
            return result;
        }
    }
    public long LastInsertRowId
    {
        get
        {
            var result = sqlite3_last_insert_rowid(RequireHandle());
            GC.KeepAlive(this);
            return result;
        }
    }

    public static WinSqliteDatabase OpenReadOnly(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return OpenCore(path, SqliteOpenReadOnly, isReadOnly: true);
    }

    public static WinSqliteDatabase OpenReadWrite(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var database = OpenCore(path, SqliteOpenReadWrite | SqliteOpenCreate, isReadOnly: false);
        try
        {
            database.Execute("PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA wal_autocheckpoint=1000;");
            return database;
        }
        catch { database.Dispose(); throw; }
    }

    public static WinSqliteDatabase OpenInMemory() => OpenReadWrite(":memory:");

    public void Execute(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        var db = RequireHandle();
        var rc = sqlite3_exec(db, sql, nint.Zero, nint.Zero, nint.Zero);
        try { CheckOk(db, rc, "SQLITE_EXEC_FAILED"); }
        finally { GC.KeepAlive(this); }
    }

    public WinSqliteStatement Prepare(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        var db = RequireHandle();
        var rc = sqlite3_prepare_v2(db, sql, -1, out var stmt, out _);
        try { CheckOk(db, rc, "SQLITE_PREPARE_FAILED"); }
        finally { GC.KeepAlive(this); }
        if (stmt == 0)
            throw new WinSqliteException("SQLITE_EMPTY_STATEMENT", SqliteOk, "SQL text produced no executable statement.");
        return new WinSqliteStatement(this, stmt);
    }

    public WinSqliteTransaction BeginTransaction(bool immediate = true)
    {
        Execute(immediate ? "BEGIN IMMEDIATE;" : "BEGIN DEFERRED;");
        return new WinSqliteTransaction(this);
    }

    public int ReadApplicationId() => checked((int)ExecuteScalarInt64("PRAGMA application_id;"));
    public int ReadUserVersion() => checked((int)ExecuteScalarInt64("PRAGMA user_version;"));

    public void EnsureHeader(int appId, int userVersion, string unsupportedCode = "CACHE_DATABASE_UNSUPPORTED")
    {
        var currentAppId = ReadApplicationId();
        var currentVersion = ReadUserVersion();
        if (!IsReadOnly && currentAppId == 0 && currentVersion == 0 &&
            ExecuteScalarInt64("SELECT count(*) FROM sqlite_master WHERE type='table';") == 0)
        {
            Execute(string.Create(CultureInfo.InvariantCulture, $"PRAGMA application_id={appId}; PRAGMA user_version={userVersion};"));
            return;
        }

        if (currentAppId != appId || currentVersion != userVersion)
        {
            throw new WinSqliteException(unsupportedCode, SqliteOk, string.Create(
                CultureInfo.InvariantCulture,
                $"Unsupported SQLite header (application_id=0x{currentAppId:X8}, user_version={currentVersion}; expected 0x{appId:X8} v{userVersion})."));
        }
    }

    public long ExecuteScalarInt64(string sql)
    {
        using var stmt = Prepare(sql);
        if (!stmt.Step())
            throw new WinSqliteException("SQLITE_NO_ROW", SqliteDone, "Scalar query returned no rows.");
        return stmt.GetInt64(0);
    }

    public string? ExecuteScalarString(string sql)
    {
        using var stmt = Prepare(sql);
        return stmt.Step() ? stmt.GetStringOrNull(0) : null;
    }

    public static void SelfCheckAot()
    {
        using var db = OpenInMemory();
        db.EnsureHeader(CatalogAppId, CatalogUserVersion);
        if (db.ReadApplicationId() != CatalogAppId || db.ReadUserVersion() != CatalogUserVersion)
            throw new InvalidOperationException("SQLite header round-trip mismatch.");

        var rejectedWrongHeader = false;
        try { db.EnsureHeader(ForgeAppId, ForgeUserVersion); }
        catch (WinSqliteException ex) when (ex.Code == "CACHE_DATABASE_UNSUPPORTED") { rejectedWrongHeader = true; }
        if (!rejectedWrongHeader)
            throw new InvalidOperationException("SQLite header validation did not reject mismatched application_id.");

        db.Execute("CREATE TABLE SelfCheck(Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, Score REAL NOT NULL, Data BLOB NOT NULL);");
        const string utf8Name = "Halo5-战役-UTF8-✓";
        var largeBlob = new byte[64 * 1024];
        for (var i = 0; i < largeBlob.Length; i++) largeBlob[i] = unchecked((byte)((i * 31 + 17) & 0xFF));

        using (var tx = db.BeginTransaction())
        using (var insert = db.Prepare("INSERT INTO SelfCheck(Id, Name, Score, Data) VALUES($id, $name, $score, $data);"))
        {
            insert.BindInt64("$id", 1L);
            insert.BindText("$name", utf8Name);
            insert.BindDouble("$score", 3.5);
            insert.BindBlob("$data", ReadOnlySpan<byte>.Empty);
            insert.ExecuteNonQuery();

            insert.ClearBindings();
            insert.BindInt64("$id", 2L);
            insert.BindText("$name", string.Empty);
            insert.BindDouble("$score", -42.25);
            insert.BindBlob("$data", largeBlob);
            insert.ExecuteNonQuery();
            tx.Commit();
        }

        if (db.LastInsertRowId != 2L || db.Changes != 1)
            throw new InvalidOperationException("SQLite changes/last_insert_rowid check failed.");

        using (var query = db.Prepare("SELECT Id, Name, Score, Data FROM SelfCheck ORDER BY Id;"))
        {
            if (!query.Step() || query.GetInt64(0) != 1L || query.GetString(1) != utf8Name ||
                query.GetDouble(2) != 3.5 || query.GetColumnType(3) != WinSqliteType.Blob || query.GetBlob(3).Length != 0)
                throw new InvalidOperationException("SQLite 0-byte BLOB / UTF-8 round-trip check failed.");

            if (!query.Step() || query.GetInt64(0) != 2L || query.GetColumnType(1) != WinSqliteType.Text ||
                query.GetString(1).Length != 0 || query.GetDouble(2) != -42.25 || !query.GetBlob(3).AsSpan().SequenceEqual(largeBlob))
                throw new InvalidOperationException("SQLite 64 KiB BLOB / empty string round-trip check failed.");

            if (query.Step())
                throw new InvalidOperationException("Unexpected extra row in SQLite self-check.");
        }

        using (var rollbackTx = db.BeginTransaction())
        using (var insert = db.Prepare("INSERT INTO SelfCheck(Id, Name, Score, Data) VALUES(?1, ?2, ?3, ?4);"))
        {
            insert.BindInt64(1, 3L);
            insert.BindText(2, "uncommitted");
            insert.BindDouble(3, 0.0);
            insert.BindBlob(4, ReadOnlySpan<byte>.Empty);
            insert.ExecuteNonQuery();
        }

        if (db.ExecuteScalarInt64("SELECT count(*) FROM SelfCheck;") != 2L)
            throw new InvalidOperationException("SQLite automatic transaction rollback check failed.");
    }

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }

    internal nint RequireHandle()
    {
        var db = Volatile.Read(ref handle);
        ObjectDisposedException.ThrowIf(db == 0, this);
        return db;
    }

    internal void CheckOk(int rc, string errorCode)
    {
        var db = RequireHandle();
        try { CheckOk(db, rc, errorCode); }
        finally { GC.KeepAlive(this); }
    }

    internal static void CheckOk(nint db, int rc, string errorCode)
    {
        if (rc != SqliteOk) throw CreateException(db, rc, errorCode);
    }

    internal static unsafe WinSqliteException CreateException(nint db, int rc, string errorCode)
    {
        var msg = db == 0 ? $"SQLite error {rc}." : sqlite3_errmsg(db) is var ptr && ptr != null
            ? Marshal.PtrToStringUTF8((nint)ptr) ?? $"SQLite error {rc}."
            : $"SQLite error {rc}.";
        return new WinSqliteException(errorCode, rc, msg);
    }

    private static WinSqliteDatabase OpenCore(string path, int flags, bool isReadOnly)
    {
        var rc = sqlite3_open_v2(path, out var db, flags, null);
        if (rc != SqliteOk || db == 0)
        {
            var error = CreateException(db, rc, "SQLITE_OPEN_FAILED");
            if (db != 0) _ = sqlite3_close_v2(db);
            throw error;
        }

        var database = new WinSqliteDatabase(db, isReadOnly);
        try
        {
            var busyRc = sqlite3_busy_timeout(db, DefaultBusyTimeoutMs);
            CheckOk(db, busyRc, "SQLITE_BUSY_TIMEOUT_FAILED");
            GC.KeepAlive(database);
            return database;
        }
        catch { database.Dispose(); throw; }
    }

    private void ReleaseHandle()
    {
        var db = Interlocked.Exchange(ref handle, 0);
        if (db != 0) _ = sqlite3_close_v2(db);
    }

    [LibraryImport("winsqlite3.dll", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sqlite3_open_v2(string filename, out nint ppDb, int flags, string? zVfs);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_close_v2(nint db);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_busy_timeout(nint db, int ms);
    [LibraryImport("winsqlite3.dll", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sqlite3_exec(nint db, string sql, nint callback, nint callbackArg, nint errmsg);
    [LibraryImport("winsqlite3.dll")]
    internal static unsafe partial byte* sqlite3_errmsg(nint db);
    [LibraryImport("winsqlite3.dll", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sqlite3_prepare_v2(nint db, string zSql, int nByte, out nint ppStmt, out nint pzTail);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_finalize(nint stmt);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_reset(nint stmt);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_clear_bindings(nint stmt);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_step(nint stmt);
    [LibraryImport("winsqlite3.dll", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int sqlite3_bind_parameter_index(nint stmt, string zName);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_bind_int64(nint stmt, int index, long value);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_bind_double(nint stmt, int index, double value);
    [LibraryImport("winsqlite3.dll")]
    internal static unsafe partial int sqlite3_bind_text(nint stmt, int index, byte* value, int nBytes, nint destructor);
    [LibraryImport("winsqlite3.dll")]
    internal static unsafe partial int sqlite3_bind_blob(nint stmt, int index, byte* value, int nBytes, nint destructor);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_bind_null(nint stmt, int index);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_column_type(nint stmt, int iCol);
    [LibraryImport("winsqlite3.dll")]
    internal static partial long sqlite3_column_int64(nint stmt, int iCol);
    [LibraryImport("winsqlite3.dll")]
    internal static partial double sqlite3_column_double(nint stmt, int iCol);
    [LibraryImport("winsqlite3.dll")]
    internal static unsafe partial byte* sqlite3_column_text(nint stmt, int iCol);
    [LibraryImport("winsqlite3.dll")]
    internal static unsafe partial byte* sqlite3_column_blob(nint stmt, int iCol);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_column_bytes(nint stmt, int iCol);
    [LibraryImport("winsqlite3.dll")]
    internal static partial int sqlite3_changes(nint db);
    [LibraryImport("winsqlite3.dll")]
    internal static partial long sqlite3_last_insert_rowid(nint db);
}

public sealed class WinSqliteStatement : IDisposable
{
    private readonly WinSqliteDatabase owner;
    private nint handle;

    internal WinSqliteStatement(WinSqliteDatabase owner, nint handle) { this.owner = owner; this.handle = handle; }

    ~WinSqliteStatement() => ReleaseHandle();

    public int ParameterIndex(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var index = WinSqliteDatabase.sqlite3_bind_parameter_index(RequireHandle(), name);
        KeepAlive();
        return index > 0 ? index : throw new WinSqliteException(
            "SQLITE_BIND_PARAMETER_NOT_FOUND", WinSqliteDatabase.SqliteOk, $"SQL parameter '{name}' does not exist in prepared statement.");
    }

    public void BindInt64(int index, long value)
    {
        var rc = WinSqliteDatabase.sqlite3_bind_int64(RequireHandle(), index, value);
        KeepAlive();
        owner.CheckOk(rc, "SQLITE_BIND_FAILED");
    }
    public void BindInt64(string name, long value) => BindInt64(ParameterIndex(name), value);
    public void BindInt32(int index, int value) => BindInt64(index, value);
    public void BindInt32(string name, int value) => BindInt64(ParameterIndex(name), value);
    public void BindDouble(int index, double value)
    {
        var rc = WinSqliteDatabase.sqlite3_bind_double(RequireHandle(), index, value);
        KeepAlive();
        owner.CheckOk(rc, "SQLITE_BIND_FAILED");
    }
    public void BindDouble(string name, double value) => BindDouble(ParameterIndex(name), value);
    public void BindNull(int index)
    {
        var rc = WinSqliteDatabase.sqlite3_bind_null(RequireHandle(), index);
        KeepAlive();
        owner.CheckOk(rc, "SQLITE_BIND_FAILED");
    }
    public void BindNull(string name) => BindNull(ParameterIndex(name));
    public void BindText(string name, string? value) => BindText(ParameterIndex(name), value);
    public void BindBlob(string name, ReadOnlySpan<byte> value) => BindBlob(ParameterIndex(name), value);

    public unsafe void BindText(int index, string? value)
    {
        var stmt = RequireHandle();
        int rc;
        if (value is null)
        {
            rc = WinSqliteDatabase.sqlite3_bind_null(stmt, index);
        }
        else if (value.Length == 0)
        {
            fixed (byte* sentinel = "\0"u8)
                rc = WinSqliteDatabase.sqlite3_bind_text(stmt, index, sentinel, 0, WinSqliteDatabase.SqliteStatic);
        }
        else if (value.Length <= 160)
        {
            Span<byte> stackBuf = stackalloc byte[512];
            var written = Encoding.UTF8.GetBytes(value, stackBuf);
            fixed (byte* ptr = stackBuf)
                rc = WinSqliteDatabase.sqlite3_bind_text(stmt, index, ptr, written, WinSqliteDatabase.SqliteTransient);
        }
        else
        {
            var utf8 = Encoding.UTF8.GetBytes(value);
            fixed (byte* ptr = utf8)
                rc = WinSqliteDatabase.sqlite3_bind_text(stmt, index, ptr, utf8.Length, WinSqliteDatabase.SqliteTransient);
        }
        KeepAlive();
        owner.CheckOk(rc, "SQLITE_BIND_FAILED");
    }

    public unsafe void BindBlob(int index, ReadOnlySpan<byte> value)
    {
        var stmt = RequireHandle();
        int rc;
        if (value.IsEmpty)
        {
            // SQLite binds NULL when sqlite3_bind_blob receives a null pointer; pin a static
            // non-null sentinel with length 0 and SQLITE_STATIC so BLOB NOT NULL columns succeed.
            fixed (byte* sentinel = "\0"u8)
                rc = WinSqliteDatabase.sqlite3_bind_blob(stmt, index, sentinel, 0, WinSqliteDatabase.SqliteStatic);
        }
        else
        {
            fixed (byte* ptr = value)
                rc = WinSqliteDatabase.sqlite3_bind_blob(stmt, index, ptr, value.Length, WinSqliteDatabase.SqliteTransient);
        }
        KeepAlive();
        owner.CheckOk(rc, "SQLITE_BIND_FAILED");
    }

    public bool Step()
    {
        var rc = WinSqliteDatabase.sqlite3_step(RequireHandle());
        KeepAlive();
        if (rc == WinSqliteDatabase.SqliteRow) return true;
        if (rc == WinSqliteDatabase.SqliteDone) return false;
        var ex = WinSqliteDatabase.CreateException(owner.RequireHandle(), rc, "SQLITE_STEP_FAILED");
        KeepAlive();
        throw ex;
    }

    public void ExecuteNonQuery()
    {
        try { while (Step()) { } }
        finally
        {
            var stmt = Volatile.Read(ref handle);
            if (stmt != 0) _ = WinSqliteDatabase.sqlite3_reset(stmt);
            KeepAlive();
        }
    }

    public void Reset(bool clearBindings = false)
    {
        _ = WinSqliteDatabase.sqlite3_reset(RequireHandle());
        KeepAlive();
        if (clearBindings) ClearBindings();
    }

    public void ClearBindings()
    {
        var rc = WinSqliteDatabase.sqlite3_clear_bindings(RequireHandle());
        KeepAlive();
        owner.CheckOk(rc, "SQLITE_CLEAR_BINDINGS_FAILED");
    }

    public WinSqliteType GetColumnType(int column) { var v = (WinSqliteType)WinSqliteDatabase.sqlite3_column_type(RequireHandle(), column); KeepAlive(); return v; }
    public bool IsNull(int column) { var v = WinSqliteDatabase.sqlite3_column_type(RequireHandle(), column) == WinSqliteDatabase.SqliteNull; KeepAlive(); return v; }
    public long GetInt64(int column) { var v = WinSqliteDatabase.sqlite3_column_int64(RequireHandle(), column); KeepAlive(); return v; }
    public int GetInt32(int column) => checked((int)GetInt64(column));
    public double GetDouble(int column) { var v = WinSqliteDatabase.sqlite3_column_double(RequireHandle(), column); KeepAlive(); return v; }

    public unsafe string? GetStringOrNull(int column)
    {
        var stmt = RequireHandle();
        try
        {
            if (WinSqliteDatabase.sqlite3_column_type(stmt, column) == WinSqliteDatabase.SqliteNull) return null;
            var ptr = WinSqliteDatabase.sqlite3_column_text(stmt, column);
            var bytes = WinSqliteDatabase.sqlite3_column_bytes(stmt, column);
            return bytes == 0 || ptr == null ? string.Empty : Encoding.UTF8.GetString(ptr, bytes);
        }
        finally { KeepAlive(); }
    }

    public string GetString(int column) =>
        GetStringOrNull(column) ?? throw new WinSqliteException("SQLITE_COLUMN_NULL", WinSqliteDatabase.SqliteOk, $"Column {column} is NULL.");

    public unsafe byte[]? GetBlobOrNull(int column)
    {
        var stmt = RequireHandle();
        try
        {
            if (WinSqliteDatabase.sqlite3_column_type(stmt, column) == WinSqliteDatabase.SqliteNull) return null;
            var ptr = WinSqliteDatabase.sqlite3_column_blob(stmt, column);
            var bytes = WinSqliteDatabase.sqlite3_column_bytes(stmt, column);
            if (bytes == 0 || ptr == null) return [];
            var result = new byte[bytes];
            new ReadOnlySpan<byte>(ptr, bytes).CopyTo(result);
            return result;
        }
        finally { KeepAlive(); }
    }

    public byte[] GetBlob(int column) =>
        GetBlobOrNull(column) ?? throw new WinSqliteException("SQLITE_COLUMN_NULL", WinSqliteDatabase.SqliteOk, $"Column {column} is NULL.");

    public void Dispose() { ReleaseHandle(); GC.SuppressFinalize(this); }

    private void KeepAlive() { GC.KeepAlive(this); GC.KeepAlive(owner); }

    private nint RequireHandle()
    {
        var stmt = Volatile.Read(ref handle);
        ObjectDisposedException.ThrowIf(stmt == 0, this);
        return stmt;
    }

    private void ReleaseHandle()
    {
        var stmt = Interlocked.Exchange(ref handle, 0);
        if (stmt != 0) _ = WinSqliteDatabase.sqlite3_finalize(stmt);
    }
}

public sealed class WinSqliteTransaction : IDisposable
{
    private readonly WinSqliteDatabase database;
    private bool completed;

    internal WinSqliteTransaction(WinSqliteDatabase database) => this.database = database;

    public void Commit()
    {
        if (completed) throw new InvalidOperationException("SQLite transaction has already completed.");
        database.Execute("COMMIT;");
        completed = true;
    }

    public void Rollback()
    {
        if (completed) return;
        completed = true;
        if (!database.IsDisposed) database.Execute("ROLLBACK;");
    }

    public void Dispose()
    {
        if (completed) return;
        completed = true;
        if (database.IsDisposed) return;
        try { database.Execute("ROLLBACK;"); }
        catch { /* Never mask an active unwind exception on transaction disposal. */ }
    }
}
