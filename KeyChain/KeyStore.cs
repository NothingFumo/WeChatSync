using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync.KeyChain
{
    /// <summary>
    /// 密钥仓库：内存缓存 + DPAPI 加密落盘 + 运行时刷新循环，经 IKeyExtractor adapter
    /// 获取密钥（生产封装 WeChatKeyExtractor，测试注入 fake）。KeyChanged 只在
    /// (wxid, dbKey) 首次出现或变化时触发；数据库同步通过 <see cref="GetKey"/> 取密钥。
    /// </summary>
    public sealed class KeyStore : IDisposable
    {
        private readonly SyncConfig _config;
        private readonly IKeyExtractor _extractor;
        private readonly object _syncRoot = new object();
        private readonly Dictionary<string, WeChatKeyResult> _byWxid =
            new Dictionary<string, WeChatKeyResult>(StringComparer.OrdinalIgnoreCase);
        // 已通知过的 dbKey（跨失效保留）：失效后重提取同值不重复触发 KeyChanged
        private readonly Dictionary<string, string> _lastNotifiedKeys =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly ManualResetEventSlim _keyInvalidated = new ManualResetEventSlim(false);
        private DateTime _lastInvalidatedAt = DateTime.MinValue;
        private Task _refreshLoop;

        /// <summary>只在 (wxid, dbKey) 首次出现或变化时触发；失效后重提取相同 dbKey 不触发。</summary>
        public event EventHandler<WeChatKeyResult> KeyChanged;

        public KeyStore(SyncConfig config) : this(config, new WeChatKeyExtractorAdapter())
        {
        }

        internal KeyStore(SyncConfig config, IKeyExtractor extractor)
        {
            _config = config;
            _extractor = extractor ?? new WeChatKeyExtractorAdapter();
        }


        public void Start()
        {
            LoadFromDisk();
            _refreshLoop = Task.Run(() => RefreshLoop(_cancellation.Token));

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

        public IReadOnlyList<WeChatKeyResult> Snapshot()
        {
            lock (_syncRoot)
            {
                return new List<WeChatKeyResult>(_byWxid.Values);
            }
        }

        private async Task RefreshLoop(CancellationToken token)
        {
            var consecutiveFailures = 0;
            while (!token.IsCancellationRequested)
            {
                var missingAfterExtraction = false;
                // 隔离基准/测试开关：不读取任何 Weixin.exe 进程内存，也不提取真实密钥。
                if (_config.DisableKeyExtraction)
                {
                    try
                    {
                        await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }

                // dbKey 生成后不变：已有 key → 只等待失效信号，不周期提取
                if (HasAllKeys())
                {
                    try
                    {
                        _keyInvalidated.Wait(token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    _keyInvalidated.Reset();
                    continue;
                }

                // 缺 key（启动无缓存 / 失效后）：检测微信 → 完整提取一次
                try
                {
                    if (!_extractor.IsWeixinRunning())

                    {
                        consecutiveFailures = 0;
                        await Task.Delay(_config.KeyRefreshInterval, token).ConfigureAwait(false);
                        continue;
                    }

                    var results = _extractor.ExtractAll();
                    if (results.Count > 0)
                    {
                        foreach (var result in results)
                        {
                            if (result == null || string.IsNullOrWhiteSpace(result.WxId)) continue;
                            bool changed;
                            lock (_syncRoot)
                            {
                                string previousNotified;
                                changed = !_lastNotifiedKeys.TryGetValue(result.WxId, out previousNotified)
                                          || !string.Equals(previousNotified, result.DbKey, StringComparison.Ordinal);
                                _byWxid[result.WxId] = result;
                                if (changed) _lastNotifiedKeys[result.WxId] = result.DbKey;
                            }
                            // 媒体密钥：离线派生通道优先（可用真实 .dat 自验证），
                            // 内存提取的 imageXorKey/imageAesKey 依赖 cfg 槽位偏移，改版易算错
                            EnrichMediaKeys(result);
                            SaveToDisk(result);
                            if (changed)
                            {
                                var handler = KeyChanged;
                                if (handler != null)
                                {
                                    handler(this, result);
                                }
                            }
                        }
                        consecutiveFailures = 0;
                        // 只提取到部分已登录账号时（存在未登录账号目录、无 key），
                        // 不再按 60s 周期反复全量提取/重扫，退避到 5min 降低 CPU 峰值。
                        missingAfterExtraction = !HasAllKeys();
                    }
                    else
                    {
                        consecutiveFailures++;
                    }
                }
                catch (Exception)
                {
                    consecutiveFailures++;
                }

                // 提取失败（版本不兼容等）立即退避 5min——短间隔全量重试（读 175MB 模块）无意义
                var interval = consecutiveFailures > 0 || missingAfterExtraction
                    ? TimeSpan.FromMinutes(5)
                    : _config.KeyRefreshInterval;
                try
                {
                    await Task.Delay(interval, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        /// <summary>
        /// 用离线派生通道补齐/校正媒体密钥（imageXorKey / imageAesKey）。
        /// 派生值能用账号目录里的真实 `.dat` 密文验证，比内存槽位偏移更稳；
        /// 无派生结果（无 kvcomm 文件/无样本）时保留内存提取值。
        /// </summary>
        private void EnrichMediaKeys(WeChatKeyResult result)
        {
            if (result == null || string.IsNullOrWhiteSpace(result.WxId)) return;
            try
            {
                var dataPath = ResolveAccountDataPath(result);
                var derived = OfflineMediaKeyDeriver.TryDerive(result.WxId, dataPath);
                if (derived == null) return;
                // 未验证的派生只在内存值缺失时兜底；已验证的一律采用
                var hasMemoryValue = !string.IsNullOrWhiteSpace(result.ImageAesKey) &&
                                     !string.IsNullOrWhiteSpace(result.ImageXorKey);
                if (!derived.Verified && hasMemoryValue) return;
                result.ImageXorKey = "0x" + derived.XorKey.ToString("x", CultureInfo.InvariantCulture);
                result.ImageAesKey = derived.AesKeyHex;
            }
            catch
            {
                // 派生失败不影响主流程：内存提取值仍可用
            }
        }

        private string ResolveAccountDataPath(WeChatKeyResult result)
        {
            if (!string.IsNullOrWhiteSpace(result.DataPath) && Directory.Exists(result.DataPath))
            {
                return result.DataPath;
            }
            var root = AccountDiscovery.FindRoot(_config.RootSearchPath);
            if (root == null) return null;
            foreach (var account in AccountDiscovery.DiscoverAccounts(root))
            {
                if (string.Equals(account.Wxid, result.WxId, StringComparison.OrdinalIgnoreCase))
                {
                    return account.DirectoryPath;
                }
            }
            return null;
        }

        private bool HasAllKeys()
        {
            // 按已发现账号全集检查：单账号失效即缺；多账号下任一账号缺 key 都需提取
            var root = AccountDiscovery.FindRoot(_config.RootSearchPath);
            if (root == null)
            {
                return true; // 未定位账号目录不阻塞
            }
            var accounts = AccountDiscovery.DiscoverAccounts(root);
            if (accounts.Count == 0)
            {
                return true;
            }
            lock (_syncRoot)
            {
                foreach (var account in accounts)
                {
                    if (!_byWxid.ContainsKey(account.Wxid))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// 标记密钥失效（消费方打开库失败时调用）：清除内存与磁盘缓存并唤醒提取循环。
        /// dbKey 不变，重提取结果相同——缓存重建后恢复等待。
        /// </summary>
        public void InvalidateKey(string wxid)
        {
            // 冷却窗口：防抖动循环（非密钥根因的打开失败会反复触发失效）
            lock (_syncRoot)
            {
                if (DateTime.UtcNow - _lastInvalidatedAt < TimeSpan.FromMinutes(5))
                {
                    return;
                }
                _lastInvalidatedAt = DateTime.UtcNow;
                _byWxid.Remove(wxid ?? string.Empty);
            }
            if (!string.IsNullOrEmpty(wxid))
            {
                try
                {
                    var path = SecretPath(wxid);
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch
                {
                }
            }
            _keyInvalidated.Set();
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
            catch (Exception)
            {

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
                        // 老缓存可能缺媒体密钥（或内存槽位算错）：加载时用离线通道补齐
                        EnrichMediaKeys(cached);
                        lock (_syncRoot)
                        {
                            _byWxid[wxid] = cached;
                            _lastNotifiedKeys[wxid] = cached.DbKey;
                        }

                    }
                    catch
                    {
                        // 解密失败（DPAPI 用户变更等）跳过，运行时刷新会重建
                    }
                }
            }
            catch (Exception)
            {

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
            _keyInvalidated.Dispose();
            _cancellation.Dispose();
        }
    }
}
