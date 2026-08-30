using System;

namespace WeChatSync
{
    /// <summary>
    /// 服务组件容器：随批次装配密钥链、文件镜像、行级同步与防撤回部署。
    /// </summary>
    internal sealed class AppServices : IDisposable
    {
        private readonly SyncConfig _config;

        public AppServices(SyncConfig config)
        {
            _config = config;
        }

        public void Start()
        {
            Log.Info("服务组件尚未装配（骨架阶段）");
        }

        public void Dispose()
        {
        }
    }
}
