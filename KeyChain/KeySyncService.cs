using System;
using System.Collections.Generic;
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
        private readonly UploadModule _upload;
        private readonly object _versionedKeysRoot = new object();
        private readonly HashSet<string> _versionedDbKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _subscribed;


        public KeySyncService(SyncConfig config, KeyStore keyStore, UploadModule upload)
        {
            _config = config;
            _keyStore = keyStore;
            _upload = upload;
        }

        public void Start()
        {
            // 本地已版本化的 dbKey 一次性载入内存；启动时补传尚未版本化的缓存密钥
            LoadVersionedDbKeys();
            foreach (var key in _keyStore.Snapshot())
            {
                UploadVersion(key);
            }
            _keyStore.KeyChanged += OnKeyChanged;
            _subscribed = true;
        }

        private void OnKeyChanged(object sender, WeChatKeyResult key)
        {
            UploadVersion(key);
        }


        private void UploadVersion(WeChatKeyResult key)
        {
                        if (key == null || string.IsNullOrWhiteSpace(key.WxId) || string.IsNullOrWhiteSpace(key.DbKey))
            {
                return;
            }
            lock (_versionedKeysRoot)
            {
                if (!_versionedDbKeys.Add(key.DbKey))
                {
                    return; // 同 dbKey 已版本化（dbKey 生成后不变），不重复
                }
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

                _upload.Enqueue(new UploadItem
                {
                    AccountId = key.WxId,
                    SourcePath = localPath,
                    RelativePath = relativePath,
                    ContentKind = "key"
                });

            }
            catch (Exception)
            {
                lock (_versionedKeysRoot)
                {
                    _versionedDbKeys.Remove(key.DbKey);
                }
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

        /// <summary>启动时一次性读取本地版本文件中的 dbKey，建立内存去重索引（事件路径不再扫盘）。</summary>
        private void LoadVersionedDbKeys()
        {
            try
            {
                var root = _config.KeyVersionDirectory;
                if (!Directory.Exists(root))
                {
                    return;
                }
                foreach (var directory in Directory.GetDirectories(root))
                {
                    foreach (var file in Directory.GetFiles(directory, "*.txt"))
                    {
                        try
                        {
                            foreach (var line in File.ReadLines(file))
                            {
                                if (line.StartsWith("dbKey:", StringComparison.Ordinal))
                                {
                                    var dbKey = line.Substring("dbKey:".Length).Trim();
                                    if (!string.IsNullOrEmpty(dbKey))
                                    {
                                        lock (_versionedKeysRoot)
                                        {
                                            _versionedDbKeys.Add(dbKey);
                                        }
                                    }
                                    break;
                                }
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_subscribed)
            {
                _keyStore.KeyChanged -= OnKeyChanged;

                _subscribed = false;
            }
        }
    }
}
