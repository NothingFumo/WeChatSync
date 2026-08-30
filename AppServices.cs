using System;
using WeChatSync.KeyChain;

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
        private FileMirrorService _mirror;
        private KeySyncService _keySync;

        public AppServices(SyncConfig config)
        {
            _config = config;
        }

        public void Start()
        {
            _uploadClient = new HttpUploadClient(_config.ServerBaseUrl, _config.UploadTimeout);
            _checkpoint = new SyncCheckpointStore(_config.CheckpointPath);
            _queue = new UploadQueue(_uploadClient, _checkpoint, _config.UploadConcurrency, _config.RetryDelay);
            _queue.Start();

            _keyStore = new KeyStore(_config);
            _keyStore.Start();

            _keySync = new KeySyncService(_config, _keyStore, _queue);
            _keySync.Start();

            _mirror = new FileMirrorService(_config, _checkpoint, _queue);
            _mirror.Start();
        }

        public void Dispose()
        {
            if (_mirror != null)
            {
                _mirror.Dispose();
                _mirror = null;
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
        }
    }
}
