using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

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
    /// 通过 wcs_native.dll（WCDB 桥）打开微信账号数据库，按表 rowid 增量读取新增行。
    /// native 访问串行化（WcsConnection.NativeLock 整段持锁）；
    /// WITHOUT ROWID 表无稳定游标，跳过。
    /// </summary>
    public sealed class WcdbDatabaseRowReader
    {
        private const string RowIdKey = "rowid";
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

            lock (WcsConnection.NativeLock)
            {
                // account open 依赖 session.db；打开后按路径查询其他业务库
                var sessionDbPath = FindSessionDb(Path.Combine(item.AccountDirectoryPath, "db_storage"));
                if (string.IsNullOrWhiteSpace(sessionDbPath))
                {
                    return DatabaseRowReadResult.Fail("未在 db_storage 下找到 session.db");
                }

                try
                {
                    using (var connection = WcsConnection.Open(sessionDbPath, key))
                    {
                        return ReadRowsFromOpenHandle(connection.Handle, item, cursorStore, limit, cancellationToken);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    return DatabaseRowReadResult.Fail(ex.Message);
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
            // 表清单：sqlite_master（name + sql）
            var tablesResult = ListTables(handle, item.PrimaryDatabasePath);
            if (!tablesResult.Success)
            {
                return DatabaseRowReadResult.Fail(tablesResult.Error);
            }

            var rows = new List<DatabaseSyncedRow>();
            var schemaSqls = new List<string>();
            var tableWatermarks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var hasMoreRows = false;

            foreach (var tableInfo in tablesResult.Tables)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rows.Count >= maxRows)
                {
                    hasMoreRows = true;
                    break;
                }

                var tableName = tableInfo.Name;
                if (string.IsNullOrWhiteSpace(tableName)) continue;
                if (tableName.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)) continue;

                if (!string.IsNullOrWhiteSpace(tableInfo.SchemaSql))
                {
                    schemaSqls.Add(tableInfo.SchemaSql);
                }
                if (tableInfo.SchemaSql != null
                    && tableInfo.SchemaSql.IndexOf("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue; // 无稳定游标，先跳过
                }

                // 多读一行判断是否还有后续批次，实际仍裁剪回 remaining 条
                var lastRowId = cursorStore == null
                    ? 0
                    : cursorStore.GetLastRowId(item.AccountId, item.DatabaseRelativePath, tableName);
                var remaining = maxRows - rows.Count;

                var tableRows = ReadRows(handle, item.PrimaryDatabasePath, tableName, lastRowId, remaining + 1);
                if (tableRows == null)
                {
                    continue; // 单表读取失败不阻断其他表
                }
                if (tableRows.Count > remaining)
                {
                    hasMoreRows = true;
                    tableRows = tableRows.Take(remaining).ToList();
                }

                foreach (var rawRow in tableRows)
                {
                    long rowId;
                    object rowIdValue;
                    if (!rawRow.TryGetValue(RowIdKey, out rowIdValue) || !TryConvertRowId(rowIdValue, out rowId))
                    {
                        continue;
                    }

                    var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in rawRow)
                    {
                        if (string.Equals(pair.Key, RowIdKey, StringComparison.OrdinalIgnoreCase)) continue;
                        values[pair.Key] = NormalizeJsonValue(pair.Value);
                    }

                    rows.Add(new DatabaseSyncedRow
                    {
                        DatabaseRelativePath = item.DatabaseRelativePath,
                        TableName = tableName,
                        RowId = rowId,
                        Values = values
                    });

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

        private sealed class TableInfo
        {
            public string Name;
            public string SchemaSql;
        }

        private sealed class TablesResult
        {
            public bool Success;
            public string Error;
            public List<TableInfo> Tables = new List<TableInfo>();
        }

        private static TablesResult ListTables(long handle, string dbPath)
        {
            var result = new TablesResult();
            IntPtr jsonPtr;
            var code = WcsInterop.WcsListTables(handle, dbPath, out jsonPtr);
            if (code != 0 || jsonPtr == IntPtr.Zero)
            {
                result.Error = "WCDB 表清单查询失败: " + code;
                return result;
            }
            try
            {
                var json = WcsInterop.PtrToStringUtf8(jsonPtr);
                foreach (var row in DeserializeRows(json))
                {
                    var name = ConvertToString(GetValue(row, "name"));
                    var sqlValue = GetValue(row, "sql");
                    result.Tables.Add(new TableInfo
                    {
                        Name = name,
                        SchemaSql = sqlValue == null ? null : Convert.ToString(sqlValue, CultureInfo.InvariantCulture)
                    });
                }
                result.Success = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Error = "表清单解析失败: " + ex.Message;
                return result;
            }
            finally
            {
                WcsInterop.WcsFreeString(jsonPtr);
            }
        }

        /// <summary>rowid 增量读取；失败返回 null（调用方跳过该表）。</summary>
        private static List<Dictionary<string, object>> ReadRows(long handle, string dbPath, string table, long afterRowid, int limit)
        {
            IntPtr jsonPtr;
            var code = WcsInterop.WcsReadRows(handle, dbPath, table, afterRowid, limit, out jsonPtr);
            if (code != 0 || jsonPtr == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                return DeserializeRows(WcsInterop.PtrToStringUtf8(jsonPtr));
            }
            finally
            {
                WcsInterop.WcsFreeString(jsonPtr);
            }
        }

        private static List<Dictionary<string, object>> DeserializeRows(string json)
        {
            var rows = new List<Dictionary<string, object>>();
            if (string.IsNullOrWhiteSpace(json)) return rows;

            var raw = new JavaScriptSerializer().DeserializeObject(json);
            var array = raw as object[];
            if (array == null) return rows;

            foreach (var item in array)
            {
                var dictionary = item as IDictionary<string, object>;
                if (dictionary == null) continue;
                rows.Add(new Dictionary<string, object>(dictionary, StringComparer.OrdinalIgnoreCase));
            }
            return rows;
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

        private static bool TryConvertRowId(object value, out long rowId)
        {
            rowId = 0;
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
