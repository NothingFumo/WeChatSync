using System;
using WeChatSync.KeyChain;

namespace WeChatSync
{
    /// <summary>
    /// 服务组件容器：随批次装配密钥链、文件镜像、行级同步与防撤回部署。
    /// </summary>
    internal sealed class AppServices : IDisposable
    {
               private readonly SyncConfig _config;
        private KeyStore _keyStore;

        public AppServices(SyncConfig config)
        {
            _config = config;
        }

        public void Start()
        {
                        _keyStore = new KeyStore(_config);
            _keyStore.Start();
        }

        public void Dispose()
               {
            if (_keyStore != null)
            {
                _keyStore.Dispose();
                _keyStore = null;
            }
        }
    }
}
