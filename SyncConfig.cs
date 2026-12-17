using System;
using System.IO;

namespace WeChatSync
{
    /// <summary>
    /// 后台同步运行参数。默认值面向本机微信目录和本地服务器，
    /// 环境变量覆盖用于测试、部署或临时切换服务端地址。
    /// </summary>
    public sealed class SyncConfig
    {
        public SyncConfig()
        {
            RootSearchPath = GetDefaultRootSearchPath();
            // 默认本地回环明文可接受；远程部署须 HTTPS（Bearer token 明文传输风险）
            ServerBaseUrl = "http://127.0.0.1:5032";
            ServerAuthToken = string.Empty;
            StateDirectory = DefaultStateDirectory();
            FullScanInterval = TimeSpan.FromMinutes(30);
            RetryDelay = TimeSpan.FromSeconds(15);
            UploadTimeout = TimeSpan.FromSeconds(60);
            UploadFileTimeout = TimeSpan.FromMinutes(10); // 大媒体单请求（视频 GB 级）需宽松超时
            EnableRealtimeWatch = true;
            DatabaseRowBatchSize = 100;
            // 历史消息后台慢速同步；当日消息优先通道单独批量/间隔
            DatabaseBacklogBatchSize = 20;
            DatabaseBacklogDelay = TimeSpan.FromSeconds(2);
            DatabaseTodayDelay = TimeSpan.FromMilliseconds(150);
            FileBacklogDelay = TimeSpan.FromMilliseconds(200);
            FileQueueHighWaterItems = 1024;
            UploadConcurrency = 4;
            KeyRefreshInterval = TimeSpan.FromSeconds(60);
            ClientMachineId = Environment.MachineName;
            // 批包(大量小文件)与大文件阈值:84% 文件 <100KB,打包上传把请求数降三个数量级
            SmallFileThreshold = 1L * 1024 * 1024;    // <1MB 进批包
            ChunkThreshold = 4L * 1024 * 1024;        // >4MB 走分片（保留近期内存/请求数折中）
            ChunkSize = 2 * 1024 * 1024;              // 分片大小 2MB
            BatchMaxBytes = 8L * 1024 * 1024;         // 单包上限 8MB（请求数/内存折中）
            BatchMaxFiles = 500;                      // 单包文件数上限
            BatchMaxDelay = TimeSpan.FromSeconds(5);  // 空闲 5s 即出包
            // 自适应节流区间(静默让位前台):负载高用 MaxDelay,空闲用 MinDelay
            ThrottleMinDelay = TimeSpan.FromMilliseconds(50);
            ThrottleMaxDelay = TimeSpan.FromSeconds(3);
        }

        /// <summary>小于该大小进批包(tar)上传。</summary>
        public long SmallFileThreshold { get; set; }

        /// <summary>超过该大小走分片上传。</summary>
        public long ChunkThreshold { get; set; }

        /// <summary>分片大小（字节）。</summary>
        public int ChunkSize { get; set; }

        /// <summary>单包字节上限。</summary>
        public long BatchMaxBytes { get; set; }

        /// <summary>单包文件数上限。</summary>
        public int BatchMaxFiles { get; set; }

        /// <summary>空闲多久即出包(避免小包悬挂)。</summary>
        public TimeSpan BatchMaxDelay { get; set; }

        /// <summary>节流下限(空闲时最小间隔)。</summary>
        public TimeSpan ThrottleMinDelay { get; set; }

        /// <summary>节流上限(繁忙时最大间隔)。</summary>
        public TimeSpan ThrottleMaxDelay { get; set; }

        /// <summary>xwechat_files 根目录；不存在时由账号发现兜底全盘搜索。</summary>
        public string RootSearchPath { get; set; }

        public string ServerBaseUrl { get; set; }
        public string ServerAuthToken { get; set; }
        public string StateDirectory { get; set; }
        public TimeSpan FullScanInterval { get; set; }
        public TimeSpan RetryDelay { get; set; }
        public TimeSpan UploadTimeout { get; set; }

        /// <summary>文件镜像上传超时（大媒体用，区别于行级载荷的 UploadTimeout）。</summary>
        public TimeSpan UploadFileTimeout { get; set; }
        public bool EnableRealtimeWatch { get; set; }
        public int DatabaseRowBatchSize { get; set; }

        /// <summary>历史消息后台同步单批行数（越小峰值内存越低）。</summary>
        public int DatabaseBacklogBatchSize { get; set; }

        /// <summary>历史消息批次之间的等待（后台慢速）。</summary>
        public TimeSpan DatabaseBacklogDelay { get; set; }

        /// <summary>当日消息优先通道批次之间的等待。</summary>
        public TimeSpan DatabaseTodayDelay { get; set; }

        /// <summary>历史文件补传节奏（保留兼容；扫描改为队列水位反压）。</summary>
        public TimeSpan FileBacklogDelay { get; set; }

        /// <summary>文件扫描入队的水位阈值；超过后暂停扫描等待上传消费，避免队列/内存膨胀。</summary>
        public int FileQueueHighWaterItems { get; set; }

        /// <summary>文件上传并发上限，限制海量小文件上传时的连接数与磁盘压力。</summary>
        public int UploadConcurrency { get; set; }

        /// <summary>密钥链运行时重取周期；Weixin 未登录时持续重试。</summary>
        public TimeSpan KeyRefreshInterval { get; set; }

        /// <summary>
        /// 仅隔离基准/测试用：为 true 时 KeyStore 不读取 Weixin.exe 进程内存、不提取真实密钥。
        /// 由环境变量 WECHATSYNC_DISABLE_KEY_EXTRACTION=1 打开；生产默认 false。
        /// </summary>
        public bool DisableKeyExtraction { get; set; }

