using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace WeChatSync
{
    /// <summary>
    /// 从 WCDB 查询出的单行增量数据。服务端收到的是数据库相对路径、表名、rowid 和列值集合。
    /// </summary>
    public sealed class DatabaseSyncedRow
    {
        public string DatabaseRelativePath { get; set; }
        public string TableName { get; set; }
        public long RowId { get; set; }
        public IDictionary<string, object> Values { get; set; }

        /// <summary>
        /// 转成上传协议使用的 JSON 形状，路径统一为正斜杠以避免 Windows 分隔符泄漏到服务端。
        /// </summary>
        public IDictionary<string, object> ToJsonObject()
        {
            return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                { "databaseRelativePath", (DatabaseRelativePath ?? string.Empty).Replace('\\', '/') },
                { "table", TableName ?? string.Empty },
                { "rowid", RowId },
                { "values", Values ?? new Dictionary<string, object>() }
            };
        }

        /// <summary>
        /// 转成服务端写 SQLite 的行形状：rowid 作为隐藏主键进入 values，便于幂等 upsert。
        /// </summary>
        public IDictionary<string, object> ToChangeRowObject()
        {
            var values = Values == null
                ? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, object>(Values, StringComparer.OrdinalIgnoreCase);
            if (!values.ContainsKey("rowid"))
            {
                values["rowid"] = RowId;
            }
            return values;
        }
    }

    /// <summary>
    /// 每张表独立推进 rowid 水位，避免某个表的大批量同步阻塞同库其他表的进度。
    /// </summary>
    public sealed class DatabaseRowWatermark
    {
        public string AccountId { get; set; }
        public string DatabaseRelativePath { get; set; }
        public string TableName { get; set; }
        public long RowId { get; set; }

        public string GetKey()
        {
            return BuildKey(AccountId, DatabaseRelativePath, TableName);
        }

        public static string BuildKey(string accountId, string databaseRelativePath, string tableName)
        {
            return string.Join(
                "/",
                accountId ?? string.Empty,
                (databaseRelativePath ?? string.Empty).Replace('\\', '/'),
                tableName ?? string.Empty);
        }
    }

    public sealed class DatabaseRowReadResult
    {
        public bool Success { get; set; }
        public IList<string> SchemaSqls { get; set; }
        public IList<DatabaseSyncedRow> Rows { get; set; }
        public IList<DatabaseRowWatermark> Watermarks { get; set; }
        public bool HasMoreRows { get; set; }
        public string Error { get; set; }

        public static DatabaseRowReadResult Ok(
            IList<DatabaseSyncedRow> rows,
            IList<DatabaseRowWatermark> watermarks,
            bool hasMoreRows,
            IList<string> schemaSqls = null)
        {
            return new DatabaseRowReadResult
            {
                Success = true,
                SchemaSqls = schemaSqls ?? new List<string>(),
                Rows = rows ?? new List<DatabaseSyncedRow>(),
                Watermarks = watermarks ?? new List<DatabaseRowWatermark>(),
                HasMoreRows = hasMoreRows
            };
        }

        public static DatabaseRowReadResult Fail(string error)
        {
            return new DatabaseRowReadResult
            {
                Success = false,
                SchemaSqls = new List<string>(),
                Rows = new List<DatabaseSyncedRow>(),
                Watermarks = new List<DatabaseRowWatermark>(),
                Error = error
            };
        }
    }

    public interface IDatabaseRowReader
    {
        Task<DatabaseRowReadResult> ReadRowsAsync(
            DatabaseSyncItem item,
            IDatabaseRowCursorStore cursorStore,
            int maxRows,
            CancellationToken cancellationToken);
    }

    public interface IDatabaseRowCursorStore
    {
        long GetLastRowId(string accountId, string databaseRelativePath, string tableName);
        void MarkSynced(IEnumerable<DatabaseRowWatermark> watermarks);
    }

    public interface IDatabaseKeyProvider
    {
        string GetKey(string accountId);
        bool HasKey(string accountId);
    }

    /// <summary>
    /// 运行期数据库 key 仓库。key 不落盘，重启后需要重新由授权来源补齐。
    /// </summary>
    public sealed class InMemoryDatabaseKeyProvider : IDatabaseKeyProvider
    {
        private readonly object _lockObj = new object();
        private readonly Dictionary<string, string> _keysByAccountId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public string GetKey(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return null;
            lock (_lockObj)
            {
                string key;
                return _keysByAccountId.TryGetValue(accountId, out key) ? key : null;
            }
        }

        public bool HasKey(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return false;
            lock (_lockObj)
            {
                return _keysByAccountId.ContainsKey(accountId);
            }
        }

        public void SetKey(string accountId, string key)
        {
            if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(key)) return;
            lock (_lockObj)
            {
                _keysByAccountId[accountId] = key.Trim();
            }
        }
    }

    /// <summary>
    /// 用文本文件持久化每个账号/数据库/表的 rowid 游标，确保重启后继续读新增行。
    /// </summary>
    public sealed class DatabaseRowCursorStore : IDatabaseRowCursorStore
    {
        private readonly string _path;
        private readonly object _lockObj = new object();
        private readonly Dictionary<string, long> _cursors;

        public DatabaseRowCursorStore(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Cursor path is required.", "path");
            _path = path;
            _cursors = Load();
        }

        public long GetLastRowId(string accountId, string databaseRelativePath, string tableName)
        {
            var key = DatabaseRowWatermark.BuildKey(accountId, databaseRelativePath, tableName);
            lock (_lockObj)
            {
                long rowId;
                return _cursors.TryGetValue(key, out rowId) ? rowId : 0;
            }
        }

        public void MarkSynced(IEnumerable<DatabaseRowWatermark> watermarks)
        {
            if (watermarks == null) return;

            lock (_lockObj)
            {
                foreach (var watermark in watermarks)
                {
                    if (watermark == null || string.IsNullOrWhiteSpace(watermark.TableName)) continue;
                    var key = watermark.GetKey();
                    long existing;
                    if (!_cursors.TryGetValue(key, out existing) || watermark.RowId > existing)
                    {
                        _cursors[key] = watermark.RowId;
                    }
                }

                Save();
            }
        }

        private Dictionary<string, long> Load()
        {
            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(_path)) return result;

            foreach (var line in File.ReadAllLines(_path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split(new[] { '\t' }, 2);
                if (parts.Length != 2) continue;

                long rowId;
                if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out rowId)) continue;

                try
                {
                    var keyBytes = Convert.FromBase64String(parts[1]);
                    var key = Encoding.UTF8.GetString(keyBytes);
                    if (!string.IsNullOrWhiteSpace(key)) result[key] = rowId;
                }
                catch
                {
                    // 单行损坏不影响其他表的游标恢复，下一次成功上传会重写整个文件。
                }
            }

            return result;
        }

        private void Save()
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var lines = _cursors
                .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                .Select(item => string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}\t{1}",
                    item.Value,
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(item.Key))));
            File.WriteAllLines(_path, lines);
        }
    }

    /// <summary>
    /// 通过 sqlcipher.dll 打开微信账号数据库，并把新增 rowid 行转成同步协议中的 JSON rows。
    /// </summary>
    public sealed class WcdbDatabaseRowReader : IDatabaseRowReader
    {
        private const string RowIdAlias = "__wechatsync_sync_rowid_39813";
        // WCDB native 侧有全局 init/shutdown 生命周期，这里串行化调用避免并发关闭彼此的 handle。
        private static readonly object NativeLock = new object();
        private readonly IDatabaseKeyProvider _keyProvider;
        private readonly JavaScriptSerializer _jsonSerializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        public WcdbDatabaseRowReader(IDatabaseKeyProvider keyProvider)
        {
            if (keyProvider == null) throw new ArgumentNullException("keyProvider");
            _keyProvider = keyProvider;
        }

        public Task<DatabaseRowReadResult> ReadRowsAsync(
            DatabaseSyncItem item,
            IDatabaseRowCursorStore cursorStore,
            int maxRows,
            CancellationToken cancellationToken)
        {
            return Task.Run(() => ReadRows(item, cursorStore, maxRows, cancellationToken), cancellationToken);
        }

        private DatabaseRowReadResult ReadRows(
            DatabaseSyncItem item,
            IDatabaseRowCursorStore cursorStore,
            int maxRows,
            CancellationToken cancellationToken)
        {
            if (item == null) return DatabaseRowReadResult.Fail("Database sync item is required.");
            if (string.IsNullOrWhiteSpace(item.AccountDirectoryPath) || !Directory.Exists(item.AccountDirectoryPath))
            {
                return DatabaseRowReadResult.Fail("Account directory does not exist.");
            }
            if (string.IsNullOrWhiteSpace(item.PrimaryDatabasePath) || !File.Exists(item.PrimaryDatabasePath))
            {
                return DatabaseRowReadResult.Fail("Primary database file does not exist: " + item.PrimaryDatabasePath);
            }

            var key = _keyProvider.GetKey(item.AccountId);
            if (string.IsNullOrWhiteSpace(key))
            {
                return DatabaseRowReadResult.Fail("Database key is not available for account: " + item.AccountId);
            }

            var limit = maxRows > 0 ? maxRows : 1000;
            cancellationToken.ThrowIfCancellationRequested();

            lock (NativeLock)
            {
                var handle = 0L;
                try
                {
                    var nativeDirectory = Path.Combine(Path.GetTempPath(), "WeChatSync", "native", "x64", "wcdb");
                    if (protectionCode != 0)
                    {
                        return DatabaseRowReadResult.Fail("WCDB protection initialization failed: " + protectionCode);
                    }

                    var initCode = WcdbNativeApi.WcdbInit();
                    if (initCode != 0)
                    {
                        return DatabaseRowReadResult.Fail("WCDB initialization failed: " + initCode);
                    }

                    // account open 依赖 session.db，打开后再按 kind/path 查询其他业务库。
                    var sessionDbPath = FindSessionDb(Path.Combine(item.AccountDirectoryPath, "db_storage"));
                    if (string.IsNullOrWhiteSpace(sessionDbPath))
                    {
                        return DatabaseRowReadResult.Fail("session.db was not found under db_storage.");
                    }

                    var openCode = WcdbNativeApi.WcdbOpenAccount(ToUtf8Z(sessionDbPath), ToUtf8Z(key), out handle);
                    if (openCode != 0 || handle <= 0)
                    {
                        return DatabaseRowReadResult.Fail("WCDB account open failed: " + openCode);
                    }

                    TrySetMyWxid(handle, item.AccountId);

                    var result = ReadRowsFromOpenHandle(handle, item, cursorStore, limit, cancellationToken);
                    return result;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return DatabaseRowReadResult.Fail(ex.Message);
                }
                finally
                {
                    try
                    {
                        WcdbNativeApi.WcdbShutdown();
                    }
                    catch
                    {
                    }
                }
            }
        }

        private DatabaseRowReadResult ReadRowsFromOpenHandle(
            long handle,
            DatabaseSyncItem item,
            IDatabaseRowCursorStore cursorStore,
            int maxRows,
            CancellationToken cancellationToken)
        {
            var dbKind = InferDatabaseKind(item.DatabaseRelativePath);
            var dbPath = item.PrimaryDatabasePath;
            // 先枚举普通表，再逐表按 rowid 增量读取；WITHOUT ROWID 表没有稳定游标，先跳过。
            var tablesResult = ExecQuery(
                handle,
                dbKind,
                dbPath,
                "SELECT name, sql FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name");

            if (!tablesResult.Success)
            {
                return DatabaseRowReadResult.Fail(tablesResult.Error);
            }

            var rows = new List<DatabaseSyncedRow>();
            var schemaSqls = new List<string>();
            var tableWatermarks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var hasMoreRows = false;
            var tables = tablesResult.Rows;

            foreach (var tableRow in tables)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count >= maxRows)
                {
                    hasMoreRows = true;
                    break;
                }

                var tableName = ConvertToString(GetValue(tableRow, "name"));
                if (string.IsNullOrWhiteSpace(tableName)) continue;
                var tableSchemaSql = ConvertToString(GetValue(tableRow, "sql"));
                if (!string.IsNullOrWhiteSpace(tableSchemaSql))
                {
                    schemaSqls.Add(tableSchemaSql);
                }
                if (IsWithoutRowIdTable(tableSchemaSql)) continue;

                // 多读一行用于判断是否还有后续批次，实际上传仍裁剪回 remaining 条。
                var lastRowId = cursorStore == null
                    ? 0
                    : cursorStore.GetLastRowId(item.AccountId, item.DatabaseRelativePath, tableName);
                var remaining = maxRows - rows.Count;
                var sql = string.Format(
                    CultureInfo.InvariantCulture,
                    "SELECT rowid AS \"{0}\", * FROM {1} WHERE rowid > {2} ORDER BY rowid ASC LIMIT {3}",
                    RowIdAlias,
                    QuoteIdentifier(tableName),
                    lastRowId,
                    remaining + 1);
                var tableRowsResult = ExecQuery(handle, dbKind, dbPath, sql);
                if (!tableRowsResult.Success)
                {
                    continue;
                }

                var tableRows = tableRowsResult.Rows;
                if (tableRows.Count > remaining)
                {
                    hasMoreRows = true;
                    tableRows = tableRows.Take(remaining).ToList();
                }

                foreach (var rawRow in tableRows)
                {
                    long rowId;
                    if (!TryGetRowId(rawRow, out rowId)) continue;

                    var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in rawRow)
                    {
                        if (string.Equals(pair.Key, RowIdAlias, StringComparison.OrdinalIgnoreCase)) continue;
                        values[pair.Key] = NormalizeJsonValue(pair.Value);
                    }

                    rows.Add(new DatabaseSyncedRow
                    {
                        DatabaseRelativePath = item.DatabaseRelativePath,
                        TableName = tableName,
                        RowId = rowId,
                        Values = values
                    });

                    // 上传成功后才会持久化 watermarks；读取成功但上传失败不会推进水位。
                    long currentMax;
                    if (!tableWatermarks.TryGetValue(tableName, out currentMax) || rowId > currentMax)
                    {
                        tableWatermarks[tableName] = rowId;
                    }
                }

                if (rows.Count >= maxRows)
                {
                    hasMoreRows = true;
                    break;
                }
            }

            var watermarks = tableWatermarks
                .Select(itemWatermark => new DatabaseRowWatermark
                {
                    AccountId = item.AccountId,
                    DatabaseRelativePath = item.DatabaseRelativePath,
                    TableName = itemWatermark.Key,
                    RowId = itemWatermark.Value
                })
                .ToList();

            return DatabaseRowReadResult.Ok(rows, watermarks, hasMoreRows, schemaSqls);
        }


        private QueryRowsResult ExecQuery(long handle, string kind, string path, string sql)
        {
            IntPtr jsonPtr;
            // sqlcipher 约定查询结果以 UTF-8 JSON 字符串返回，托管侧负责释放 native 分配的字符串。
            var result = WcdbNativeApi.WcdbExecQuery(
                handle,
                ToUtf8Z(kind),
                ToUtf8Z(path ?? string.Empty),
                ToUtf8Z(sql),
                out jsonPtr);

            if (result != 0 || jsonPtr == IntPtr.Zero)
            {
                return QueryRowsResult.Fail("WCDB query failed: " + result);
            }

            try
            {
                var json = PtrToStringUtf8(jsonPtr);
                var rows = DeserializeRows(json);
                return QueryRowsResult.Ok(rows);
            }
            finally
            {
                WcdbNativeApi.WcdbFreeString(jsonPtr);
            }
        }

        private IList<Dictionary<string, object>> DeserializeRows(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<Dictionary<string, object>>();
            var raw = _jsonSerializer.DeserializeObject(json);
            var array = raw as object[];
            if (array == null) return new List<Dictionary<string, object>>();

            var rows = new List<Dictionary<string, object>>();
            foreach (var item in array)
            {
                var dictionary = item as IDictionary<string, object>;
                if (dictionary == null) continue;
                rows.Add(new Dictionary<string, object>(dictionary, StringComparer.OrdinalIgnoreCase));
            }

            return rows;
        }

        private static void TrySetMyWxid(long handle, string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return;
            try
            {
                // 部分 WCDB 视图或函数需要当前 wxid 上下文；失败不阻断普通表读取。
                WcdbNativeApi.WcdbSetMyWxid(handle, ToUtf8Z(accountId));
            }
            catch
            {
            }
        }

        private static string FindSessionDb(string dbStoragePath)
        {
            if (string.IsNullOrWhiteSpace(dbStoragePath) || !Directory.Exists(dbStoragePath)) return null;
            return FindSessionDb(dbStoragePath, 0);
        }

        private static string FindSessionDb(string directory, int depth)
        {
            // 微信目录层级可能随版本变化，限制深度避免异常目录造成大范围递归。
            if (depth > 5) return null;

            try
            {
                foreach (var file in Directory.GetFiles(directory, "session.db", SearchOption.TopDirectoryOnly))
                {
                    return file;
                }

                foreach (var childDirectory in Directory.GetDirectories(directory))
                {
                    var found = FindSessionDb(childDirectory, depth + 1);
                    if (!string.IsNullOrWhiteSpace(found)) return found;
                }
            }
            catch
            {
            }

            return null;
        }

        private static string InferDatabaseKind(string databaseRelativePath)
        {
            // kind 是 sqlcipher 的路由提示；无法识别时用 raw 走最通用的查询路径。
            var normalized = (databaseRelativePath ?? string.Empty).Replace('\\', '/').ToLowerInvariant();
            if (normalized.Contains("/message") || normalized.Contains("/msg/") || Path.GetFileName(normalized).StartsWith("message", StringComparison.OrdinalIgnoreCase))
            {
                return "message";
            }
            if (normalized.Contains("/media") || Path.GetFileName(normalized).StartsWith("media", StringComparison.OrdinalIgnoreCase))
            {
                return "media";
            }
            if (normalized.Contains("/contact/") || normalized.EndsWith("/contact.db"))
            {
                return "contact";
            }
            if (normalized.Contains("/session/") || normalized.EndsWith("/session.db"))
            {
                return "session";
            }
            if (normalized.Contains("/emoticon/") || normalized.Contains("/emotion/") || normalized.EndsWith("/emoticon.db"))
            {
                return "emoticon";
            }
            if (normalized.Contains("/sns/") || normalized.EndsWith("/sns.db"))
            {
                return "sns";
            }
            if (normalized.Contains("/hardlink/") || normalized.EndsWith("/hardlink.db"))
            {
                return "hardlink";
            }

            return "raw";
        }

        private static bool IsWithoutRowIdTable(string schemaSql)
        {
            return !string.IsNullOrWhiteSpace(schemaSql)
                   && schemaSql.IndexOf("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string QuoteIdentifier(string identifier)
        {
            return "\"" + (identifier ?? string.Empty).Replace("\"", "\"\"") + "\"";
        }

        private static object GetValue(IDictionary<string, object> row, string key)
        {
            object value;
            return row != null && row.TryGetValue(key, out value) ? value : null;
        }

        private static string ConvertToString(object value)
        {
            return value == null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static bool TryGetRowId(IDictionary<string, object> row, out long rowId)
        {
            rowId = 0;
            var value = GetValue(row, RowIdAlias);
            if (value == null) return false;
            if (value is long)
            {
                rowId = (long)value;
                return true;
            }
            if (value is int)
            {
                rowId = (int)value;
                return true;
            }
            if (value is decimal)
            {
                rowId = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                return true;
            }
            if (value is double)
            {
                rowId = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                return true;
            }

            return long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out rowId);
        }

        private static object NormalizeJsonValue(object value)
        {
            if (value == null) return null;

            // JavaScriptSerializer 会把 JSON object/array 反序列化为非泛型集合，这里递归归一化方便再次序列化。
            var dictionary = value as IDictionary<string, object>;
            if (dictionary != null)
            {
                var normalized = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in dictionary)
                {
                    normalized[pair.Key] = NormalizeJsonValue(pair.Value);
                }
                return normalized;
            }

            var array = value as object[];
            if (array != null)
            {
                return array.Select(NormalizeJsonValue).ToArray();
            }

            var list = value as ArrayList;
            if (list != null)
            {
                return list.Cast<object>().Select(NormalizeJsonValue).ToArray();
            }

            return value;
        }

        private static byte[] ToUtf8Z(string value)
        {
            // native API 接收 C 风格 UTF-8 字符串，必须显式补 null 终止符。
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            var result = new byte[bytes.Length + 1];
            Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
            return result;
        }

        private static string PtrToStringUtf8(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return string.Empty;
            var length = 0;
            while (Marshal.ReadByte(ptr, length) != 0) length++;
            var bytes = new byte[length];
            Marshal.Copy(ptr, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        private sealed class QueryRowsResult
        {
            public bool Success { get; private set; }
            public IList<Dictionary<string, object>> Rows { get; private set; }
            public string Error { get; private set; }

            public static QueryRowsResult Ok(IList<Dictionary<string, object>> rows)
            {
                return new QueryRowsResult { Success = true, Rows = rows ?? new List<Dictionary<string, object>>() };
            }

            public static QueryRowsResult Fail(string error)
            {
                return new QueryRowsResult { Success = false, Rows = new List<Dictionary<string, object>>(), Error = error };
            }
        }

        private static class WcdbNativeApi
        {
            private const string DllName = "sqlcipher.dll";

            // 所有导出都集中在一个内部类，方便核对调用约定和 native 边界。

            [DllImport(DllName, EntryPoint = "wcdb_init", CallingConvention = CallingConvention.Cdecl)]
            public static extern int WcdbInit();

            [DllImport(DllName, EntryPoint = "wcdb_shutdown", CallingConvention = CallingConvention.Cdecl)]
            public static extern int WcdbShutdown();

            [DllImport(DllName, EntryPoint = "wcdb_open_account", CallingConvention = CallingConvention.Cdecl)]
            public static extern int WcdbOpenAccount(byte[] path, byte[] key, out long handle);

            [DllImport(DllName, EntryPoint = "wcdb_set_my_wxid", CallingConvention = CallingConvention.Cdecl)]
            public static extern int WcdbSetMyWxid(long handle, byte[] wxid);

            [DllImport(DllName, EntryPoint = "wcdb_exec_query", CallingConvention = CallingConvention.Cdecl)]
            public static extern int WcdbExecQuery(long handle, byte[] kind, byte[] path, byte[] sql, out IntPtr outJson);

            [DllImport(DllName, EntryPoint = "wcdb_free_string", CallingConvention = CallingConvention.Cdecl)]
            public static extern void WcdbFreeString(IntPtr ptr);
        }
    }
}
