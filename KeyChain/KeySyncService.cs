using System;
using System.IO;
using System.Text;

namespace WeChatSync.KeyChain
{
    /// <summary>
    /// 密钥版本化同步：KeyStore 每获取到新密钥，即生成
    /// keys/&lt;wxid&gt;/&lt;时间戳&gt;.txt 版本文件（本地留存 + 上传服务器），
    /// 追加不覆盖，保留历史密钥供兼容库解密。
    /// </summary>
    public sealed class KeySyncService : IDisposable
    {
        private readonly SyncConfig _config;
        private readonly KeyStore _keyStore;
        private readonly UploadQueue _queue;
        private bool _subscribed;

        public KeySyncService(SyncConfig config, KeyStore keyStore, UploadQueue queue)
        {
            _config = config;
            _keyStore = keyStore;
            _queue = queue;
        }

        public void Start()
        {
            // 启动时补传本地缓存的密钥（checkpoint 会跳过已同步版本）
            foreach (var key in _keyStore.Snapshot())
            {
                UploadVersion(key);
            }
            _keyStore.KeyRefreshed += OnKeyRefreshed;
            _subscribed = true;
            Log.Info("密钥同步服务已启动");
        }

        private void OnKeyRefreshed(object sender, WeChatKeyResult key)
        {
            UploadVersion(key);
        }

        private void UploadVersion(WeChatKeyResult key)
        {
                        if (key == null || string.IsNullOrWhiteSpace(key.WxId) || string.IsNullOrWhiteSpace(key.DbKey))
            {
                return;
            }

            try
            {
                var timestamp = (key.ExtractedAtUtc == default(DateTime) ? DateTime.UtcNow : key.ExtractedAtUtc)
                    .ToString("yyyyMMddHHmmssfff");
                                var relativePath = "keys/" + key.WxId + "/" + timestamp + ".txt";

                                var localDirectory = Path.Combine(_config.KeyVersionDirectory, key.WxId);
                Directory.CreateDirectory(localDirectory);
                var localPath = Path.Combine(localDirectory, timestamp + ".txt");

                var content = new StringBuilder();
                                content.Append("wxid:").Append(key.WxId).Append('\n');
                content.Append("dbKey:").Append(key.DbKey).Append('\n');
                content.Append("imageXorKey:").Append(key.ImageXorKey).Append('\n');
                content.Append("imageAesKey:").Append(key.ImageAesKey).Append('\n');
                if (!string.IsNullOrEmpty(key.DataPath))
                {
                    content.Append("dataPath:").Append(key.DataPath).Append('\n');
                }
                content.Append("extractedAtUtc:").Append(key.ExtractedAtUtc.ToString("o")).Append('\n');

                File.WriteAllText(localPath, content.ToString(), Encoding.UTF8);

                _queue.Enqueue(new UploadItem
                {
                                        AccountId = key.WxId,
                    SourcePath = localPath,
                    RelativePath = relativePath,
                    ContentKind = "key"
                });
                Log.Info("密钥版本文件已入队上传: " + relativePath);
            }
            catch (Exception ex)
            {
                Log.Warn("密钥版本文件生成失败: " + ex.Message);
            }
        }

        public void Dispose()
        {
            if (_subscribed)
            {
                _keyStore.KeyRefreshed -= OnKeyRefreshed;
                _subscribed = false;
            }
        }
    }
}
