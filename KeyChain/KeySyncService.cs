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
            if (HasVersionWithSameKey(key))
            {
                return; // 同 dbKey 已上传过（dbKey 生成后不变），不重复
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
                RestrictFileAccess(localPath);

                _queue.Enqueue(new UploadItem
                {
                                        AccountId = key.WxId,
                    SourcePath = localPath,
                    RelativePath = relativePath,
                    ContentKind = "key"
                });

            }
            catch (Exception ex)
            {

            }
        }

        /// <summary>密钥文件仅当前用户可读（与 secrets/ 的 DPAPI 同等级保护）。</summary>
        private static void RestrictFileAccess(string path)
        {
            try
            {
                var security = System.IO.File.GetAccessControl(path);
                var currentUser = System.Security.Principal.WindowsIdentity.GetCurrent().User;
                security.SetAccessRuleProtection(true, false); // 禁用继承
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    currentUser,
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.AccessControlType.Allow));
                System.IO.File.SetAccessControl(path, security);
            }
            catch
            {
                // ACL 设置失败不影响同步主流程
            }
        }

        /// <summary>本地版本目录中是否已存在同 dbKey 的版本文件（失效重提取会拿到相同 key，去重避免重复上传）。</summary>
        private bool HasVersionWithSameKey(WeChatKeyResult key)
        {
            try
            {
                var directory = Path.Combine(_config.KeyVersionDirectory, key.WxId);
                if (!Directory.Exists(directory))
                {
                    return false;
                }
                var marker = "dbKey:" + key.DbKey;
                foreach (var file in Directory.GetFiles(directory, "*.txt"))
                {
                    if (File.ReadAllText(file).Contains(marker))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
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
