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

namespace WeChatSync
{
    /// <summary>文件上传客户端抽象，便于测试注入。</summary>
    public interface IUploadClient
    {
        Task<bool> UploadAsync(UploadItem item, CancellationToken cancellationToken);
    }

    /// <summary>行级同步客户端抽象。</summary>
    public interface IDatabaseSyncClient
    {
        Task<bool> UploadDatabaseChangesAsync(DatabaseSyncItem item, CancellationToken cancellationToken);
    }

    /// <summary>
    /// 服务器契约客户端：
    /// POST /api/sync/files（octet-stream + X-* 头，sha256 供服务端校验落盘）
    /// POST /api/sync/database-changes（JSON 载荷，batchId/highWatermark 幂等）
    /// 可选 Bearer。数据库文件与密钥文件均走 files 端点原样上传。
    /// </summary>
    public sealed class HttpUploadClient : IUploadClient, IDatabaseSyncClient, IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly Uri _uploadUri;
        private readonly Uri _databaseChangesUri;
        private readonly string _clientMachineId;
        private readonly string _serverAuthToken;
        private bool _disposeClient;

        public HttpUploadClient(string serverBaseUrl, TimeSpan timeout)
            : this(new HttpClient(), serverBaseUrl, timeout)
        {
            _disposeClient = true;
        }

        public HttpUploadClient(HttpClient httpClient, string serverBaseUrl, TimeSpan timeout, string clientMachineId = null, string serverAuthToken = null)
        {
            if (httpClient == null) throw new ArgumentNullException("httpClient");
            if (string.IsNullOrWhiteSpace(serverBaseUrl)) throw new ArgumentException("Server base URL is required.", "serverBaseUrl");

            _httpClient = httpClient;
            _httpClient.Timeout = timeout;
            var baseUrl = serverBaseUrl.TrimEnd('/');
            _uploadUri = new Uri(baseUrl + "/api/sync/files");
            _databaseChangesUri = new Uri(baseUrl + "/api/sync/database-changes");
            _clientMachineId = string.IsNullOrWhiteSpace(clientMachineId) ? Environment.MachineName : clientMachineId.Trim();
            _serverAuthToken = string.IsNullOrWhiteSpace(serverAuthToken) ? string.Empty : serverAuthToken.Trim();
        }

        private const long ChunkSize = 4 * 1024 * 1024;
        private readonly Dictionary<string, HashSet<int>> _chunkProgress = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);

        /// <summary>
        /// 上传单个文件。超过分片阈值（4MB）时按片上传（断点续传）：
        /// 头 X-Upload-Id/X-Chunk-Index/X-Chunk-Total/X-Content-Range 标识分片，
        /// 服务器按 uploadId+index 幂等落片、末片组装（契约扩展，服务器需支持）；
        /// 已成功片在进程内记录，重试时跳过。小文件保持单请求。
        /// </summary>
        public async Task<bool> UploadAsync(UploadItem item, CancellationToken cancellationToken)
        {
            if (item == null) throw new ArgumentNullException("item");
            if (!File.Exists(item.SourcePath)) return false;

            var file = new FileInfo(item.SourcePath);
            item.UploadedLength = file.Length;
            item.UploadedLastWriteUtc = file.LastWriteTimeUtc;

            var sha256 = ComputeSha256(item.SourcePath);
            if (file.Length <= ChunkSize)
            {
                return await UploadWholeAsync(item, file, sha256, cancellationToken).ConfigureAwait(false);
            }

            var uploadId = sha256 + "-" + file.Length.ToString(CultureInfo.InvariantCulture);
            HashSet<int> done;
            if (!_chunkProgress.TryGetValue(uploadId, out done))
            {
                done = new HashSet<int>();
                _chunkProgress[uploadId] = done;
            }

            var totalChunks = (int)((file.Length + ChunkSize - 1) / ChunkSize);
            for (var index = 0; index < totalChunks; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (done.Contains(index))
                {
                    continue; // 断点续传：跳过已成功片
                }
                var start = index * ChunkSize;
                var end = Math.Min(start + ChunkSize, file.Length) - 1;

                using (var stream = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    stream.Seek(start, SeekOrigin.Begin);
                    var buffer = new byte[end - start + 1];
                    var read = 0;
                    while (read < buffer.Length)
                    {
                        var n = stream.Read(buffer, read, buffer.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read < buffer.Length)
                    {
                        return false; // 文件被截断
                    }

                    using (var content = new ByteArrayContent(buffer, 0, read))
                    {
                        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        AddCommonHeaders(content, item, file, sha256);
                        content.Headers.Add("X-Upload-Id", uploadId);
                        content.Headers.Add("X-Chunk-Index", index.ToString(CultureInfo.InvariantCulture));
                        content.Headers.Add("X-Chunk-Total", totalChunks.ToString(CultureInfo.InvariantCulture));
                        content.Headers.Add("X-Content-Range",
                            string.Format(CultureInfo.InvariantCulture, "bytes {0}-{1}/{2}", start, end, file.Length));

                        using (var request = new HttpRequestMessage(HttpMethod.Post, _uploadUri))
                        {
                            request.Content = content;
                            ApplyAuthHeader(request);
                            using (var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false))
                            {
                                if (!response.IsSuccessStatusCode)
                                {
                                    return false; // 队列重试时跳过已成功片
                                }
                                done.Add(index);
                            }
                        }
                    }
                }
            }

            if (done.Count == totalChunks)
            {
                _chunkProgress.Remove(uploadId);
            }
            return true;
        }

        private async Task<bool> UploadWholeAsync(UploadItem item, FileInfo file, string sha256, CancellationToken cancellationToken)
        {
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
                    using (var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false))
                    {
                        return response.IsSuccessStatusCode;
                    }
                }
            }
        }

        private void AddCommonHeaders(HttpContent content, UploadItem item, FileInfo file, string sha256)
        {
            // header 名称与服务端 /api/sync/files 轻量协议对齐；body 只承载原始文件内容
            content.Headers.Add("X-Account-Id", item.AccountId ?? string.Empty);
            content.Headers.Add("X-Client-Machine-Id", _clientMachineId);
            content.Headers.Add("X-Relative-Path", (item.RelativePath ?? string.Empty).Replace('\\', '/'));
            content.Headers.Add("X-Content-Kind", item.ContentKind ?? "file");
            content.Headers.Add("X-Size", file.Length.ToString(CultureInfo.InvariantCulture));
            content.Headers.Add("X-Sha256", sha256);
            content.Headers.Add("X-Last-Write-Time-Utc", file.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture));
        }

        public async Task<bool> UploadDatabaseChangesAsync(DatabaseSyncItem item, CancellationToken cancellationToken)
        {
            if (item == null) throw new ArgumentNullException("item");

            var json = DatabaseSyncPayload.Build(item);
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
