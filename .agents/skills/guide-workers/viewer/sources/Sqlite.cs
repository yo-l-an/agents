using System;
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

    public SqliteQuery Query(string sql)
    {
        IntPtr statement, rest;
        byte[] text = Encoding.UTF8.GetBytes(sql);
        if (sqlite3_prepare_v2(handle, text, text.Length, out statement, out rest) != OK) throw Error();
        return new SqliteQuery(this, statement);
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

    public SqliteQuery(SqliteDatabase database, IntPtr statement)
    {
        this.database = database;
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

    public JsonValue Json(int column)
    {
        byte[] bytes = Bytes(column);
        return bytes == null ? default(JsonValue) : JsonValue.Parse(bytes);
    }

    public void Dispose()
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
    [DllImport(LIBRARY)] static extern int sqlite3_finalize(IntPtr statement);
}
