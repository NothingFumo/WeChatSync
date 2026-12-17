using System;
using WeChatSync.KeyChain;
using WeChatSync.RowSync;

namespace WeChatSync
{
    /// <summary>
    /// 服务组件容器：密钥链、文件镜像、行级同步与防撤回部署的装配与生命周期管理。
    /// </summary>
    internal sealed class AppServices : IDisposable
    {
        private readonly SyncConfig _config;
        private KeyStore _keyStore;
        private HttpUploadClient _uploadClient;
        private SyncCheckpointStore _checkpoint;
        private UploadQueue _queue;
        private BatchUploadQueue _batchQueue;
        private AdaptiveThrottle _throttle;
        private FileMirrorService _mirror;
        private KeySyncService _keySync;
        private DatabaseRowCursorStore _rowCursorStore;
        private DatabaseSyncService _databaseSync;
        private readonly System.Collections.Generic.Dictionary<string, string> _notifiedKeys =
            new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
        private TriggerDeployer _triggerDeployer;
        private readonly SyncGate _gate = new SyncGate();
        private readonly System.Threading.CancellationTokenSource _lifetime =
            new System.Threading.CancellationTokenSource();

        public bool IsPaused { get { return _gate.IsPaused; } }

        public int PendingCount
        {
            get
            {
                return (_queue == null ? 0 : _queue.PendingCount)
                     + (_batchQueue == null ? 0 : _batchQueue.PendingCount)
                     + (_databaseSync == null ? 0 : _databaseSync.PendingCount);
            }
        }

        public void Pause()
        {
            _gate.Pause();
        }

        public void Resume()
        {
            _gate.Resume();
        }

        public AppServices(SyncConfig config)
        {
            _config = config;
        }

        public void Start()
        {
            _uploadClient = new HttpUploadClient(_config.ServerBaseUrl, _config.UploadTimeout, _config.ServerAuthToken, fileTimeout: _config.UploadFileTimeout);
            _checkpoint = new SyncCheckpointStore(_config.CheckpointPath);
            _throttle = new AdaptiveThrottle(_config.ThrottleMinDelay, _config.ThrottleMaxDelay);
            _queue = new UploadQueue(_uploadClient, _checkpoint, _config.UploadConcurrency, _config.RetryDelay, _gate);
            _queue.Start();
            // 小文件批包通道(大量小文件场景:请求数降三个数量级)
            _batchQueue = new BatchUploadQueue(_uploadClient, _checkpoint, _config, _throttle, _gate, _queue);
            _batchQueue.Start();

            _keyStore = new KeyStore(_config);
            _keyStore.KeyRefreshed += (sender, key) =>
            {
                try
                {
                    if (key == null || string.IsNullOrEmpty(key.WxId) || string.IsNullOrEmpty(key.DbKey)) return;
                    bool changed;
                    lock (_notifiedKeys)
                    {
                        string previous;
                        changed = !_notifiedKeys.TryGetValue(key.WxId, out previous)
                                  || !string.Equals(previous, key.DbKey, StringComparison.Ordinal);
                        if (changed) _notifiedKeys[key.WxId] = key.DbKey;
                    }
                    if (!changed) return;
                    if (_mirror != null) _mirror.RequestRescan();
                    if (_databaseSync != null) _databaseSync.RequestRescan();
                }
                catch
                {
                }
            };
            _keyStore.Start();

            _keySync = new KeySyncService(_config, _keyStore, _queue);
            _keySync.Start();

            _mirror = new FileMirrorService(_config, _checkpoint, _queue, _batchQueue, _throttle);

            _rowCursorStore = new DatabaseRowCursorStore(_config.DatabaseRowCursorPath);
            _databaseSync = new DatabaseSyncService(_config, _uploadClient, _keyStore, _rowCursorStore, _gate);
            _mirror.DatabaseFileChanged += _databaseSync.OnDatabaseFileChanged;
            _databaseSync.Start();

            _triggerDeployer = new TriggerDeployer(_config, _keyStore);
            _triggerDeployer.Start();
            // 数据库文件变更（可能新增消息表）→ 立即补装防撤回触发器，缩小保护窗口
            _mirror.DatabaseFileChanged += (accountId, relativePath, sourcePath) =>
            {
                if (relativePath != null && relativePath.IndexOf("/message/", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _triggerDeployer.RequestDeploy();
                }
            };

            _mirror.Start();
            ProcessMemoryTrimmer.Start(() => PendingCount, _lifetime.Token);
        }

        public void Dispose()
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            if (_mirror != null)
            {
                _mirror.DatabaseFileChanged -= _databaseSync.OnDatabaseFileChanged;
                _mirror.Dispose();
                _mirror = null;
            }
            if (_batchQueue != null)
            {
                _batchQueue.Dispose();
                _batchQueue = null;
            }
            if (_databaseSync != null)
            {
                _databaseSync.Dispose();
                _databaseSync = null;
            }
            if (_triggerDeployer != null)
            {
                _triggerDeployer.Dispose();
                _triggerDeployer = null;
            }
            if (_keySync != null)
            {
                _keySync.Dispose();
                _keySync = null;
            }
            if (_keyStore != null)
            {
                _keyStore.Dispose();
                _keyStore = null;
            }
            if (_queue != null)
            {
                _queue.Dispose();
                _queue = null;
            }
            if (_uploadClient != null)
            {
                _uploadClient.Dispose();
                _uploadClient = null;
            }
            if (_checkpoint != null)
            {
                _checkpoint.Dispose();
                _checkpoint = null;
            }
        }
    }
}
