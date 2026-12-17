using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static WeChatSync.RowSync.WeChatLibrary;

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
    /// 通过微信同源 SQLCipher（sqlcipher.dll）按表 rowid 增量读取新增行。
    /// 裸 SQL：WHERE rowid &gt; 游标 + ORDER BY + LIMIT 完整生效。
    /// 连接由调用方长连接持有（避免每批 KDF 重派生）；WITHOUT ROWID 表无稳定游标，跳过。
    /// </summary>
    internal sealed class SqlcipherRowReader
    {
        private const string RowIdAlias = "wcdb_rowid";
        private readonly Func<string, string> _keyProvider;

        /// <param name="keyProvider">账号 → dbKey（无密钥返回 null，读取被门控）。</param>
        public SqlcipherRowReader(Func<string, string> keyProvider)
        {
            _keyProvider = keyProvider;
        }

        public Task<DatabaseRowReadResult> ReadRowsAsync(
            DatabaseSyncItem item,
            DatabaseRowCursorStore cursorStore,
            int maxRows,
            SqlcipherConnection connection,
            CancellationToken cancellationToken)
        {
            return Task.Run(() => ReadRows(item, cursorStore, maxRows, connection, cancellationToken), cancellationToken);
        }

        private DatabaseRowReadResult ReadRows(
            DatabaseSyncItem item,
            DatabaseRowCursorStore cursorStore,
            int maxRows,
            SqlcipherConnection connection,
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

            try
            {
                // 连接由调用方（DatabaseSyncService）长连接持有并复用；
                // 业务库按路径懒打开（同一密钥），避免每批 KDF 重派生
                return ReadRowsFromOpenHandle(connection, item, cursorStore, limit, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SqlcipherException)
            {
                throw; // 连接/库错误：调用方须重建连接后重试
            }
            catch (Exception ex)
            {
                return DatabaseRowReadResult.Fail(ex.Message);
            }
        }

        private DatabaseRowReadResult ReadRowsFromOpenHandle(
            SqlcipherConnection connection,
            DatabaseSyncItem item,
            DatabaseRowCursorStore cursorStore,
            int maxRows,
            CancellationToken cancellationToken)
        {
            var db = connection.GetDatabase(item.PrimaryDatabasePath);

            if (cursorStore != null && item.CreationTimeUtcTicks > 0)
            {
                var stored = cursorStore.GetFingerprint(item.AccountId, item.DatabaseRelativePath);
                if (stored > 0 && stored != item.CreationTimeUtcTicks)
                {
                    // 客户端删库/重建：游标归零，全量重读；服务器按 server_id 合并
                    cursorStore.ResetDatabase(item.AccountId, item.DatabaseRelativePath);
                }
                cursorStore.SetFingerprint(item.AccountId, item.DatabaseRelativePath, item.CreationTimeUtcTicks);
            }

            // 表清单（裸 SQL，条件完整生效）
            var tables = SqlcipherInterop.Query(db,
                "SELECT name, sql FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name");

            var todayOnly = string.Equals(item.Mode, "today", StringComparison.OrdinalIgnoreCase);
            long dayStart = 0;
            if (todayOnly)
            {
                dayStart = new DateTimeOffset(DateTime.Today).ToUnixTimeSeconds();
            }

            var rows = new List<DatabaseSyncedRow>();
            var schemaSqls = new List<string>();
            var tableWatermarks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var hasMoreRows = false;
            // 单批载荷字节预算：避免大字段/大量行把 JSON、UTF-8 副本和工作集同时推到数百 MB
            var fastMode = todayOnly
                || string.Equals(item.Mode, "reconcile", StringComparison.OrdinalIgnoreCase);
            var payloadByteBudget = fastMode ? 2048L * 1024 : 768L * 1024;
            long payloadBytes = 0;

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
                if (IsFtsDatabase(item.DatabaseRelativePath) && IsFtsShadowTable(tableName))
                {
                    // FTS5 索引块(_data/_idx/_docsize/_config)由服务器按内容重建，不同步
                    continue;
                }

                var schemaValue = GetValue(tableRow, "sql") as SqlValue;
                var tableSchemaSql = schemaValue == null || schemaValue.Type == "n" ? null : schemaValue.ToString();
                if (!string.IsNullOrWhiteSpace(tableSchemaSql))
                {
                    schemaSqls.Add(tableSchemaSql);
                }
                if (tableSchemaSql != null
                    && tableSchemaSql.IndexOf("VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // FTS 虚拟表依赖微信专属分词器，客户端不可读；DDL 已推送，服务器负责重建索引
                    continue;
                }
                if (tableSchemaSql != null
                    && tableSchemaSql.IndexOf("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue; // 无稳定游标，先跳过
                }

                if (todayOnly && (tableSchemaSql == null || !TableHasColumn(db, tableName, "create_time")))
                {
                    // 当日优先只扫描真实含 create_time 列的消息表；仅按 DDL 子串匹配会把
                    // message_create_time 误判为 create_time（message_resource.db 的
                    // MessageResourceInfo 等表），执行 WHERE create_time 时报错并让 worker 卡死。
                    continue;
                }

                // 多读一行判断是否还有后续批次，实际仍裁剪回 remaining 条
                long lastRowId;
                if (todayOnly)
                {
                    item.TodayCursors.TryGetValue(tableName, out lastRowId);
                }
                else
                {
                    lastRowId = cursorStore == null
                        ? 0
                        : cursorStore.GetLastRowId(item.AccountId, item.DatabaseRelativePath, tableName);
                    if (cursorStore != null && lastRowId > 0 && ReadMaxRowId(db, tableName) < lastRowId)
                    {
                        // 客户端清空/删除该表：水位缩水，重置游标从头读（服务器幂等去重）
                        cursorStore.ResetTable(item.AccountId, item.DatabaseRelativePath, tableName);
                        lastRowId = 0;
                    }
                }
                var remaining = maxRows - rows.Count;

                var sql = todayOnly
                    ? string.Format(
                        CultureInfo.InvariantCulture,
                        "SELECT rowid AS \"{0}\", * FROM {1} WHERE rowid > {2} AND create_time >= {3} ORDER BY rowid ASC LIMIT {4}",
                        RowIdAlias,
                        QuoteIdentifier(tableName),
                        lastRowId,
                        dayStart,
                        remaining + 1)
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "SELECT rowid AS \"{0}\", * FROM {1} WHERE rowid > {2} ORDER BY rowid ASC LIMIT {3}",
                        RowIdAlias,
                        QuoteIdentifier(tableName),
                        lastRowId,
                        remaining + 1);
                var tableRows = SqlcipherInterop.Query(db, sql);
                if (tableRows.Count > remaining)
                {
                    hasMoreRows = true;
                    tableRows = tableRows.Take(remaining).ToList();
                }

                var byteCapHit = false;
                foreach (var rawRow in tableRows)
                {
                    long rowId;
                    if (!TryConvertRowId(GetValue(rawRow, RowIdAlias), out rowId))
                    {
                        continue;
                    }

                    var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    long rowBytes = 0;
                    foreach (var pair in rawRow)
                    {
                        if (string.Equals(pair.Key, RowIdAlias, StringComparison.OrdinalIgnoreCase)) continue;
                        var normalized = NormalizeJsonValue(pair.Value);
                        values[pair.Key] = normalized;
                        rowBytes += EstimateValueBytes(pair.Key, normalized);
                    }

                    rows.Add(new DatabaseSyncedRow
                    {
                        DatabaseRelativePath = item.DatabaseRelativePath,
                        TableName = tableName,
                        RowId = rowId,
                        Values = values
                    });
                    payloadBytes += rowBytes;

                    if (todayOnly)
                    {
                        item.TodayCursors[tableName] = rowId;
                    }
                    else
                    {
                        long currentMax;
                        if (!tableWatermarks.TryGetValue(tableName, out currentMax) || rowId > currentMax)
                        {
                            tableWatermarks[tableName] = rowId;
                        }
                    }

                    if (rows.Count > 0 && payloadBytes >= payloadByteBudget)
                    {
                        // 至少保留 1 行保证游标推进；剩余行下一批继续
                        hasMoreRows = true;
                        byteCapHit = true;
                        break;
                    }
                }

                if (byteCapHit)
                {
                    break;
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

        private static long EstimateValueBytes(string name, object value)
        {
            long bytes = (name == null ? 0 : name.Length * 2L) + 16;
            var typed = value as SqlValue;
            if (typed != null)
            {
                var text = typed.Value as string;
                if (text != null) bytes += text.Length * 2L;
                else if (typed.Value != null) bytes += 16;
            }
            else if (value is string)
            {
                bytes += ((string)value).Length * 2L;
            }
            return bytes;
        }

        private static bool TableHasColumn(IntPtr db, string tableName, string columnName)
        {
            var columns = SqlcipherInterop.Query(db, "PRAGMA table_info(" + QuoteIdentifier(tableName) + ")");
            foreach (var column in columns)
            {
                var name = ConvertToString(GetValue(column, "name"));
                if (string.Equals(name, columnName, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static object GetValue(IDictionary<string, object> row, string key)
        {
            object value;
            return row != null && row.TryGetValue(key, out value) ? value : null;
        }

        private static string ConvertToString(object value)
        {
            var typed = value as SqlValue;
            if (typed != null) return typed.ToString();
            return value == null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static bool TryConvertRowId(object value, out long rowId)
        {
            rowId = 0;
            var typed = value as SqlValue;
            if (typed != null)
            {
                if (typed.Type != "i" && typed.Type != "r") return false;
                rowId = typed.AsLong();
                return true;
            }
            if (value == null) return false;
            if (value is long) { rowId = (long)value; return true; }
            if (value is int) { rowId = (int)value; return true; }
            if (value is decimal) { rowId = Convert.ToInt64(value, CultureInfo.InvariantCulture); return true; }
            if (value is double) { rowId = Convert.ToInt64(value, CultureInfo.InvariantCulture); return true; }
            return long.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out rowId);
        }

        private static long ReadMaxRowId(IntPtr db, string tableName)
        {
            var rows = SqlcipherInterop.Query(db,
                "SELECT COALESCE(MAX(rowid),0) AS maxid FROM " + QuoteIdentifier(tableName));
            if (rows.Count == 0) return 0;
            long value;
            return TryConvertRowId(GetValue(rows[0], "maxid"), out value) ? value : 0;
        }

        private static bool IsFtsDatabase(string databaseRelativePath)
        {
            return (databaseRelativePath ?? string.Empty)
                .IndexOf("message_fts.db", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsFtsShadowTable(string tableName)
        {
            if (string.IsNullOrEmpty(tableName)) return false;
            foreach (var suffix in FtsShadowSuffixes)
            {
                if (tableName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static readonly string[] FtsShadowSuffixes = { "_data", "_idx", "_docsize", "_config" };

        private static object NormalizeJsonValue(object value)
        {
            if (value == null) return null;
            if (value is SqlValue) return value;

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
