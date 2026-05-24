using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
        public string ContentKind { get; set; }
        public long UploadedLength { get; set; }
        public DateTime UploadedLastWriteUtc { get; set; }
    }

    /// <summary>
    /// 上传客户端抽象，便于测试中用 FakeUploadClient 验证队列和 checkpoint 行为。
    /// </summary>
    public interface IUploadClient
    {
        Task<bool> UploadAsync(UploadItem item, CancellationToken cancellationToken);
    }

    /// <summary>
    /// 将微信文件以二进制流上传到 WeFlow 同步接口，文件元数据通过 HTTP header 传递。
    /// </summary>
    public sealed class HttpUploadClient : IUploadClient, IDatabaseSyncClient, IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly Uri _uploadUri;
        private readonly Uri _databaseChangesUri;
        private readonly string _clientMachineId;
        private readonly string _snapshotDirectory;
        private readonly string _serverAuthToken;
        private bool _disposeClient;

        /// <summary>
        /// 生产代码创建自有 HttpClient，并在 Dispose 时释放。
        /// </summary>
        public HttpUploadClient(string serverBaseUrl, TimeSpan timeout)
            : this(new HttpClient(), serverBaseUrl, timeout)
        {
            _disposeClient = true;
        }

        public HttpUploadClient(string serverBaseUrl, TimeSpan timeout, string clientMachineId, string snapshotDirectory)
            : this(new HttpClient(), serverBaseUrl, timeout, clientMachineId, snapshotDirectory, string.Empty)
        {
            _disposeClient = true;
        }

        public HttpUploadClient(string serverBaseUrl, TimeSpan timeout, string clientMachineId, string snapshotDirectory, string serverAuthToken)
            : this(new HttpClient(), serverBaseUrl, timeout, clientMachineId, snapshotDirectory, serverAuthToken)
        {
            _disposeClient = true;
        }

        /// <summary>
        /// 测试可注入 HttpClient/Handler 捕获请求体，避免真实网络调用。
        /// </summary>
        public HttpUploadClient(HttpClient httpClient, string serverBaseUrl, TimeSpan timeout)
            : this(
                httpClient,
                serverBaseUrl,
                timeout,
                Environment.MachineName,
                Path.Combine(Path.GetTempPath(), "WeChatSync", "snapshots"),
                string.Empty)
        {
        }

        public HttpUploadClient(HttpClient httpClient, string serverBaseUrl, TimeSpan timeout, string clientMachineId, string snapshotDirectory)
            : this(httpClient, serverBaseUrl, timeout, clientMachineId, snapshotDirectory, string.Empty)
        {
        }

        public HttpUploadClient(HttpClient httpClient, string serverBaseUrl, TimeSpan timeout, string clientMachineId, string snapshotDirectory, string serverAuthToken)
        {
            if (httpClient == null) throw new ArgumentNullException("httpClient");
            if (string.IsNullOrWhiteSpace(serverBaseUrl)) throw new ArgumentException("Server base URL is required.", "serverBaseUrl");

            _httpClient = httpClient;
            _httpClient.Timeout = timeout;
            var baseUrl = serverBaseUrl.TrimEnd('/');
            _uploadUri = new Uri(baseUrl + "/api/sync/files");
            _databaseChangesUri = new Uri(baseUrl + "/api/sync/database-changes");
            _clientMachineId = string.IsNullOrWhiteSpace(clientMachineId) ? Environment.MachineName : clientMachineId.Trim();
            _snapshotDirectory = string.IsNullOrWhiteSpace(snapshotDirectory)
                ? Path.Combine(Path.GetTempPath(), "WeChatSync", "snapshots")
                : snapshotDirectory;
            _serverAuthToken = string.IsNullOrWhiteSpace(serverAuthToken) ? string.Empty : serverAuthToken.Trim();
        }

        public async Task<bool> UploadAsync(UploadItem item, CancellationToken cancellationToken)
        {
            if (item == null) throw new ArgumentNullException("item");
            if (!File.Exists(item.SourcePath)) return false;

            var originalFile = new FileInfo(item.SourcePath);
            item.UploadedLength = originalFile.Length;
            item.UploadedLastWriteUtc = originalFile.LastWriteTimeUtc;
            var uploadPath = item.SourcePath;
            var snapshotCreated = false;

            try
            {
                if (ShouldSnapshotBeforeUpload(item))
                {
                    // 数据库文件可能仍被微信写入。上传前先复制一个只读快照，保证服务端收到的是同一时刻的原始字节副本，
                    // 而不是读取过程中继续变化的文件内容；快照只在本地临时存在，不改变源数据库。
                    uploadPath = CreateSnapshot(item, originalFile);
                    snapshotCreated = true;
                }

                var uploadFile = new FileInfo(uploadPath);
                var sha256 = ComputeSha256(uploadPath);

                // 微信仍可能写入非数据库媒体文件；允许共享读，避免因为短暂占用导致整轮同步失败。
                using (var stream = new FileStream(uploadPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var content = new StreamContent(stream))
                {
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

                    // header 名称是与服务端 /api/sync/files 的轻量协议，body 只承载原始文件内容。
                    // 不上传本机绝对路径，也不在任何 header 中携带数据库密码。
                    content.Headers.Add("X-Account-Id", item.AccountId ?? string.Empty);
                    content.Headers.Add("X-Client-Machine-Id", _clientMachineId);
                    content.Headers.Add("X-Relative-Path", (item.RelativePath ?? string.Empty).Replace('\\', '/'));
                    content.Headers.Add("X-Content-Kind", item.ContentKind ?? "file");
                    content.Headers.Add("X-Size", uploadFile.Length.ToString(CultureInfo.InvariantCulture));
                    content.Headers.Add("X-Sha256", sha256);
                    content.Headers.Add("X-Last-Write-Time-Utc", originalFile.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture));

                    using (var request = new HttpRequestMessage(HttpMethod.Post, _uploadUri))
                    {
                        request.Content = content;
                        ApplyAuthHeader(request);
                        using (var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false))
                        {
                            return response.IsSuccessStatusCode;
                        }
                    }
                }
            }
            finally
            {
                if (snapshotCreated)
                {
                    TryDeleteSnapshot(uploadPath);
                }
            }
        }

        public async Task<bool> UploadDatabaseChangesAsync(DatabaseSyncItem item, CancellationToken cancellationToken)
        {
            if (item == null) throw new ArgumentNullException("item");

            // 行级同步只发送变化水位和 rows；原始数据库文件本体由 /api/sync/files 另一路保存。
            var json = BuildDatabaseChangesJson(item);
            using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
            using (var request = new HttpRequestMessage(HttpMethod.Post, _databaseChangesUri))
            {
                request.Content = content;
                ApplyAuthHeader(request);
                using (var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false))
                {
                    return response.IsSuccessStatusCode;
                }
            }
        }

        private static string BuildDatabaseChangesJson(DatabaseSyncItem item)
        {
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

            var highWatermark = BuildDatabaseHighWatermark(item, maxRowIdByTable);
            var batchId = BuildDatabaseSyncBatchId(item, changes, highWatermark);

            // 与 WeFlow /api/sync/database-changes 的逻辑同步协议保持一致：
            // schema/changes 负责落 SQLite，rows 保留给旧服务端和诊断日志兼容。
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

        private static string BuildDatabaseHighWatermark(DatabaseSyncItem item, IDictionary<string, long> maxRowIdByTable)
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
                builder.Append((item == null ? 0 : item.Length).ToString(CultureInfo.InvariantCulture));
            }

            builder.Append("|mtime=");
            builder.Append(item == null ? string.Empty : item.LastWriteUtc.ToString("o", CultureInfo.InvariantCulture));
            var readable = builder.ToString();
            if (readable.Length <= 200) return readable;
            return "rowid-sha256:" + ComputeSha256Hex(readable);
        }

        private static string BuildDatabaseSyncBatchId(
            DatabaseSyncItem item,
            IList<IDictionary<string, object>> changes,
            string highWatermark)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var identity = new Dictionary<string, object>
            {
                { "protocolVersion", 1 },
                { "accountId", item == null ? string.Empty : item.AccountId ?? string.Empty },
                { "databaseRelativePath", item == null ? string.Empty : (item.DatabaseRelativePath ?? string.Empty).Replace('\\', '/') },
                { "syncMode", "incremental" },
                { "lastWriteTimeUtc", item == null ? string.Empty : item.LastWriteUtc.ToString("o", CultureInfo.InvariantCulture) },
                { "size", item == null ? 0 : item.Length },
                { "highWatermark", highWatermark ?? string.Empty },
                { "schema", item == null ? new List<string>() : item.SchemaSqls ?? new List<string>() },
                { "changes", changes ?? new List<IDictionary<string, object>>() }
            };
            var json = serializer.Serialize(identity);
            return ComputeSha256Hex(json);
        }

        private static string ComputeSha256Hex(string value)
        {
            using (var sha = SHA256.Create())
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

        public void Dispose()
        {
            if (_disposeClient)
            {
                _httpClient.Dispose();
                _disposeClient = false;
            }
        }

        private static bool ShouldSnapshotBeforeUpload(UploadItem item)
        {
            if (item == null) return false;
            return string.Equals(item.ContentKind, "database", StringComparison.OrdinalIgnoreCase)
                   || FileSyncPlanner.InferContentKind(item.RelativePath) == "database";
        }

        private void ApplyAuthHeader(HttpRequestMessage request)
        {
            if (request == null || string.IsNullOrWhiteSpace(_serverAuthToken)) return;

            // 与 WeFlow/server 的 Bearer token 中间件对齐；token 不写入日志，也不进入上传 body。
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _serverAuthToken);
        }

        private string CreateSnapshot(UploadItem item, FileInfo sourceFile)
        {
            if (sourceFile == null || !sourceFile.Exists) throw new FileNotFoundException("Source file does not exist.", item == null ? null : item.SourcePath);

            var accountDir = Path.Combine(_snapshotDirectory, SanitizeSegment(item.AccountId ?? "default"));
            Directory.CreateDirectory(accountDir);
            var snapshotPath = Path.Combine(accountDir, Guid.NewGuid().ToString("N") + "_" + SanitizeSegment(Path.GetFileName(sourceFile.FullName)));

            // 允许共享读写是为了在微信持有数据库写句柄时仍能复制；失败时让上传队列按现有重试策略稍后再试。
            using (var source = new FileStream(sourceFile.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var target = new FileStream(snapshotPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(target);
                target.Flush(true);
            }

            return snapshotPath;
        }

        private static string ComputeSha256(string path)
        {
            // sha256 是服务端确认“原样保存”的边界：服务端会对落盘内容重新计算，不匹配则拒绝并删除临时文件。
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var bytes = sha.ComputeHash(stream);
                var builder = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes)
                {
                    builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                }

                return builder.ToString();
            }
        }

        private static string SanitizeSegment(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "unknown";
            var builder = new StringBuilder(value.Length);
            foreach (var ch in value)
            {
                if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.')
                {
                    builder.Append(ch);
                }
                else
                {
                    builder.Append('_');
                }
            }

            return builder.ToString();
        }

        private static void TryDeleteSnapshot(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // 临时快照删除失败不影响上传结果；后续周期性清理可按 StateDirectory/snapshots 处理。
            }
        }
    }
}
