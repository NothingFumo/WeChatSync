using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WeChatSync.RowSync;

namespace WeChatSync
{
    /// <summary>
    /// HTTP adapter：实现 upload module 的 IFileUploadTransport 与 row-sync module 的
    /// IRowSyncTransport 两个窄 seam。生产环境为 HTTP；测试注入 in-memory adapter。
    /// 上传分级、分片、重算 hash、重试与 checkpoint 均由各 module 负责，这里只发送原始请求。
    /// </summary>
    public sealed class HttpUploadClient : IFileUploadTransport, IRowSyncTransport, IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly Uri _uploadUri;
        private readonly Uri _batchUri;
        private readonly Uri _databaseChangesUri;
        private readonly string _serverAuthToken;
        private readonly TimeSpan _rowTimeout;
        private bool _disposeClient;

        private static TimeSpan MaxTimeout(TimeSpan a, TimeSpan? b)
        {
            if (b == null || b.Value <= a) return a;
            return b.Value;
        }

        public HttpUploadClient(string serverBaseUrl, TimeSpan timeout, string serverAuthToken = null, TimeSpan? fileTimeout = null)
            : this(new HttpClient(), serverBaseUrl, timeout, null, serverAuthToken, fileTimeout)
        {
            _disposeClient = true;
        }

        public HttpUploadClient(HttpClient httpClient, string serverBaseUrl, TimeSpan timeout, string clientMachineId = null, string serverAuthToken = null, TimeSpan? fileTimeout = null)
        {
            if (httpClient == null) throw new ArgumentNullException("httpClient");
            if (string.IsNullOrWhiteSpace(serverBaseUrl)) throw new ArgumentException("Server base URL is required.", "serverBaseUrl");

            _httpClient = httpClient;
            // 全局超时取两者较大：文件上传（大媒体）受 HttpClient.Timeout 硬限制；
            // 单次文件操作由 upload module 用 UploadFileTimeout 的 CTS 收窄，行级载荷沿用 UploadTimeout。
            _httpClient.Timeout = MaxTimeout(timeout, fileTimeout);
            _rowTimeout = timeout;
            var baseUrl = serverBaseUrl.TrimEnd('/');
            _uploadUri = new Uri(baseUrl + "/api/sync/files");
            _batchUri = new Uri(baseUrl + "/api/sync/files-batch");
            _databaseChangesUri = new Uri(baseUrl + "/api/sync/database-changes");
            _serverAuthToken = string.IsNullOrWhiteSpace(serverAuthToken) ? string.Empty : serverAuthToken.Trim();
        }

        public async Task<bool> UploadWholeAsync(
            UploadItem item,
            string sha256,
            DateTime lastWriteUtc,
            CancellationToken cancellationToken)
        {
            if (item == null) throw new ArgumentNullException("item");
            if (string.IsNullOrWhiteSpace(item.SourcePath) || !File.Exists(item.SourcePath)) return false;

            using (var stream = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var content = new StreamContent(stream))
            {
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                AddCommonHeaders(content, item, lastWriteUtc, sha256);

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

        public async Task<HashSet<int>> QueryReceivedChunksAsync(string uploadId, CancellationToken cancellationToken)
        {
            var received = new HashSet<int>();
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Head, _uploadUri))
                {
                    request.Headers.Add("X-Upload-Id", uploadId);
                    ApplyAuthHeader(request);
                    using (var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            return received;
                        }
                        IEnumerable<string> values;
                        if (!response.Headers.TryGetValues("X-Chunk-Received", out values))
                        {
                            return received;
                        }
                        foreach (var value in values)
                        {
                            foreach (var part in value.Split(','))
                            {
                                int index;
                                if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
                                {
                                    received.Add(index);
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // 服务端异常 / 超时：按未上传处理，退化为整文件重传
            }
            return received;
        }

        public async Task<bool> UploadChunkAsync(
            UploadItem item,
            string sha256,
            DateTime lastWriteUtc,
            string uploadId,
            int index,
            int total,
            byte[] buffer,
            int count,
            CancellationToken cancellationToken)
        {
            if (item == null) throw new ArgumentNullException("item");
            using (var content = new ByteArrayContent(buffer, 0, count))
            {
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                AddCommonHeaders(content, item, lastWriteUtc, sha256);
                content.Headers.Add("X-Upload-Id", uploadId);
                content.Headers.Add("X-Chunk-Index", index.ToString(CultureInfo.InvariantCulture));
                content.Headers.Add("X-Chunk-Total", total.ToString(CultureInfo.InvariantCulture));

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

        public async Task<bool> UploadBatchAsync(
            string accountId,
            string tarPath,
            string sha256,
            int itemCount,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(tarPath) || !File.Exists(tarPath)) return false;
            using (var stream = new FileStream(tarPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var content = new StreamContent(stream))
            {
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                content.Headers.Add("X-Account", accountId ?? string.Empty);
                content.Headers.Add("X-Sha256", sha256);
                content.Headers.Add("X-Item-Count", itemCount.ToString(CultureInfo.InvariantCulture));

                using (var request = new HttpRequestMessage(HttpMethod.Post, _batchUri))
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

        public async Task<RowSyncRawResponse> SendDatabaseChangesAsync(
            string accountId,
            string payloadJson,
            CancellationToken cancellationToken)
        {
            // 行级载荷超时收窄到 UploadTimeout（HttpClient.Timeout 已放大给文件通道）
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeoutCts.CancelAfter(_rowTimeout);
                using (var content = new StringContent(payloadJson ?? string.Empty, Encoding.UTF8, "application/json"))
                using (var request = new HttpRequestMessage(HttpMethod.Post, _databaseChangesUri))
                {
                    request.Content = content;
                    // 服务端从 X-Account 取账号(契约与 files 通道一致),缺失直接 400
                    request.Headers.Add("X-Account", accountId ?? string.Empty);
                    ApplyAuthHeader(request);
                    using (var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false))
                    {
                        var body = response.IsSuccessStatusCode
                            ? await response.Content.ReadAsStringAsync().ConfigureAwait(false)
                            : null;
                        return new RowSyncRawResponse
                        {
                            IsSuccessStatusCode = response.IsSuccessStatusCode,
                            Body = body,
                        };
                    }
                }
            }
        }

        private void AddCommonHeaders(HttpContent content, UploadItem item, DateTime lastWriteUtc, string sha256)
        {
            // header 名称与服务端 /api/sync/files 契约对齐；body 只承载原始文件内容
            content.Headers.Add("X-Account", item.AccountId ?? string.Empty);
            content.Headers.Add("X-Path", Uri.EscapeDataString((item.RelativePath ?? string.Empty).Replace('\\', '/')));
            content.Headers.Add("X-Content-Kind", item.ContentKind ?? "file");
            content.Headers.Add("X-Sha256", sha256);
            content.Headers.Add("X-Mtime", lastWriteUtc.ToString("o", CultureInfo.InvariantCulture));
        }

        private void ApplyAuthHeader(HttpRequestMessage request)
        {
            if (request == null || string.IsNullOrWhiteSpace(_serverAuthToken)) return;
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _serverAuthToken);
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
