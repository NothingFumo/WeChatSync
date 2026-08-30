using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync.RowSync
{
    /// <summary>单次行级读取结果。</summary>
    public sealed class DatabaseRowReadResult
    {
        public bool Success { get; private set; }
        public string Error { get; private set; }
        public List<DatabaseSyncedRow> Rows { get; private set; }
        public List<DatabaseRowWatermark> Watermarks { get; private set; }
        public bool HasMoreRows { get; private set; }
        public List<string> SchemaSqls { get; private set; }

        public static DatabaseRowReadResult Ok(
            List<DatabaseSyncedRow> rows,
            List<DatabaseRowWatermark> watermarks,
            bool hasMoreRows,
            List<string> schemaSqls)
        {
            return new DatabaseRowReadResult
            {
                Success = true,
                Rows = rows ?? new List<DatabaseSyncedRow>(),
                Watermarks = watermarks ?? new List<DatabaseRowWatermark>(),
                HasMoreRows = hasMoreRows,
                SchemaSqls = schemaSqls ?? new List<string>()
            };
        }

        public static DatabaseRowReadResult Fail(string error)
        {
            return new DatabaseRowReadResult
            {
                Success = false,
                Error = error,
                Rows = new List<DatabaseSyncedRow>(),
                Watermarks = new List<DatabaseRowWatermark>(),
                SchemaSqls = new List<string>()
            };
        }
    }

    /// <summary>
    /// 通过 sqlcipher.dll 打开微信账号数据库，按表 rowid 增量读取新增行。
    /// native 访问串行化（单锁）；WITHOUT ROWID 表无稳定游标，跳过。
    /// </summary>
    public sealed class WcdbDatabaseRowReader
    {
        private const string RowIdAlias = "wcdb_rowid";
        private static readonly object NativeLock = new object();

        private readonly Func<string, string> _keyProvider;

        /// <param name="keyProvider">账号 → dbKey（无密钥返回 null，读取被门控）。</param>
        public WcdbDatabaseRowReader(Func<string, string> keyProvider)
        {
            _keyProvider = keyProvider;
        }

        public Task<DatabaseRowReadResult> ReadRowsAsync(
            DatabaseSyncItem item,
            DatabaseRowCursorStore cursorStore,
            int maxRows,
            CancellationToken cancellationToken)
        {
            return Task.Run(() => ReadRows(item, cursorStore, maxRows, cancellationToken), cancellationToken);
        }

        private DatabaseRowReadResult ReadRows(
            DatabaseSyncItem item,
            DatabaseRowCursorStore cursorStore,
            int maxRows,
            CancellationToken cancellationToken)
        {
            if (item == null) return DatabaseRowReadResult.Fail("数据库同步项为空");
            if (string.IsNullOrWhiteSpace(item.AccountDirectoryPath) || !Directory.Exists(item.AccountDirectoryPath))
            {
                return DatabaseRowReadResult.Fail("账号目录不存在");
            }
            if (string.IsNullOrWhiteSpace(item.PrimaryDatabasePath) || !File.Exists(item.PrimaryDatabasePath))
            {
                return DatabaseRowReadResult.Fail("主库文件不存在: " + item.PrimaryDatabasePath);
            }

            var key = _keyProvider == null ? null : _keyProvider(item.AccountId);
            if (string.IsNullOrWhiteSpace(key))
            {
                return DatabaseRowReadResult.Fail("账号密钥不可用（密钥门控）: " + item.AccountId);
            }

            var limit = maxRows > 0 ? maxRows : 1000;
            cancellationToken.ThrowIfCancellationRequested();

            lock (NativeLock)
            {
                var handle = 0L;
                try
                {
                    var initCode = WcdbInterop.WcdbInit();
                    if (initCode != 0)
                    {
                        return DatabaseRowReadResult.Fail("WCDB 初始化失败: " + initCode);
                    }

                    // account open 依赖 session.db；打开后按 kind/path 查询其他业务库
                    var sessionDbPath = FindSessionDb(Path.Combine(item.AccountDirectoryPath, "db_storage"));
                    if (string.IsNullOrWhiteSpace(sessionDbPath))
                    {
                        return DatabaseRowReadResult.Fail("未在 db_storage 下找到 session.db");
                    }

                    var openCode = WcdbInterop.WcdbOpenAccount(WcdbInterop.ToUtf8Z(sessionDbPath), WcdbInterop.ToUtf8Z(key), out handle);
                    if (openCode != 0 || handle <= 0)
                    {
                        return DatabaseRowReadResult.Fail("WCDB 账号打开失败: " + openCode);
                    }

                    TrySetMyWxid(handle, item.AccountId);

                    return ReadRowsFromOpenHandle(handle, item, cursorStore, limit, cancellationToken);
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
                        WcdbInterop.WcdbShutdown();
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
            DatabaseRowCursorStore cursorStore,
            int maxRows,
            CancellationToken cancellationToken)
        {
            var dbKind = WcdbInterop.InferDatabaseKind(item.DatabaseRelativePath);
            var dbPath = item.PrimaryDatabasePath;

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

            foreach (var tableRow in tablesResult.Rows)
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
                if (tableSchemaSql.IndexOf("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue; // 无稳定游标，先跳过
                }

                // 多读一行判断是否还有后续批次，实际仍裁剪回 remaining 条
                var lastRowId = cursorStore == null ? 0 : cursorStore.GetLastRowId(item.AccountId, item.DatabaseRelativePath, tableName);
                var remaining = maxRows - rows.Count;
                var sql = string.Format(
                    CultureInfo.InvariantCulture,
                    "SELECT rowid AS \"{0}\", * FROM {1} WHERE rowid > {2} ORDER BY rowid ASC LIMIT {3}",
                    RowIdAlias,
                    WcdbInterop.QuoteIdentifier(tableName),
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

                    // 上传成功后才会持久化 watermarks；读取成功但上传失败不会推进水位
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
                .Select(pair => new DatabaseRowWatermark
                {
                    AccountId = item.AccountId,
                    DatabaseRelativePath = item.DatabaseRelativePath,
                    TableName = pair.Key,
                    RowId = pair.Value
                })
                .ToList();

            return DatabaseRowReadResult.Ok(rows, watermarks, hasMoreRows, schemaSqls);
        }

        private sealed class QueryRowsResult
        {
            public bool Success { get; private set; }
            public List<Dictionary<string, object>> Rows { get; private set; }
            public string Error { get; private set; }

            public static QueryRowsResult Ok(List<Dictionary<string, object>> rows)
            {
                return new QueryRowsResult { Success = true, Rows = rows ?? new List<Dictionary<string, object>>() };
            }

            public static QueryRowsResult Fail(string error)
            {
                return new QueryRowsResult { Success = false, Rows = new List<Dictionary<string, object>>(), Error = error };
            }
        }

        private QueryRowsResult ExecQuery(long handle, string kind, string path, string sql)
        {
            IntPtr jsonPtr;
            var result = WcdbInterop.WcdbExecQuery(
                handle,
                WcdbInterop.ToUtf8Z(kind),
                WcdbInterop.ToUtf8Z(path ?? string.Empty),
                WcdbInterop.ToUtf8Z(sql),
                out jsonPtr);

            if (result != 0 || jsonPtr == IntPtr.Zero)
            {
                return QueryRowsResult.Fail("WCDB 查询失败: " + result);
            }

            try
            {
                var json = WcdbInterop.PtrToStringUtf8(jsonPtr);
                return QueryRowsResult.Ok(WcdbInterop.DeserializeRows(json));
            }
            finally
            {
                WcdbInterop.WcdbFreeString(jsonPtr);
            }
        }

        private static void TrySetMyWxid(long handle, string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return;
            try
            {
                WcdbInterop.WcdbSetMyWxid(handle, WcdbInterop.ToUtf8Z(accountId));
            }
            catch
            {
                // 部分视图/函数需要 wxid 上下文；失败不阻断普通表读取
            }
        }

        private static string FindSessionDb(string dbStoragePath)
        {
            if (string.IsNullOrWhiteSpace(dbStoragePath) || !Directory.Exists(dbStoragePath)) return null;
            return FindSessionDb(dbStoragePath, 0);
        }

        private static string FindSessionDb(string directory, int depth)
        {
            // 微信目录层级可能随版本变化，限制深度避免异常目录造成大范围递归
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
            if (value is long) { rowId = (long)value; return true; }
            if (value is int) { rowId = (int)value; return true; }
            if (value is decimal) { rowId = Convert.ToInt64(value, CultureInfo.InvariantCulture); return true; }
            if (value is double) { rowId = Convert.ToInt64(value, CultureInfo.InvariantCulture); return true; }
            return long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out rowId);
        }

        private static object NormalizeJsonValue(object value)
        {
            if (value == null) return null;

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
    }
}
