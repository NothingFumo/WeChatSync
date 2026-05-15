using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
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
        private bool _disposeClient;

        /// <summary>
        /// 生产代码创建自有 HttpClient，并在 Dispose 时释放。
        /// </summary>
        public HttpUploadClient(string serverBaseUrl, TimeSpan timeout)
            : this(new HttpClient(), serverBaseUrl, timeout)
        {
            _disposeClient = true;
        }

        /// <summary>
        /// 测试可注入 HttpClient/Handler 捕获请求体，避免真实网络调用。
        /// </summary>
        public HttpUploadClient(HttpClient httpClient, string serverBaseUrl, TimeSpan timeout)
        {
            if (httpClient == null) throw new ArgumentNullException("httpClient");
            if (string.IsNullOrWhiteSpace(serverBaseUrl)) throw new ArgumentException("Server base URL is required.", "serverBaseUrl");

            _httpClient = httpClient;
            _httpClient.Timeout = timeout;
            var baseUrl = serverBaseUrl.TrimEnd('/');
            _uploadUri = new Uri(baseUrl + "/api/sync/files");
            _databaseChangesUri = new Uri(baseUrl + "/api/sync/database-changes");
        }

        public async Task<bool> UploadAsync(UploadItem item, CancellationToken cancellationToken)
        {
            if (item == null) throw new ArgumentNullException("item");
            if (!File.Exists(item.SourcePath)) return false;

            // 微信仍可能写入数据库或媒体文件；允许共享读，避免因为短暂占用导致整轮同步失败。
            using (var stream = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var content = new StreamContent(stream))
            {
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

                // header 名称是与服务端 /api/sync/files 的轻量协议，body 只承载原始文件内容。
                content.Headers.Add("X-Account-Id", item.AccountId ?? string.Empty);
                content.Headers.Add("X-Relative-Path", (item.RelativePath ?? string.Empty).Replace('\\', '/'));
                content.Headers.Add("X-Content-Kind", item.ContentKind ?? "file");

                using (var response = await _httpClient.PostAsync(_uploadUri, content, cancellationToken).ConfigureAwait(false))
                {
                    return response.IsSuccessStatusCode;
                }
            }
        }

        public async Task<bool> UploadDatabaseChangesAsync(DatabaseSyncItem item, CancellationToken cancellationToken)
        {
            if (item == null) throw new ArgumentNullException("item");

            // 个人备份模式下，db_storage 不上传数据库文件本体；这里只发送变化水位和元数据。
            var json = BuildDatabaseChangesJson(item);
            using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
            using (var response = await _httpClient.PostAsync(_databaseChangesUri, content, cancellationToken).ConfigureAwait(false))
            {
                return response.IsSuccessStatusCode;
            }
        }

        private static string BuildDatabaseChangesJson(DatabaseSyncItem item)
        {
            var rows = new List<IDictionary<string, object>>();
            if (item.Rows != null)
            {
                foreach (var row in item.Rows)
                {
                    if (row == null) continue;
                    rows.Add(row.ToJsonObject());
                }
            }

            // 与 WeFlow /api/sync/database-changes 的轻量协议保持一致：元数据和新增 rows 一起发送。
            var payload = new Dictionary<string, object>
            {
                { "accountId", item.AccountId ?? string.Empty },
                { "accountDirectoryPath", item.AccountDirectoryPath ?? string.Empty },
                { "databaseRelativePath", (item.DatabaseRelativePath ?? string.Empty).Replace('\\', '/') },
                { "changeKind", item.ChangeKind ?? "changed" },
                { "lastWriteTimeUtc", item.LastWriteUtc.ToString("o") },
                { "size", item.Length },
                { "rowReadStatus", item.RowReadStatus ?? string.Empty },
                { "rowReadError", item.RowReadError ?? string.Empty },
                { "hasMoreRows", item.HasMoreRows },
                { "rows", rows }
            };

            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(payload);
        }

        public void Dispose()
        {
            if (_disposeClient)
            {
                _httpClient.Dispose();
                _disposeClient = false;
            }
        }
    }
}
