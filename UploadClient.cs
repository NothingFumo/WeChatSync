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
using WeChatSync.RowSync;

namespace WeChatSync
{
    /// <summary>文件上传客户端抽象，便于测试注入。</summary>
    public interface IUploadClient
    {
        Task<bool> UploadAsync(UploadItem item, CancellationToken cancellationToken);
    }

    /// <summary>小文件批包上传客户端抽象。</summary>
    public interface IBatchUploadClient
    {
        /// <summary>上传 tar 批包；itemCount 仅用于服务端日志与校验辅助。</summary>
        Task<bool> UploadBatchAsync(string accountId, string tarPath, string sha256, int itemCount, CancellationToken cancellationToken);
    }

    /// <summary>
    /// 服务器契约客户端：
    /// POST /api/sync/files（octet-stream + X-* 头，sha256 供服务端校验落盘）
    /// POST /api/sync/database-changes（JSON 载荷，batchId/highWatermark 幂等）
    /// 可选 Bearer。数据库文件与密钥文件均走 files 端点原样上传。
    /// </summary>
    public sealed class HttpUploadClient : IUploadClient, IBatchUploadClient, IRowSyncTransport, IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly Uri _uploadUri;
        private readonly Uri _batchUri;
        private readonly Uri _databaseChangesUri;
        private readonly string _serverAuthToken;
        private readonly TimeSpan _fileTimeout;

        /// <summary>大文件分片阈值(超过则按 X-Upload-Id 分片,断点续传)。</summary>
        public long ChunkThreshold { get; set; }

        /// <summary>分片大小。</summary>
        public int ChunkSize { get; set; }
        private readonly TimeSpan _rowTimeout;

