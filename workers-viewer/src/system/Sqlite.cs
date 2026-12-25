using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

sealed class SqliteException : Exception
{
    public SqliteException(string message) : base(message) { }
}

/// <summary>A read-only SQLite connection, through the SQLite that Windows ships (winsqlite3.dll).</summary>
sealed class SqliteDatabase : IDisposable
{
    const string LIBRARY = "winsqlite3.dll";
    const int OK = 0;
    const int OPEN_READONLY = 1, OPEN_READWRITE = 2;
    const int BUSY_TIMEOUT_MS = 2000, CACHE_KILOBYTES = 256;

    readonly Dictionary<string, SqliteQuery> idleQueries = new Dictionary<string, SqliteQuery>();  // by SQL, to run again
    IntPtr handle;

    /// <summary>Falls back to a query-only connection when SQLite cannot open the file read-only: it can fail on a WAL
    /// database whose -shm file it is not allowed to create.</summary>
    public SqliteDatabase(string path)
    {
        try
        {
            try
            {
                Open(path, OPEN_READONLY);
                ReadInteger("select count(*) from sqlite_master");
            }
            catch (SqliteException)
            {
                Dispose();
                Open(path, OPEN_READWRITE);
                ReadInteger("pragma query_only = on");
            }
            ReadInteger("pragma cache_size = -" + CACHE_KILOBYTES);
        }
        catch (SqliteException)
        {
            Dispose();
            throw;
        }
    }

    void Open(string path, int flags)
    {
        int code = sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"), out handle, flags, IntPtr.Zero);
        if (code != OK)
        {
            Dispose();
            throw new SqliteException("cannot open " + path + " (SQLite error " + code + ")");
        }
        sqlite3_busy_timeout(handle, BUSY_TIMEOUT_MS);
    }

    /// <summary>A query to dispose of after use: it is then kept, and the next one with the same SQL needs no preparation.</summary>
    public SqliteQuery Query(string sql)
    {
        SqliteQuery idle;
        if (idleQueries.TryGetValue(sql, out idle))
        {
            idleQueries.Remove(sql);
            return idle;
        }
        IntPtr statement, rest;
        byte[] text = Encoding.UTF8.GetBytes(sql);
        if (sqlite3_prepare_v2(handle, text, text.Length, out statement, out rest) != OK) throw Error();
        return new SqliteQuery(this, sql, statement);
    }

    /// <summary>Takes back a query that is reset. Returns false when it has no use for it.</summary>
    public bool Keep(SqliteQuery query)
    {
        if (handle == IntPtr.Zero || idleQueries.ContainsKey(query.Sql)) return false;
        idleQueries[query.Sql] = query;
        return true;
    }

    /// <summary>The first column of the first row, or 0 without one.</summary>
    public long ReadInteger(string sql)
    {
        using (SqliteQuery query = Query(sql)) return query.Read() ? query.Integer(0) : 0;
    }

    /// <summary>A number that changes when another connection, such as the broker's, has written.</summary>
    public long ReadVersion()
    {
        return ReadInteger("pragma data_version");
    }

    public SqliteException Error()
    {
        return new SqliteException(Marshal.PtrToStringUni(sqlite3_errmsg16(handle)));
    }

    public void Dispose()
    {
        foreach (SqliteQuery query in idleQueries.Values) query.Close();
        idleQueries.Clear();
        if (handle != IntPtr.Zero) sqlite3_close(handle);
        handle = IntPtr.Zero;
    }

    [DllImport(LIBRARY)] static extern int sqlite3_open_v2(byte[] path, out IntPtr database, int flags, IntPtr vfs);
    [DllImport(LIBRARY)] static extern int sqlite3_busy_timeout(IntPtr database, int milliseconds);
    [DllImport(LIBRARY)] static extern int sqlite3_prepare_v2(IntPtr database, byte[] sql, int length, out IntPtr statement, out IntPtr rest);
    [DllImport(LIBRARY)] static extern IntPtr sqlite3_errmsg16(IntPtr database);
    [DllImport(LIBRARY)] static extern int sqlite3_close(IntPtr database);
}

/// <summary>One running query. Bind its parameters, counted from 1, then read its rows, whose columns count from 0.</summary>
sealed class SqliteQuery : IDisposable
{
    const string LIBRARY = "winsqlite3.dll";
    const int ROW = 100, DONE = 101;
    static readonly IntPtr TRANSIENT = new IntPtr(-1);  // SQLite copies the bound text

    readonly SqliteDatabase database;
    IntPtr statement;
    JsonText json;

    public readonly string Sql;

    public SqliteQuery(SqliteDatabase database, string sql, IntPtr statement)
    {
        this.database = database;
        Sql = sql;
        this.statement = statement;
    }

    public SqliteQuery Bind(int index, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        sqlite3_bind_text(statement, index, bytes, bytes.Length, TRANSIENT);
        return this;
    }

    public SqliteQuery Bind(int index, long number)
    {
        sqlite3_bind_int64(statement, index, number);
        return this;
    }

    public bool Read()
    {
        int code = sqlite3_step(statement);
        if (code != ROW && code != DONE) throw database.Error();
        return code == ROW;
    }

    public long Integer(int column) { return sqlite3_column_int64(statement, column); }
    public double Number(int column) { return sqlite3_column_double(statement, column); }

    /// <summary>The column's text as UTF-8, or null.</summary>
    public byte[] Bytes(int column)
    {
        IntPtr text = sqlite3_column_blob(statement, column);
        if (text == IntPtr.Zero) return null;
        var bytes = new byte[sqlite3_column_bytes(statement, column)];
        Marshal.Copy(text, bytes, 0, bytes.Length);
        return bytes;
    }

    public string Text(int column)
    {
        byte[] bytes = Bytes(column);
        return bytes == null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>The column as JSON, valid until the next call: every row is read into the same buffer.</summary>
    public JsonValue Json(int column)
    {
        IntPtr text = sqlite3_column_blob(statement, column);
        int length = text == IntPtr.Zero ? 0 : sqlite3_column_bytes(statement, column);
        if (json == null) json = new JsonText(new byte[4096], true);
        if (length > json.Bytes.Length) json.Bytes = new byte[Math.Max(length, json.Bytes.Length * 2)];
        if (length > 0) Marshal.Copy(text, json.Bytes, 0, length);
        JsonValue value;
        return json.TryParse(0, length, out value) ? value : default(JsonValue);
    }

    public void Dispose()
    {
        sqlite3_reset(statement);
        if (!database.Keep(this)) Close();
    }

    public void Close()
    {
        if (statement != IntPtr.Zero) sqlite3_finalize(statement);
        statement = IntPtr.Zero;
    }

    [DllImport(LIBRARY)] static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] text, int length, IntPtr destructor);
    [DllImport(LIBRARY)] static extern int sqlite3_bind_int64(IntPtr statement, int index, long number);
    [DllImport(LIBRARY)] static extern int sqlite3_step(IntPtr statement);
    [DllImport(LIBRARY)] static extern long sqlite3_column_int64(IntPtr statement, int column);
    [DllImport(LIBRARY)] static extern double sqlite3_column_double(IntPtr statement, int column);
    [DllImport(LIBRARY)] static extern IntPtr sqlite3_column_blob(IntPtr statement, int column);
    [DllImport(LIBRARY)] static extern int sqlite3_column_bytes(IntPtr statement, int column);
    [DllImport(LIBRARY)] static extern int sqlite3_reset(IntPtr statement);
    [DllImport(LIBRARY)] static extern int sqlite3_finalize(IntPtr statement);
}
