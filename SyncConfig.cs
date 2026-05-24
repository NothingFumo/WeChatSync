using System;
using System.IO;

namespace WeChatSync
{
    /// <summary>
    /// 后台同步运行参数。默认值面向本机微信目录和本地 WeFlow 服务，
    /// 环境变量覆盖用于测试、部署或临时切换服务端地址。
    /// </summary>
    public sealed class SyncConfig
    {
        public SyncConfig()
        {
            // 默认路径覆盖新版微信常见的 xwechat_files 目录；老版目录由图片密钥扫描另行兜底。
            RootSearchPath = GetDefaultRootSearchPath();
            ServerBaseUrl = "http://127.0.0.1:5032";
            ServerAuthToken = string.Empty;
            StateDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WeChatSync",
                "sync");
            FullScanInterval = TimeSpan.FromMinutes(30);
            RetryDelay = TimeSpan.FromSeconds(15);
            UploadTimeout = TimeSpan.FromSeconds(60);
            EnableRealtimeWatch = true;
            DatabaseRowBatchSize = 1000;
            ClientMachineId = Environment.MachineName;
        }

        public string RootSearchPath { get; set; }
        public string ServerBaseUrl { get; set; }
        public string ServerAuthToken { get; set; }
        public string StateDirectory { get; set; }
        public TimeSpan FullScanInterval { get; set; }
        public TimeSpan RetryDelay { get; set; }
        public TimeSpan UploadTimeout { get; set; }
        public bool EnableRealtimeWatch { get; set; }
        public int DatabaseRowBatchSize { get; set; }
        public string ClientMachineId { get; set; }

        public string CheckpointPath
        {
            // checkpoint 与状态数据放在同一个状态目录，便于清理和迁移。
            get { return Path.Combine(StateDirectory, "sync-checkpoint.txt"); }
        }

        public string DatabaseRowCursorPath
        {
            get { return Path.Combine(StateDirectory, "database-row-cursors.txt"); }
        }

        public string SecretDirectory
        {
            get { return Path.Combine(StateDirectory, "secrets"); }
        }

        public string ImageSecretDirectory
        {
            get { return Path.Combine(StateDirectory, "image-secrets"); }
        }

        public string SnapshotDirectory
        {
            get { return Path.Combine(StateDirectory, "snapshots"); }
        }

        /// <summary>
        /// 从环境变量读取部署覆盖项，未设置时保持构造函数中的本地默认值。
        /// </summary>
        public static SyncConfig FromEnvironment()
        {
            var config = new SyncConfig();
            var root = Environment.GetEnvironmentVariable("WECHATSYNC_WECHAT_ROOT");
            var server = Environment.GetEnvironmentVariable("WECHATSYNC_SERVER_URL");
            var serverToken = Environment.GetEnvironmentVariable("WECHATSYNC_SERVER_TOKEN");
            var state = Environment.GetEnvironmentVariable("WECHATSYNC_STATE_DIR");
            var rowBatchSize = Environment.GetEnvironmentVariable("WECHATSYNC_DB_ROW_BATCH_SIZE");
            var clientMachineId = Environment.GetEnvironmentVariable("WECHATSYNC_CLIENT_MACHINE_ID");

            // 只覆盖显式提供的值，未设置项继续使用安全默认值。
            if (!string.IsNullOrWhiteSpace(root)) config.RootSearchPath = root;
            if (!string.IsNullOrWhiteSpace(server)) config.ServerBaseUrl = server.TrimEnd('/');
            if (!string.IsNullOrWhiteSpace(serverToken)) config.ServerAuthToken = serverToken.Trim();
            if (!string.IsNullOrWhiteSpace(state)) config.StateDirectory = state;
            if (!string.IsNullOrWhiteSpace(clientMachineId)) config.ClientMachineId = clientMachineId.Trim();
            int parsedRowBatchSize;
            if (!string.IsNullOrWhiteSpace(rowBatchSize)
                && int.TryParse(rowBatchSize, out parsedRowBatchSize)
                && parsedRowBatchSize > 0)
            {
                config.DatabaseRowBatchSize = parsedRowBatchSize;
            }

            return config;
        }

        private static string GetDefaultRootSearchPath()
        {
            var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
            if (string.IsNullOrWhiteSpace(userProfile))
            {
                userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            return Path.Combine(userProfile, "Documents", "xwechat_files");
        }
    }
}