        private static TimeSpan MaxTimeout(TimeSpan a, TimeSpan? b)
        {
            if (b == null || b.Value <= a) return a;
            return b.Value;
        }
        private bool _disposeClient;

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
            // 全局超时取两者较大：文件上传（大媒体）受 HttpClient.Timeout 硬限制，
            // 若保持 60s 会覆盖 CTS 的 10min；行级载荷改用 CTS 收窄
            _httpClient.Timeout = MaxTimeout(timeout, fileTimeout);
            _fileTimeout = fileTimeout ?? timeout;
            _rowTimeout = timeout;
            // 分片阈值/尺寸取 4MB/2MB：4 并发缓冲上限 8MB 且请求数减半，
            // 每次调用复用同一个分片缓冲，消除逐片 LOH 分配抖动。
            ChunkThreshold = 4 * 1024 * 1024;
            ChunkSize = 2 * 1024 * 1024;
            var baseUrl = serverBaseUrl.TrimEnd('/');
            _uploadUri = new Uri(baseUrl + "/api/sync/files");
            _batchUri = new Uri(baseUrl + "/api/sync/files-batch");
            _databaseChangesUri = new Uri(baseUrl + "/api/sync/database-changes");
            _serverAuthToken = string.IsNullOrWhiteSpace(serverAuthToken) ? string.Empty : serverAuthToken.Trim();
        }

        /// <summary>
        /// 上传单个文件(单请求,契约 v1 不分片)。微信媒体单文件最大约百 MB,
        /// 本机/内网同步单请求足够;失败由 UploadQueue 整体重试。
        /// </summary>
        public async Task<bool> UploadAsync(UploadItem item, CancellationToken cancellationToken)
        {
            if (item == null) throw new ArgumentNullException("item");
            if (!File.Exists(item.SourcePath)) return false;

            var file = new FileInfo(item.SourcePath);
            item.UploadedLength = file.Length;
            item.UploadedLastWriteUtc = file.LastWriteTimeUtc;

            var sha256 = ComputeSha256(item.SourcePath);
            if (ChunkThreshold > 0 && file.Length > ChunkThreshold)
            {
                return await UploadChunkedAsync(item, file, sha256, cancellationToken).ConfigureAwait(false);
            }
            return await UploadWholeAsync(item, file, sha256, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// 大文件分片上传：按 X-Upload-Id/X-Chunk-Index/X-Chunk-Total 逐片上传，
        /// 服务端落片并在末片组装校验；断点续传由服务端幂等（重复片覆盖写）保证。
        /// </summary>
        private async Task<bool> UploadChunkedAsync(UploadItem item, FileInfo file, string sha256, CancellationToken cancellationToken)
        {
            var size = (int)Math.Max(1, ChunkSize);
            var total = (int)((file.Length + size - 1) / size);
            var uploadId = sha256.Substring(0, 32) + "-" + file.Length.ToString(CultureInfo.InvariantCulture);
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeoutCts.CancelAfter(_fileTimeout);
                // 断点续传：先问服务端已落哪些分片，避免中断后整文件重传
                var received = await QueryReceivedChunksAsync(uploadId, timeoutCts.Token).ConfigureAwait(false);
                var buffer = new byte[size]; // 每次上传复用一块 1MB 缓冲，避免逐片 new byte[8MB] 堆入 LOH
                for (var index = 0; index < total; index++)
                {
                    // 已落分片跳过；但末片始终重发——服务端的组装动作挂在末片上，
                    // 若上次末片已落却未组装成功，跳过就永远不会补组。
                    if (index != total - 1 && received.Contains(index))
                    {
                        continue;
                    }
                    var offset = (long)index * size;
                    var length = (int)Math.Min(size, file.Length - offset);
                    using (var stream = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        stream.Seek(offset, SeekOrigin.Begin);
                        var read = 0;
                        while (read < length)
                        {
                            var n = stream.Read(buffer, read, length - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        if (read < length) return false; // 文件被截断
                    }

                    using (var content = new ByteArrayContent(buffer, 0, length))
                    {
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        AddCommonHeaders(content, item, file, sha256);
                        content.Headers.Add("X-Upload-Id", uploadId);
                        content.Headers.Add("X-Chunk-Index", index.ToString(CultureInfo.InvariantCulture));
                        content.Headers.Add("X-Chunk-Total", total.ToString(CultureInfo.InvariantCulture));

                        using (var request = new HttpRequestMessage(HttpMethod.Post, _uploadUri))
                        {
                            request.Content = content;
                            ApplyAuthHeader(request);
                            using (var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false))
                            {
                                if (!response.IsSuccessStatusCode) return false;
                            }
                        }
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// 查询服务端已落分片（`HEAD /api/sync/files` + `X-Upload-Id`，
        /// 响应头 `X-Chunk-Received` 形如 "0,1,2"）。
        /// 服务端不支持或网络异常时返回空集，退化为整文件重传——不影响正确性。
        /// </summary>
        private async Task<HashSet<int>> QueryReceivedChunksAsync(string uploadId, CancellationToken cancellationToken)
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
                // 服务端异常 / 超时：按未上传处理
            }
            return received;
        }

        /// <summary>上传 tar 批包（大量小文件合并，服务端解包落盘）。</summary>
        public async Task<bool> UploadBatchAsync(string accountId, string tarPath, string sha256, int itemCount, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(tarPath) || !File.Exists(tarPath)) return false;
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeoutCts.CancelAfter(_fileTimeout);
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
                        using (var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false))
                        {
                            return response.IsSuccessStatusCode;
                        }
                    }
                }
            }
        }

        private async Task<bool> UploadWholeAsync(UploadItem item, FileInfo file, string sha256, CancellationToken cancellationToken)
        {
            // 大媒体单请求用独立宽松超时（_fileTimeout），避免 60s 全局超时切掉 GB 级上传
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeoutCts.CancelAfter(_fileTimeout);
                // 微信仍可能写入；允许共享读，避免短暂占用导致整轮同步失败
                using (var stream = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var content = new StreamContent(stream))
                {
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    AddCommonHeaders(content, item, file, sha256);

                    using (var request = new HttpRequestMessage(HttpMethod.Post, _uploadUri))
                    {
                        request.Content = content;
                        ApplyAuthHeader(request);
                        using (var response = await _httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false))
                        {
                            return response.IsSuccessStatusCode;
                        }
                    }
                }
            }
        }

        private void AddCommonHeaders(HttpContent content, UploadItem item, FileInfo file, string sha256)
        {
            // header 名称与服务端 /api/sync/files 契约 v1 对齐；body 只承载原始文件内容
            content.Headers.Add("X-Account", item.AccountId ?? string.Empty);
            content.Headers.Add("X-Path", Uri.EscapeDataString((item.RelativePath ?? string.Empty).Replace('\\', '/')));
            content.Headers.Add("X-Content-Kind", item.ContentKind ?? "file");
            content.Headers.Add("X-Sha256", sha256);
            content.Headers.Add("X-Mtime", file.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture));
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

        private void ApplyAuthHeader(HttpRequestMessage request)
        {
            if (request == null || string.IsNullOrWhiteSpace(_serverAuthToken)) return;
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _serverAuthToken);
        }

        /// <summary>sha256 是服务端确认"原样保存"的边界：服务端对落盘内容重算，不匹配则拒绝。</summary>
        private static string ComputeSha256(string path)
        {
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
