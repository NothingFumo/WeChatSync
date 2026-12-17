using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// 微信同源 SQLCipher（sqlcipher.dll）P/Invoke 封装。
    /// 裸 SQLite C API：解密（sqlite3_key）、任意 SQL（prepare/step/exec）、
    /// 触发器 DDL（OLD/NEW 引用完整支持）。
    /// 连接句柄生命周期由 <see cref="SqlcipherConnection"/> 管理；
    /// 行级 worker 与防撤回部署各自持有独立连接（WAL 多连接并发安全）。
    /// </summary>
    internal static class SqlcipherInterop
    {
        public const int Ok = 0;
        public const int Row = 100;   // SQLITE_ROW
        public const int Done = 101;  // SQLITE_DONE
        public const int OpenReadWrite = 0x2; // READWRITE（无 CREATE：TOCTOU 下文件消失不建空文件）

        // 路径以 UTF-8 byte[] 传入（DllImport string 默认 ANSI，中文路径会打不开库）
        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, string vfs);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_close_v2(IntPtr db);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_key(IntPtr db, byte[] key, int n);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, out IntPtr tail);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_step(IntPtr stmt);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_finalize(IntPtr stmt);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_column_count(IntPtr stmt);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr sqlite3_column_name(IntPtr stmt, int iCol);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_column_type(IntPtr stmt, int iCol);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern long sqlite3_column_int64(IntPtr stmt, int iCol);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern double sqlite3_column_double(IntPtr stmt, int iCol);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr sqlite3_column_text(IntPtr stmt, int iCol);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_column_bytes(IntPtr stmt, int iCol);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr sqlite3_column_blob(IntPtr stmt, int iCol);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr sqlite3_errmsg(IntPtr db);

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr arg, out IntPtr errmsg);

        public const int Integer = 1;   // SQLITE_INTEGER
        public const int Float = 2;     // SQLITE_FLOAT
        public const int Text = 3;      // SQLITE_TEXT
        public const int Blob = 4;      // SQLITE_BLOB
        public const int Null = 5;      // SQLITE_NULL

        public static byte[] ToUtf8Z(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            var result = new byte[bytes.Length + 1];
            Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
            return result;
        }

        public static string PtrToStringUtf8(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return null;
            var length = 0;
            while (Marshal.ReadByte(ptr, length) != 0) length++;
            var bytes = new byte[length];
            Marshal.Copy(ptr, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        /// <summary>执行无返回 SQL（DDL/DML），失败返回错误信息（成功返回 null）。</summary>
        public static string Execute(IntPtr db, string sql)
        {
            IntPtr err;
            var rc = sqlite3_exec(db, ToUtf8Z(sql), IntPtr.Zero, IntPtr.Zero, out err);
            if (rc == Ok) return null;
            var message = err != IntPtr.Zero ? PtrToStringUtf8(err) : ("code=" + rc);
            if (err != IntPtr.Zero) sqlite3_free(err);
            return message;
        }

        [DllImport("sqlcipher.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void sqlite3_free(IntPtr ptr);

        /// <summary>
        /// 执行查询返回行数组（列名 → 值）。
        /// 失败抛 <see cref="SqlcipherException"/>（连接失效/库损坏必须显式暴露，
        /// 否则会被静默成"无新行"造成数据丢失）。
        /// </summary>
        public static List<Dictionary<string, object>> Query(IntPtr db, string sql)
        {
            var rows = new List<Dictionary<string, object>>();
            IntPtr stmt, tail;
            var rc = sqlite3_prepare_v2(db, ToUtf8Z(sql), -1, out stmt, out tail);
            if (rc != Ok)
            {
                throw new SqlcipherException("查询准备失败: " + PtrToStringUtf8(sqlite3_errmsg(db)), rc);
            }
            try
            {
                var columnCount = sqlite3_column_count(stmt);
                var columnNames = new string[columnCount];
                for (var i = 0; i < columnCount; i++)
                {
                    columnNames[i] = PtrToStringUtf8(sqlite3_column_name(stmt, i)) ?? "col" + i;
                }
                while (true)
                {
                    var stepRc = sqlite3_step(stmt);
                    if (stepRc == Done)
                    {
                        break;
                    }
                    if (stepRc != Row)
                    {
                        throw new SqlcipherException("查询执行失败: " + PtrToStringUtf8(sqlite3_errmsg(db)), stepRc);
                    }
                    var row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < columnCount; i++)
                    {
                        row[columnNames[i]] = ReadColumnValue(stmt, i);
                    }
                    rows.Add(row);
                }
                return rows;
            }
            finally
            {
                sqlite3_finalize(stmt);
            }
        }

        private static object ReadColumnValue(IntPtr stmt, int iCol)
        {
            switch (sqlite3_column_type(stmt, iCol))
            {
                case Integer:
                    return SqlValue.Integer(sqlite3_column_int64(stmt, iCol));
                case Float:
                    return SqlValue.Real(sqlite3_column_double(stmt, iCol));
                case Text:
                    var text = PtrToStringUtf8(sqlite3_column_text(stmt, iCol));
                    return text == null ? SqlValue.Null() : SqlValue.Text(text);
                case Blob:
                    // BLOB 以 base64 无损传输（协议 v2 的 b 类型）
                    var length = sqlite3_column_bytes(stmt, iCol);
                    var ptr = sqlite3_column_blob(stmt, iCol);
                    if (length <= 0 || ptr == IntPtr.Zero) return SqlValue.Null();
                    var bytes = new byte[length];
                    Marshal.Copy(ptr, bytes, 0, length);
                    return SqlValue.Blob(bytes);
                default:
                    return SqlValue.Null();
            }
        }
    }

    /// <summary>
    /// SQLCipher 连接：打开 + 密钥。每个连接只保留当前一个数据库句柄，切库即关闭已有库；
    /// 避免 SQLite 原生页缓存随打开过的数据库数量累积到数十 MB。
    /// sqlite3 连接非线程安全：行级 worker 与防撤回部署各自持有独立连接，
    /// 单线程串行访问；多连接并发读同一库由 WAL 保证安全。
    /// </summary>
    internal sealed class SqlcipherConnection : IDisposable
    {
        private readonly Dictionary<string, IntPtr> _databases = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
        private readonly byte[] _keyBytes;
        private bool _disposed;

        private SqlcipherConnection(byte[] keyBytes)
        {
            _keyBytes = keyBytes;
        }

        /// <summary>打开会话库（加密验证 + 缓存），业务库按路径懒打开。</summary>
        public static SqlcipherConnection Open(string sessionDbPath, string hexKey)
        {
            var keyBytes = HexToBytes(hexKey);
            if (keyBytes.Length != 32)
            {
                throw new SqlcipherException("dbKey 必须是 32 字节", -1);
            }
            var connection = new SqlcipherConnection(keyBytes);
            try
            {
                connection.GetDatabase(sessionDbPath);
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        /// <summary>按路径取连接（懒打开 + 密钥）；会话库路径归一化。</summary>
        public IntPtr GetDatabase(string dbPath)
        {
            var path = NormalizePath(dbPath);
            IntPtr db;
            if (_databases.TryGetValue(path, out db))
            {
                return db;
            }
            // 单活句柄：切到新库前关闭已有库，释放其 SQLCipher 原生页缓存/文件句柄
            CloseAllDatabases();
            IntPtr opened;
            var rc = SqlcipherInterop.sqlite3_open_v2(SqlcipherInterop.ToUtf8Z(path), out opened, SqlcipherInterop.OpenReadWrite, null);
            if (rc != SqlcipherInterop.Ok)
            {
                throw new SqlcipherException("数据库打开失败: " + path, rc);
            }
            rc = SqlcipherInterop.sqlite3_key(opened, _keyBytes, _keyBytes.Length);
            if (rc != SqlcipherInterop.Ok)
            {
                SqlcipherInterop.sqlite3_close_v2(opened);
                throw new SqlcipherException("密钥应用失败: " + path, rc);
            }
            // 与微信写库并发时的锁等待上限（防撤回 DDL 与微信写互斥）
            SqlcipherInterop.Execute(opened, "PRAGMA busy_timeout = 5000;");
            // 页缓存上限 512KB，避免单个库默认 2MB 页缓存之外再叠加临时分配
            SqlcipherInterop.Execute(opened, "PRAGMA cache_size = -512;");
            _databases[path] = opened;
            return opened;
        }

        private void CloseAllDatabases()
        {
            foreach (var db in _databases.Values)
            {
                try
                {
                    SqlcipherInterop.sqlite3_close_v2(db);
                }
                catch
                {
                }
            }
            _databases.Clear();
        }

        private static string NormalizePath(string path)
        {
            return (path ?? string.Empty).Replace('/', '\\');
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CloseAllDatabases();
        }

        private static byte[] HexToBytes(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            }
            return bytes;
        }
    }

    /// <summary>sqlcipher native 调用失败。</summary>
    internal sealed class SqlcipherException : Exception
    {
        public int Code { get; private set; }

        public SqlcipherException(string message, int code)
            : base(message + " code=" + code)
        {
            Code = code;
        }
    }
}
