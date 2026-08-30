using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync.KeyChain
{
    /// <summary>
    /// 密钥仓库：内存缓存 + DPAPI 加密落盘 + 运行时刷新循环。
    /// 数据库同步通过 <see cref="GetKey"/> 获取密钥，无密钥时被门控不启动。
    /// </summary>
    public sealed class KeyStore : IDisposable
    {
        private readonly SyncConfig _config;
        private readonly object _syncRoot = new object();
        private readonly Dictionary<string, WeChatKeyResult> _byWxid =
            new Dictionary<string, WeChatKeyResult>(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private Task _refreshLoop;

        /// <summary>新账号密钥或密钥变化时触发（供密钥同步服务上传服务器）。</summary>
        public event EventHandler<WeChatKeyResult> KeyRefreshed;

        public KeyStore(SyncConfig config)
        {
            _config = config;
        }

        public void Start()
        {
            LoadFromDisk();
            _refreshLoop = Task.Run(() => RefreshLoop(_cancellation.Token));
            Log.Info("密钥仓库已启动");
        }

        /// <summary>取指定账号密钥；未获取到时返回 null（数据库同步被门控）。</summary>
        public WeChatKeyResult GetKey(string wxid)
        {
            lock (_syncRoot)
            {
                WeChatKeyResult result;
                return !string.IsNullOrEmpty(wxid) && _byWxid.TryGetValue(wxid, out result)
                    ? result
                    : null;
            }
        }


        /// <summary>外部密钥源注入（测试/扩展密钥提供方），立即落盘。</summary>
        public void Seed(WeChatKeyResult key)
        {
            if (key == null || string.IsNullOrWhiteSpace(key.WxId) || string.IsNullOrWhiteSpace(key.DbKey))
            {
                return;
            }
            lock (_syncRoot)
            {
                _byWxid[key.WxId] = key;
            }
            SaveToDisk(key);
        }

        public IReadOnlyList<WeChatKeyResult> Snapshot()
        {
            lock (_syncRoot)
            {
                return new List<WeChatKeyResult>(_byWxid.Values);
            }
        }

        private async Task RefreshLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    // Weixin 未登录/未运行时返回 null，静默重试
                    var result = WeChatKeyExtractor.Extract();
                    if (result != null && !string.IsNullOrWhiteSpace(result.WxId))
                    {
                        bool isNew;
                        lock (_syncRoot)
                        {
                            WeChatKeyResult existing;
                            isNew = !_byWxid.TryGetValue(result.WxId, out existing)
                                    || !string.Equals(existing.DbKey, result.DbKey, StringComparison.OrdinalIgnoreCase);
                            if (isNew)
                            {
                                _byWxid[result.WxId] = result;
                            }
                        }

                        if (isNew)
                        {
                            SaveToDisk(result);
                            Log.Info(string.Format("密钥已获取: wxid={0} dbKey={1}…", result.WxId, SafePrefix(result.DbKey)));
                            var handler = KeyRefreshed;
                            if (handler != null)
                            {
                                handler(this, result);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("密钥刷新失败: " + ex.Message);
                }

                try
                {
                    await Task.Delay(_config.KeyRefreshInterval, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private string SecretPath(string wxid)
        {
            return Path.Combine(_config.SecretDirectory, wxid + ".json");
        }

        private void SaveToDisk(WeChatKeyResult result)
        {
            try
            {
                Directory.CreateDirectory(_config.SecretDirectory);
                var payload = new StringBuilder();
                payload.Append("{\"wxid\":").Append(JsonEscape(result.WxId));
                payload.Append(",\"dbKey\":").Append(JsonEscape(result.DbKey));
                payload.Append(",\"imageXorKey\":").Append(JsonEscape(result.ImageXorKey));
                payload.Append(",\"imageAesKey\":").Append(JsonEscape(result.ImageAesKey));
                payload.Append(",\"dataPath\":").Append(JsonEscape(result.DataPath));
                payload.Append(",\"extractedAtUtc\":").Append(JsonEscape(result.ExtractedAtUtc.ToString("o")));
                payload.Append('}');

                // DPAPI 当前用户加密，密钥不以明文落盘
                var encrypted = ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(payload.ToString()),
                    Entropy,
                    DataProtectionScope.CurrentUser);
                File.WriteAllText(SecretPath(result.WxId), Convert.ToBase64String(encrypted));
            }
            catch (Exception ex)
            {
                Log.Warn("密钥落盘失败: " + ex.Message);
            }
        }

        private void LoadFromDisk()
        {
            try
            {
                if (!Directory.Exists(_config.SecretDirectory))
                {
                    return;
                }
                foreach (var file in Directory.GetFiles(_config.SecretDirectory, "*.json"))
                {
                    try
                    {
                        var encrypted = Convert.FromBase64String(File.ReadAllText(file));
                        var json = Encoding.UTF8.GetString(
                            ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser));
                        var wxid = ReadJsonString(json, "wxid");
                        var dbKey = ReadJsonString(json, "dbKey");
                        if (string.IsNullOrEmpty(wxid) || string.IsNullOrEmpty(dbKey))
                        {
                            continue;
                        }
                        var cached = new WeChatKeyResult
                        {
                            WxId = wxid,
                            DbKey = dbKey,
                            ImageXorKey = ReadJsonString(json, "imageXorKey"),
                            ImageAesKey = ReadJsonString(json, "imageAesKey"),
                            DataPath = ReadJsonString(json, "dataPath"),
                            ExtractedAtUtc = ParseUtc(ReadJsonString(json, "extractedAtUtc"))
                        };
                        lock (_syncRoot)
                        {
                            _byWxid[wxid] = cached;
                        }
                    }
                    catch
                    {
                        // 解密失败（DPAPI 用户变更等）跳过，运行时刷新会重建
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("密钥缓存加载失败: " + ex.Message);
            }
        }

        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WeChatSync.KeyStore.v1");

        private static string ReadJsonString(string json, string key)
        {
            var marker = "\"" + key + "\":\"";
            var start = json.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0)
            {
                return null;
            }
            start += marker.Length;
            var end = json.IndexOf('"', start);
            if (end < 0)
            {
                return null;
            }
            return json.Substring(start, end - start);
        }

        private static DateTime ParseUtc(string value)
        {
            DateTime parsed;
            return DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out parsed)
                ? parsed
                : DateTime.UtcNow;
        }

        private static string JsonEscape(string value)
        {
            return "\"" + (value ?? string.Empty)
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n") + "\"";
        }

        private static string SafePrefix(string dbKey)
        {
            return string.IsNullOrEmpty(dbKey) ? "(空)" : dbKey.Substring(0, Math.Min(8, dbKey.Length));
        }

        public void Dispose()
        {
            _cancellation.Cancel();
            try
            {
                if (_refreshLoop != null)
                {
                    _refreshLoop.Wait(TimeSpan.FromSeconds(3));
                }
            }
            catch
            {
                // 取消时任务可能抛 OperationCanceledException
            }
            _cancellation.Dispose();
        }
    }
}
