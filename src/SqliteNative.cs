using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace KokomiCollector
{
    public sealed class SqliteException : Exception
    {
        public int Code { get; private set; }
        public SqliteException(int code, string msg) : base(string.Format("SQLite error ({0}): {1}", code, msg))
        {
            Code = code;
        }
    }

    public sealed class SqliteDb : IDisposable
    {
        private const string DLL = "winsqlite3.dll";
        private const int SQLITE_OK = 0;
        private const int SQLITE_ROW = 100;
        private const int SQLITE_DONE = 101;
        private const int SQLITE_INTEGER = 1;
        private const int SQLITE_FLOAT = 2;
        private const int SQLITE_TEXT = 3;
        private const int SQLITE_BLOB = 4;
        private const int SQLITE_NULL = 5;
        private const int SQLITE_UTF8 = 1;
        private const int SQLITE_OPEN_READWRITE = 0x00000002;
        private const int SQLITE_OPEN_CREATE = 0x00000004;
        private const int SQLITE_OPEN_FULLMUTEX = 0x00010000;
        private static readonly IntPtr SQLITE_TRANSIENT = new IntPtr(-1);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SqliteScalarFunc(IntPtr ctx, int argc, IntPtr argv);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] filename, out IntPtr ppDb, int flags, IntPtr zVfs);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close_v2(IntPtr db);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr arg, out IntPtr errmsg);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sqlite3_free(IntPtr ptr);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] zSql, int nByte, out IntPtr ppStmt, out IntPtr pzTail);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr stmt);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr stmt);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_null(IntPtr stmt, int idx);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_int64(IntPtr stmt, int idx, long val);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_double(IntPtr stmt, int idx, double val);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_text(IntPtr stmt, int idx, byte[] val, int nBytes, IntPtr destructor);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_blob(IntPtr stmt, int idx, byte[] val, int nBytes, IntPtr destructor);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_count(IntPtr stmt);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_name(IntPtr stmt, int iCol);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_type(IntPtr stmt, int iCol);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern long sqlite3_column_int64(IntPtr stmt, int iCol);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern double sqlite3_column_double(IntPtr stmt, int iCol);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr stmt, int iCol);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_blob(IntPtr stmt, int iCol);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_bytes(IntPtr stmt, int iCol);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_changes(IntPtr db);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern long sqlite3_last_insert_rowid(IntPtr db);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_errmsg(IntPtr db);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_create_function_v2(
            IntPtr db, byte[] zFunctionName, int nArg, int eTextRep, IntPtr pApp,
            SqliteScalarFunc xFunc, IntPtr xStep, IntPtr xFinal, IntPtr xDestroy);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_value_type(IntPtr val);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_value_text(IntPtr val);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_value_bytes(IntPtr val);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_value_int(IntPtr val);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sqlite3_result_int(IntPtr ctx, int val);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_backup_init(IntPtr pDest, byte[] zDestName, IntPtr pSource, byte[] zSourceName);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_backup_step(IntPtr pBackup, int nPage);

        [DllImport(DLL, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_backup_finish(IntPtr pBackup);

        private IntPtr _db;
        private readonly object _sync = new object();
        private readonly List<SqliteScalarFunc> _pinnedFuncs = new List<SqliteScalarFunc>();

        public object SyncRoot { get { return _sync; } }

        public SqliteDb(string path)
        {
            byte[] pathBytes = ToUtf8Z(path);
            int rc = sqlite3_open_v2(pathBytes, out _db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX, IntPtr.Zero);
            if (rc != SQLITE_OK)
            {
                string err = _db != IntPtr.Zero ? GetErrMsg(_db) : "open failed";
                if (_db != IntPtr.Zero) { sqlite3_close_v2(_db); _db = IntPtr.Zero; }
                throw new SqliteException(rc, err);
            }
            sqlite3_busy_timeout(_db, 30000);
        }

        private static byte[] ToUtf8Z(string s)
        {
            if (s == null) return new byte[] { 0 };
            int n = Encoding.UTF8.GetByteCount(s);
            byte[] buf = new byte[n + 1];
            Encoding.UTF8.GetBytes(s, 0, s.Length, buf, 0);
            buf[n] = 0;
            return buf;
        }

        private static string PtrToUtf8(IntPtr ptr, int byteLen)
        {
            if (ptr == IntPtr.Zero || byteLen <= 0) return "";
            byte[] buf = new byte[byteLen];
            Marshal.Copy(ptr, buf, 0, byteLen);
            return Encoding.UTF8.GetString(buf);
        }

        private static string PtrToUtf8Z(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return "";
            int len = 0;
            while (Marshal.ReadByte(ptr, len) != 0) len++;
            if (len == 0) return "";
            byte[] buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        private static string GetErrMsg(IntPtr db)
        {
            return PtrToUtf8Z(sqlite3_errmsg(db));
        }

        private static string ReadValStr(IntPtr valPtr)
        {
            if (valPtr == IntPtr.Zero) return null;
            if (sqlite3_value_type(valPtr) == SQLITE_NULL) return null;
            IntPtr p = sqlite3_value_text(valPtr);
            int n = sqlite3_value_bytes(valPtr);
            return PtrToUtf8(p, n);
        }

        public void RegisterTermMatch()
        {
            lock (_sync)
            {
                SqliteScalarFunc fn = delegate(IntPtr ctx, int argc, IntPtr argv)
                {
                    try
                    {
                        if (argc < 8)
                        {
                            sqlite3_result_int(ctx, 0);
                            return;
                        }
                        int ptrSize = IntPtr.Size;
                        string pattern = ReadValStr(Marshal.ReadIntPtr(argv, 6 * ptrSize));
                        if (string.IsNullOrEmpty(pattern))
                        {
                            sqlite3_result_int(ctx, 0);
                            return;
                        }
                        bool exact = sqlite3_value_int(Marshal.ReadIntPtr(argv, 7 * ptrSize)) != 0;
                        string normPat = SearchTerms.NormLoose(pattern);
                        if (normPat.Length == 0)
                        {
                            sqlite3_result_int(ctx, 0);
                            return;
                        }
                        // Lazily decode columns 0..5 and short-circuit on first match!
                        int hit = 0;
                        for (int col = 0; col < 6; col++)
                        {
                            string field = ReadValStr(Marshal.ReadIntPtr(argv, col * ptrSize));
                            if (!string.IsNullOrEmpty(field) && SearchTerms.TermInTextNormPattern(field, normPat, exact))
                            {
                                hit = 1;
                                break;
                            }
                        }
                        sqlite3_result_int(ctx, hit);
                    }
                    catch
                    {
                        sqlite3_result_int(ctx, 0);
                    }
                };
                _pinnedFuncs.Add(fn);
                int rc = sqlite3_create_function_v2(_db, ToUtf8Z("TERM_MATCH"), 8, SQLITE_UTF8, IntPtr.Zero, fn, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (rc != SQLITE_OK)
                    throw new SqliteException(rc, GetErrMsg(_db));
            }
        }

        public void ExecScript(string sql)
        {
            lock (_sync)
            {
                IntPtr errmsg;
                int rc = sqlite3_exec(_db, ToUtf8Z(sql), IntPtr.Zero, IntPtr.Zero, out errmsg);
                if (rc != SQLITE_OK)
                {
                    string msg = errmsg != IntPtr.Zero ? PtrToUtf8Z(errmsg) : GetErrMsg(_db);
                    if (errmsg != IntPtr.Zero) sqlite3_free(errmsg);
                    throw new SqliteException(rc, msg);
                }
            }
        }

        private IntPtr PrepareAndBind(string sql, object[] args)
        {
            byte[] sqlBytes = ToUtf8Z(sql);
            IntPtr stmt;
            IntPtr tail;
            int rc = sqlite3_prepare_v2(_db, sqlBytes, sqlBytes.Length - 1, out stmt, out tail);
            if (rc != SQLITE_OK)
                throw new SqliteException(rc, GetErrMsg(_db) + " | SQL: " + sql);

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    int idx = i + 1;
                    object v = args[i];
                    if (v == null || v == DBNull.Value)
                    {
                        rc = sqlite3_bind_null(stmt, idx);
                    }
                    else if (v is bool)
                    {
                        rc = sqlite3_bind_int64(stmt, idx, ((bool)v) ? 1L : 0L);
                    }
                    else if (v is int)
                    {
                        rc = sqlite3_bind_int64(stmt, idx, (int)v);
                    }
                    else if (v is long)
                    {
                        rc = sqlite3_bind_int64(stmt, idx, (long)v);
                    }
                    else if (v is short)
                    {
                        rc = sqlite3_bind_int64(stmt, idx, (short)v);
                    }
                    else if (v is byte)
                    {
                        rc = sqlite3_bind_int64(stmt, idx, (byte)v);
                    }
                    else if (v is double)
                    {
                        rc = sqlite3_bind_double(stmt, idx, (double)v);
                    }
                    else if (v is float)
                    {
                        rc = sqlite3_bind_double(stmt, idx, (float)v);
                    }
                    else if (v is decimal)
                    {
                        rc = sqlite3_bind_double(stmt, idx, (double)(decimal)v);
                    }
                    else if (v is byte[])
                    {
                        byte[] blob = (byte[])v;
                        rc = sqlite3_bind_blob(stmt, idx, blob, blob.Length, SQLITE_TRANSIENT);
                    }
                    else
                    {
                        string s = v.ToString();
                        byte[] utf8 = Encoding.UTF8.GetBytes(s);
                        rc = sqlite3_bind_text(stmt, idx, utf8, utf8.Length, SQLITE_TRANSIENT);
                    }
                    if (rc != SQLITE_OK)
                    {
                        sqlite3_finalize(stmt);
                        throw new SqliteException(rc, GetErrMsg(_db));
                    }
                }
            }
            return stmt;
        }

        private static object ReadColumn(IntPtr stmt, int col)
        {
            int t = sqlite3_column_type(stmt, col);
            switch (t)
            {
                case SQLITE_NULL:
                    return null;
                case SQLITE_INTEGER:
                    return sqlite3_column_int64(stmt, col);
                case SQLITE_FLOAT:
                    return sqlite3_column_double(stmt, col);
                case SQLITE_TEXT:
                    return PtrToUtf8(sqlite3_column_text(stmt, col), sqlite3_column_bytes(stmt, col));
                case SQLITE_BLOB:
                    int n = sqlite3_column_bytes(stmt, col);
                    if (n <= 0) return new byte[0];
                    byte[] b = new byte[n];
                    Marshal.Copy(sqlite3_column_blob(stmt, col), b, 0, n);
                    return b;
                default:
                    return null;
            }
        }

        public int ExecuteNonQuery(string sql, params object[] args)
        {
            lock (_sync)
            {
                IntPtr stmt = PrepareAndBind(sql, args);
                try
                {
                    int rc = sqlite3_step(stmt);
                    if (rc != SQLITE_DONE && rc != SQLITE_ROW)
                        throw new SqliteException(rc, GetErrMsg(_db));
                    return sqlite3_changes(_db);
                }
                finally
                {
                    sqlite3_finalize(stmt);
                }
            }
        }

        public long LastInsertRowId()
        {
            lock (_sync)
            {
                return sqlite3_last_insert_rowid(_db);
            }
        }

        public object QueryScalar(string sql, params object[] args)
        {
            lock (_sync)
            {
                IntPtr stmt = PrepareAndBind(sql, args);
                try
                {
                    int rc = sqlite3_step(stmt);
                    if (rc == SQLITE_ROW)
                        return ReadColumn(stmt, 0);
                    if (rc == SQLITE_DONE)
                        return null;
                    throw new SqliteException(rc, GetErrMsg(_db));
                }
                finally
                {
                    sqlite3_finalize(stmt);
                }
            }
        }

        public long QueryLong(string sql, params object[] args)
        {
            object v = QueryScalar(sql, args);
            if (v == null) return 0;
            if (v is long) return (long)v;
            if (v is double) return (long)(double)v;
            long res;
            return long.TryParse(v.ToString(), out res) ? res : 0;
        }

        public string QueryString(string sql, params object[] args)
        {
            object v = QueryScalar(sql, args);
            return v == null ? null : v.ToString();
        }

        public List<Dictionary<string, object>> QueryRows(string sql, params object[] args)
        {
            lock (_sync)
            {
                var list = new List<Dictionary<string, object>>();
                IntPtr stmt = PrepareAndBind(sql, args);
                try
                {
                    int cols = sqlite3_column_count(stmt);
                    string[] names = new string[cols];
                    for (int i = 0; i < cols; i++)
                        names[i] = PtrToUtf8Z(sqlite3_column_name(stmt, i));

                    while (true)
                    {
                        int rc = sqlite3_step(stmt);
                        if (rc == SQLITE_ROW)
                        {
                            var row = new Dictionary<string, object>(cols, StringComparer.Ordinal);
                            for (int i = 0; i < cols; i++)
                                row[names[i]] = ReadColumn(stmt, i);
                            list.Add(row);
                        }
                        else if (rc == SQLITE_DONE)
                        {
                            break;
                        }
                        else
                        {
                            throw new SqliteException(rc, GetErrMsg(_db));
                        }
                    }
                    return list;
                }
                finally
                {
                    sqlite3_finalize(stmt);
                }
            }
        }

        public List<object[]> QueryArrays(string sql, params object[] args)
        {
            lock (_sync)
            {
                var list = new List<object[]>();
                IntPtr stmt = PrepareAndBind(sql, args);
                try
                {
                    int cols = sqlite3_column_count(stmt);
                    while (true)
                    {
                        int rc = sqlite3_step(stmt);
                        if (rc == SQLITE_ROW)
                        {
                            object[] row = new object[cols];
                            for (int i = 0; i < cols; i++)
                                row[i] = ReadColumn(stmt, i);
                            list.Add(row);
                        }
                        else if (rc == SQLITE_DONE)
                        {
                            break;
                        }
                        else
                        {
                            throw new SqliteException(rc, GetErrMsg(_db));
                        }
                    }
                    return list;
                }
                finally
                {
                    sqlite3_finalize(stmt);
                }
            }
        }

        public Dictionary<string, object> QuerySingleRow(string sql, params object[] args)
        {
            var rows = QueryRows(sql, args);
            return rows.Count > 0 ? rows[0] : null;
        }

        public void Begin()
        {
            ExecuteNonQuery("BEGIN");
        }

        public void Commit()
        {
            ExecuteNonQuery("COMMIT");
        }

        public void Rollback()
        {
            try { ExecuteNonQuery("ROLLBACK"); } catch { }
        }

        public void BackupTo(string destPath)
        {
            lock (_sync)
            {
                using (var dst = new SqliteDb(destPath))
                {
                    byte[] mainName = ToUtf8Z("main");
                    IntPtr bk = sqlite3_backup_init(dst._db, mainName, _db, mainName);
                    if (bk == IntPtr.Zero)
                        throw new SqliteException(-1, GetErrMsg(dst._db));
                    try
                    {
                        int rc = sqlite3_backup_step(bk, -1);
                        if (rc != SQLITE_DONE)
                            throw new SqliteException(rc, GetErrMsg(dst._db));
                    }
                    finally
                    {
                        sqlite3_backup_finish(bk);
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_db != IntPtr.Zero)
                {
                    sqlite3_close_v2(_db);
                    _db = IntPtr.Zero;
                }
            }
        }
    }
}