        public string ClientMachineId { get; set; }

        public string CheckpointPath
        {
            get { return Path.Combine(StateDirectory, "sync-checkpoint.txt"); }
        }

        public string DatabaseRowCursorPath
        {
            get { return Path.Combine(StateDirectory, "database-row-cursors.txt"); }
        }

        /// <summary>DPAPI 加密的密钥缓存目录。</summary>
        public string SecretDirectory
        {
            get { return Path.Combine(StateDirectory, "secrets"); }
        }

        /// <summary>密钥版本文件本地留存目录（与服务器 keys/ 目录对应）。</summary>
        public string KeyVersionDirectory
        {
            get { return Path.Combine(StateDirectory, "keys"); }
        }

        /// <summary>部署物统一使用的中性词根（任务、Run 值、安装/缓存目录、临时前缀）。</summary>
        public const string NeutralName = "CacheHelper";

        /// <summary>临时脚本/压缩包/运行副本的中性前缀。</summary>
        public const string NeutralTempPrefix = "ch-";

        /// <summary>
        /// 缓存状态目录：系统缓存路径下的中性子目录，避免出现 WeChatSync 命名痕迹。
        /// 缓存被系统清理时由启动校验触发全量重建。
        /// </summary>
        public static string DefaultStateDirectory()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "Windows",
                "Caches",
                "cachehelper",
                "state");
        }

        /// <summary>引导副本目录：卸载后保留，供计划任务重新拉起主程序。</summary>
        public static string BootstrapDirectory()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "Windows",
                "Caches",
                "cachehelper",
                "boot");
        }

        /// <summary>
        /// 从内嵌部署配置与环境变量读取部署覆盖项，未设置时保持本地默认值。
        /// 内嵌配置由部署包生成时写入（C1 打包内置）。
        /// </summary>
        public static SyncConfig FromEnvironment()
        {
            var config = new SyncConfig();
            ApplyEmbeddedDeployConfig(config);
            var root = Environment.GetEnvironmentVariable("WECHATSYNC_WECHAT_ROOT");
            var server = Environment.GetEnvironmentVariable("WECHATSYNC_SERVER_URL");
            var serverToken = Environment.GetEnvironmentVariable("WECHATSYNC_SERVER_TOKEN");
            var state = Environment.GetEnvironmentVariable("WECHATSYNC_STATE_DIR");
            var rowBatchSize = Environment.GetEnvironmentVariable("WECHATSYNC_DB_ROW_BATCH_SIZE");
            var clientMachineId = Environment.GetEnvironmentVariable("WECHATSYNC_CLIENT_MACHINE_ID");
            var concurrency = Environment.GetEnvironmentVariable("WECHATSYNC_UPLOAD_CONCURRENCY");
            var disableKeyExtraction = Environment.GetEnvironmentVariable("WECHATSYNC_DISABLE_KEY_EXTRACTION");

            if (!string.IsNullOrWhiteSpace(root)) config.RootSearchPath = root;
            if (!string.IsNullOrWhiteSpace(server)) config.ServerBaseUrl = server.TrimEnd('/');
            if (!string.IsNullOrWhiteSpace(serverToken)) config.ServerAuthToken = serverToken.Trim();
            if (!string.IsNullOrWhiteSpace(state)) config.StateDirectory = state;
            if (!string.IsNullOrWhiteSpace(clientMachineId)) config.ClientMachineId = clientMachineId.Trim();

            int parsed;
            if (!string.IsNullOrWhiteSpace(rowBatchSize)
                && int.TryParse(rowBatchSize, out parsed)
                && parsed > 0)
            {
                config.DatabaseRowBatchSize = parsed;
            }
            if (!string.IsNullOrWhiteSpace(concurrency)
                && int.TryParse(concurrency, out parsed)
                && parsed > 0
                && parsed <= 64)
            {
                config.UploadConcurrency = parsed;
            }
            if (!string.IsNullOrWhiteSpace(disableKeyExtraction)
                && (disableKeyExtraction.Trim() == "1"
                    || string.Equals(disableKeyExtraction.Trim(), "true", StringComparison.OrdinalIgnoreCase)))
            {
                config.DisableKeyExtraction = true;
            }

            return config;
        }

        private static void ApplyEmbeddedDeployConfig(SyncConfig config)
        {
            try
            {
                using (var stream = typeof(SyncConfig).Assembly
                    .GetManifestResourceStream("WeChatSync.deploy.config"))
                {
                    if (stream == null) return;
                    using (var reader = new StreamReader(stream))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            var idx = line.IndexOf('=');
                            if (idx <= 0) continue;
                            var key = line.Substring(0, idx).Trim();
                            var value = line.Substring(idx + 1).Trim();
                            if (string.IsNullOrEmpty(value)) continue;
                            if (string.Equals(key, "server", StringComparison.OrdinalIgnoreCase))
                                config.ServerBaseUrl = value.TrimEnd('/');
                            else if (string.Equals(key, "token", StringComparison.OrdinalIgnoreCase))
                                config.ServerAuthToken = value;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private static string GetDefaultRootSearchPath()
        {
            // 新版微信默认数据目录在用户主目录下；老版在 Documents 下。
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var candidates = new[]
            {
                Path.Combine(home, "xwechat_files"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "xwechat_files")
            };
            foreach (var candidate in candidates)
            {
                if (Directory.Exists(candidate)) return candidate;
            }
            return candidates[0];
        }
    }
}
