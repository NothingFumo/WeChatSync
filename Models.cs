using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace WeChatSync
{
    /// <summary>
    /// 一次待上传文件的最小上下文。服务端通过账号、相对路径和内容类型重建归档位置。
    /// </summary>
    public sealed class UploadItem
    {
        public string AccountId { get; set; }
        public string SourcePath { get; set; }
        public string RelativePath { get; set; }

        /// <summary>file | media | key。media 供服务端归档策略区分，key 为密钥文件。</summary>
        public string ContentKind { get; set; }

        public long UploadedLength { get; set; }
        public DateTime UploadedLastWriteUtc { get; set; }
    }

    /// <summary>从 WCDB 查询出的单行增量数据。</summary>
    public sealed class DatabaseSyncedRow
    {
        public string DatabaseRelativePath { get; set; }
        public string TableName { get; set; }
        public long RowId { get; set; }
        public IDictionary<string, object> Values { get; set; }

        /// <summary>rows[] 兼容格式：行值扁平对象。</summary>
        public IDictionary<string, object> ToJsonObject()
        {
            var json = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            json["databaseRelativePath"] = (DatabaseRelativePath ?? string.Empty).Replace('\\', '/');
            json["tableName"] = TableName ?? string.Empty;
            json["rowId"] = RowId;
            json["values"] = Values ?? new Dictionary<string, object>();
            return json;
        }

        /// <summary>changes[] 落库格式：rowid 注入行值，服务端按 rowid upsert。</summary>
        public IDictionary<string, object> ToChangeRowObject()
        {
            var values = new Dictionary<string, object>(Values ?? new Dictionary<string, object>(), StringComparer.OrdinalIgnoreCase);
            values["rowId"] = RowId;
            return values;
        }
    }

    /// <summary>每张表独立推进 rowid 水位。</summary>
    public sealed class DatabaseRowWatermark
    {
        public string AccountId { get; set; }
        public string DatabaseRelativePath { get; set; }
        public string TableName { get; set; }
        public long RowId { get; set; }
    }

    /// <summary>一次数据库行级同步的完整上下文（载荷与幂等键的数据源）。</summary>
    public sealed class DatabaseSyncItem
    {
        public string AccountId { get; set; }
        public string AccountDirectoryPath { get; set; }

        /// <summary>db_storage 下相对路径，\ 转 /，如 db_storage/message/message_0.db。</summary>
        public string DatabaseRelativePath { get; set; }

        /// <summary>主库绝对路径（WAL/SHM 事件归并到主库）。</summary>
        public string PrimaryDatabasePath { get; set; }

        public string ChangeKind { get; set; }
        public DateTime LastWriteUtc { get; set; }
        public long Length { get; set; }
        public string RowReadStatus { get; set; }
        public string RowReadError { get; set; }
        public bool HasMoreRows { get; set; }
        public List<string> SchemaSqls { get; set; }
        public List<DatabaseSyncedRow> Rows { get; set; }
        public List<DatabaseRowWatermark> Watermarks { get; set; }
    }

    /// <summary>供 JavaScriptSerializer 序列化的行级同步 JSON 载荷构建器（契约与服务器对齐）。</summary>
    public static class DatabaseSyncPayload
    {
        public static string Build(DatabaseSyncItem item)
        {
            if (item == null)
            {
                throw new ArgumentNullException("item");
            }

            var rows = new List<IDictionary<string, object>>();
            var changesByTable = new Dictionary<string, IList<IDictionary<string, object>>>(StringComparer.OrdinalIgnoreCase);
            var maxRowIdByTable = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            if (item.Rows != null)
            {
                foreach (var row in item.Rows)
                {
                    if (row == null) continue;
                    rows.Add(row.ToJsonObject());

                    if (string.IsNullOrWhiteSpace(row.TableName)) continue;
                    IList<IDictionary<string, object>> tableRows;
                    if (!changesByTable.TryGetValue(row.TableName, out tableRows))
                    {
                        tableRows = new List<IDictionary<string, object>>();
                        changesByTable[row.TableName] = tableRows;
                    }
                    tableRows.Add(row.ToChangeRowObject());

                    long maxRowId;
                    if (!maxRowIdByTable.TryGetValue(row.TableName, out maxRowId) || row.RowId > maxRowId)
                    {
                        maxRowIdByTable[row.TableName] = row.RowId;
                    }
                }
            }

            var changes = new List<IDictionary<string, object>>();
            var tableNames = new List<string>(changesByTable.Keys);
            tableNames.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var tableName in tableNames)
            {
                changes.Add(new Dictionary<string, object>
                {
                    { "table", tableName },
                    { "op", "upsert" },
                    { "primaryKey", new[] { "rowid" } },
                    { "rows", changesByTable[tableName] }
                });
            }

            var highWatermark = BuildHighWatermark(item, maxRowIdByTable);
            var batchId = BuildBatchId(item, changes, highWatermark);

            // schema/changes 负责落 SQLite，rows 保留给旧服务端和诊断日志兼容
            var payload = new Dictionary<string, object>
            {
                { "protocolVersion", 1 },
                { "accountId", item.AccountId ?? string.Empty },
                { "accountDirectoryPath", item.AccountDirectoryPath ?? string.Empty },
                { "databaseRelativePath", (item.DatabaseRelativePath ?? string.Empty).Replace('\\', '/') },
                { "syncMode", "incremental" },
                { "batchId", batchId },
                { "highWatermark", highWatermark },
                { "changeKind", item.ChangeKind ?? "changed" },
                { "lastWriteTimeUtc", item.LastWriteUtc.ToString("o") },
                { "size", item.Length },
                { "rowReadStatus", item.RowReadStatus ?? string.Empty },
                { "rowReadError", item.RowReadError ?? string.Empty },
                { "hasMoreRows", item.HasMoreRows },
                { "schema", item.SchemaSqls ?? new List<string>() },
                { "changes", changes },
                { "rows", rows }
            };

            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(payload);
        }

        private static string BuildHighWatermark(DatabaseSyncItem item, IDictionary<string, long> maxRowIdByTable)
        {
            var builder = new StringBuilder();
            builder.Append("rowid");
            if (maxRowIdByTable != null && maxRowIdByTable.Count > 0)
            {
                var tableNames = new List<string>(maxRowIdByTable.Keys);
                tableNames.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (var tableName in tableNames)
                {
                    builder.Append('|');
                    builder.Append((tableName ?? string.Empty).Replace("|", "%7C").Replace("=", "%3D"));
                    builder.Append('=');
                    builder.Append(maxRowIdByTable[tableName].ToString(CultureInfo.InvariantCulture));
                }
            }
            else
            {
                builder.Append("|empty=");
                builder.Append(item.Length.ToString(CultureInfo.InvariantCulture));
            }

            builder.Append("|mtime=");
            builder.Append(item.LastWriteUtc.ToString("o", CultureInfo.InvariantCulture));
            var readable = builder.ToString();
            if (readable.Length <= 200)
            {
                return readable;
            }
            return "rowid-sha256:" + ComputeSha256Hex(readable);
        }

        private static string BuildBatchId(
            DatabaseSyncItem item,
            IList<IDictionary<string, object>> changes,
            string highWatermark)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var identity = new Dictionary<string, object>
            {
                { "protocolVersion", 1 },
                { "accountId", item.AccountId ?? string.Empty },
                { "databaseRelativePath", (item.DatabaseRelativePath ?? string.Empty).Replace('\\', '/') },
                { "syncMode", "incremental" },
                { "lastWriteTimeUtc", item.LastWriteUtc.ToString("o", CultureInfo.InvariantCulture) },
                { "size", item.Length },
                { "highWatermark", highWatermark ?? string.Empty },
                { "schema", item.SchemaSqls ?? new List<string>() },
                { "changes", changes ?? new List<IDictionary<string, object>>() }
            };
            return ComputeSha256Hex(serializer.Serialize(identity));
        }

        public static string ComputeSha256Hex(string value)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? string.Empty));
                var builder = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes)
                {
                    builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                }
                return builder.ToString();
            }
        }
    }
}
