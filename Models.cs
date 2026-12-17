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

        /// <summary>观察到的源文件长度，用于 upload module 的分级与 checkpoint 跳过判断。</summary>
        public long Length { get; set; }

        /// <summary>源文件最后修改时间（UTC），用于当日优先/后台慢速分层与 checkpoint 判断。</summary>
        public DateTime LastWriteUtc { get; set; }
    }

    /// <summary>带类型的行值（协议 v2）：n=null、i=int、r=real、s=text、b=blob(base64)。</summary>
    public sealed class SqlValue
    {
        public string Type { get; private set; }
        public object Value { get; private set; }

        private SqlValue(string type, object value)
        {
            Type = type;
            Value = value;
        }

        public static SqlValue Null() { return new SqlValue("n", null); }
        public static SqlValue Integer(long value) { return new SqlValue("i", value); }
        public static SqlValue Real(double value) { return new SqlValue("r", value); }
        public static SqlValue Text(string value) { return new SqlValue("s", value); }
        public static SqlValue Blob(byte[] value) { return new SqlValue("b", Convert.ToBase64String(value ?? new byte[0])); }

        public IDictionary<string, object> ToJsonObject()
        {
            var json = new Dictionary<string, object> { { "t", Type } };
            if (Type != "n")
            {
                json["v"] = Value;
            }
            return json;
        }

        public override string ToString()
        {
            if (Type == "n" || Value == null) return string.Empty;
            return Convert.ToString(Value, CultureInfo.InvariantCulture);
        }

        public long AsLong()
        {
            if (Type == "i" && Value is long) return (long)Value;
            if (Type == "r" && Value is double) return Convert.ToInt64((double)Value, CultureInfo.InvariantCulture);
            long parsed;
            return long.TryParse(ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : 0;
        }

        /// <summary>还原为 CLR 值（BLOB → byte[]），供非 JSON 路径使用。</summary>
        public object ToClrValue()
        {
            switch (Type)
            {
                case "i":
                case "r":
                case "s":
                    return Value;
                case "b":
                    return Convert.FromBase64String((string)Value);
                default:
                    return null;
            }
        }
    }

    /// <summary>从微信数据库查询出的单行增量数据。</summary>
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
            var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (Values != null)
            {
                foreach (var pair in Values)
                {
                    var typed = pair.Value as SqlValue;
                    values[pair.Key] = typed != null ? (object)typed.ToJsonObject() : pair.Value;
                }
            }
            json["values"] = values;
            return json;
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

        /// <summary>当日优先通道的内存游标（表名 → rowid），不写入持久水位。</summary>
        internal Dictionary<string, long> TodayCursors { get; } =
            new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public DateTime LastWriteUtc { get; set; }

        /// <summary>库文件创建时间（Ticks）：用于识别客户端删库重建。</summary>
        public long CreationTimeUtcTicks { get; set; }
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
            if (item.Rows != null)
            {
                foreach (var row in item.Rows)
                {
                    if (row != null)
                    {
                        rows.Add(row.ToJsonObject());
                    }
                }
            }

            // 每表 rowid 水位随批上送：服务端 DatabaseChangesRequest.watermarks 需要它做幂等推进，
            // 也用于回执核对（缺失时服务端只能按空列表处理）。
            var watermarks = new List<IDictionary<string, object>>();
            if (item.Watermarks != null)
            {
                foreach (var watermark in item.Watermarks)
                {
                    if (watermark == null) continue;
                    watermarks.Add(new Dictionary<string, object>
                    {
                        { "tableName", watermark.TableName ?? string.Empty },
                        { "rowId", watermark.RowId }
                    });
                }
            }

            // 协议 v2：值带类型（n/i/r/s/b），BLOB 以 base64 无损传输；服务器兼容 v1 标量
            var payload = new Dictionary<string, object>
            {
                { "protocolVersion", 2 },
                { "accountId", item.AccountId ?? string.Empty },
                { "databaseRelativePath", (item.DatabaseRelativePath ?? string.Empty).Replace("\\", "/") },
                { "syncMode", "incremental" },
                { "changeKind", item.ChangeKind ?? "changed" },
                { "lastWriteTimeUtc", item.LastWriteUtc.ToString("o") },
                { "size", item.Length },
                { "rowReadStatus", item.RowReadStatus ?? string.Empty },
                { "rowReadError", item.RowReadError ?? string.Empty },
                { "hasMoreRows", item.HasMoreRows },
                { "schema", item.SchemaSqls ?? new List<string>() },
                { "watermarks", watermarks },
                { "rows", rows }
            };

            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(payload);
        }

    }
}
