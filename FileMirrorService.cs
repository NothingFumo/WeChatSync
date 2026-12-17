using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync
{
    /// <summary>
    /// 全量原样镜像服务：账号发现 → FileSystemWatcher 实时事件 + 周期全扫 →
    /// 上传通道分流（小文件批包 / 中等单体 / 大文件分片）。
    /// 数据库文件（db_storage）不进镜像（行级单通道，见 ADR-0002），
    /// 仅以事件形式通知行级同步服务（DatabaseFileChanged）。
    /// </summary>
    public sealed class FileMirrorService : IDisposable
    {
        /// <summary>按大小分流:小文件批包、中等单体、大文件分片(单体通道内部再分流)。</summary>
        private void EnqueueBySize(UploadItem item)
        {
            try
            {
                var info = new FileInfo(item.SourcePath);
                if (!info.Exists) return;
                var cls = FileSyncPlanner.ClassifyUpload(info.Length, _config.SmallFileThreshold, 10L * 1024 * 1024);
                if (cls == FileSyncPlanner.UploadClass.Batch && _batchQueue != null)
                {
                    _batchQueue.Enqueue(item);
                }
                else
                {
                    _queue.Enqueue(item); // 单体通道内部对 >ChunkThreshold 再走分片
                }
            }
            catch
            {
                // 忽略:单文件分流失败不中断扫描
            }
        }

        private readonly SyncConfig _config;
        private readonly SyncCheckpointStore _checkpoint;
        private readonly UploadQueue _queue;
        private readonly BatchUploadQueue _batchQueue;
        private readonly AdaptiveThrottle _throttle;
        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly ManualResetEventSlim _fullScanRequested = new ManualResetEventSlim(false);
        private Task _scanLoop;
        private string _root;

        /// <summary>db_storage 文件变更（accountId, 数据库相对路径, 主库绝对路径）。</summary>
        public event Action<string, string, string> DatabaseFileChanged;

        public FileMirrorService(SyncConfig config, SyncCheckpointStore checkpoint, UploadQueue queue,
            BatchUploadQueue batchQueue = null, AdaptiveThrottle throttle = null)
        {
            _config = config;
            _checkpoint = checkpoint;
            _queue = queue;
            _batchQueue = batchQueue;
            _throttle = throttle;
        }

        public void Start()
        {
            _scanLoop = Task.Run(() => ScanLoop(_cancellation.Token));

        }

        /// <summary>请求立即全量扫描（watcher 错误/溢出兜底）。</summary>
        private void RequestFullScan()
        {
            _fullScanRequested.Set();
        }

        /// <summary>请求尽快重扫（密钥就绪后补入此前跳过的数据库 backlog）。</summary>
        public void RequestRescan()
        {
            _fullScanRequested.Set();
        }

        private async Task ScanLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    ScanOnce();
                }
                catch (Exception)
                {

                }

                // 自适应节流:微信活跃/系统繁忙时让位(带抖动,避免固定节奏)
                if (_throttle != null)
                {
                    try
                    {
                        _throttle.Pace(token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                try
                {
                    _fullScanRequested.Wait(_config.FullScanInterval, token);
                    _fullScanRequested.Reset();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private void ScanOnce()
        {
            var root = AccountDiscovery.FindRoot(_config.RootSearchPath);
            if (root == null)
            {

                return;
            }
            if (!string.Equals(root, _root, StringComparison.OrdinalIgnoreCase))
            {
                _root = root;
                ResetWatchers();
            }

            var accounts = AccountDiscovery.DiscoverAccounts(root);
            if (accounts.Count == 0)
            {

                return;
            }

            var planned = 0;
            foreach (var account in accounts)
            {
                EnsureWatcher(account);

                // 先通知数据库文件入队行级同步，避免海量文件计划/节流阻塞 backlog 行读取
                foreach (var dbFile in EnumerateDatabaseFiles(account.DirectoryPath))
                {
                    NotifyDatabaseChanged(account.Wxid, dbFile.Key, dbFile.Value);
                    planned++;
                }

                var items = FileSyncPlanner.PlanAccountFiles(account, _checkpoint);
                var highWater = Math.Max(256, _config.FileQueueHighWaterItems);
                foreach (var item in items)
                {
                    // 队列水位反压：上传消费跟不上时暂停扫描，避免 14 万项堆积与内存峰值
                    var queued = (_queue == null ? 0 : _queue.PendingCount)
                               + (_batchQueue == null ? 0 : _batchQueue.PendingCount);
                    while (queued >= highWater)
                    {
                        Thread.Sleep(20);
                        queued = (_queue == null ? 0 : _queue.PendingCount)
                               + (_batchQueue == null ? 0 : _batchQueue.PendingCount);
                    }
                    EnqueueBySize(item);
                    planned++;
                }

                // 数据库通知已提前到文件计划之前
            }

        }

        private static IEnumerable<KeyValuePair<string, string>> EnumerateDatabaseFiles(string accountDirectory)
        {
            var dbStorage = Path.Combine(accountDirectory, "db_storage");
            if (!Directory.Exists(dbStorage)) yield break;
            var prefix = accountDirectory.TrimEnd('\\', '/') + "\\";
            foreach (var file in Directory.GetFiles(dbStorage, "*.db", SearchOption.AllDirectories))
            {
                var full = Path.GetFullPath(file);
                yield return new KeyValuePair<string, string>(
                    full.Substring(prefix.Length).Replace('\\', '/'),
                    full);
            }
        }

        private void NotifyDatabaseChanged(string accountId, string relativePath, string sourcePath)
        {
            var handler = DatabaseFileChanged;
            if (handler == null)
            {
                return;
            }
            var primaryRelative = FileSyncPlanner.GetPrimaryDatabaseRelativePath(relativePath);
            var primarySource = ResolvePrimaryPath(sourcePath, primaryRelative);
            handler(accountId, primaryRelative, primarySource);
        }

        private static string ResolvePrimaryPath(string sourcePath, string primaryRelativePath)
        {
            var directory = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(directory))
            {
                return sourcePath;
            }
            return Path.Combine(directory, Path.GetFileName(primaryRelativePath));
        }

        private void EnsureWatcher(WeChatAccount account)
        {
            foreach (var watcher in _watchers)
            {
                if (string.Equals(watcher.Path, account.DirectoryPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            CreateWatcher(account);
        }

        private void ResetWatchers()
        {
            foreach (var watcher in _watchers)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch
                {
                }
            }
            _watchers.Clear();
        }

        private void CreateWatcher(WeChatAccount account)
        {
            try
            {
                var watcher = new FileSystemWatcher(account.DirectoryPath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                watcher.Created += (s, e) => OnFileEvent(account, e.FullPath);
                watcher.Changed += (s, e) => OnFileEvent(account, e.FullPath);
                watcher.Renamed += (s, e) => OnFileEvent(account, e.FullPath);
                // 缓冲溢出/目录失效：watcher 不再可靠 → 触发全量重扫兜底
                watcher.Error += (s, e) => RequestFullScan();
                watcher.EnableRaisingEvents = _config.EnableRealtimeWatch;
                _watchers.Add(watcher);

            }
            catch (Exception)
            {

            }
        }

        private void OnFileEvent(WeChatAccount account, string fullPath)
        {
            try
            {
                if (string.IsNullOrEmpty(fullPath) || Directory.Exists(fullPath))
                {
                    return;
                }
                if (!File.Exists(fullPath))
                {
                    return;
                }

                var relativePath = GetRelativeToRoot(fullPath);
                if (string.IsNullOrEmpty(relativePath))
                {
                    return;
                }
                if (FileSyncPlanner.IsMirrorExcluded(relativePath))
                {
                    // db_storage/cache：不进镜像；db_storage 事件触发行级同步
                    if (FileSyncPlanner.IsDatabaseSyncCandidate(relativePath))
                    {
                        NotifyDatabaseChanged(account.Wxid, relativePath, fullPath);
                    }
                    return;
                }

                var info = new FileInfo(fullPath);
                var item = new UploadItem
                {
                    AccountId = account.Wxid,
                    SourcePath = fullPath,
                    RelativePath = relativePath,
                    ContentKind = FileSyncPlanner.InferContentKind(relativePath),
                    LastWriteUtc = info.LastWriteTimeUtc,
                };
                EnqueueBySize(item);
            }
            catch (Exception)
            {

            }
        }

        private string GetRelativeToRoot(string fullPath)
        {
            if (string.IsNullOrEmpty(_root))
            {
                return null;
            }
            foreach (var account in AccountDiscovery.DiscoverAccounts(_root))
            {
                var prefix = account.DirectoryPath.TrimEnd('\\', '/') + "\\";
                if (fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return fullPath.Substring(prefix.Length).Replace('\\', '/');
                }
            }
            return null;
        }

        public void Dispose()
        {
            _cancellation.Cancel();
            try
            {
                if (_scanLoop != null)
                {
                    _scanLoop.Wait(TimeSpan.FromSeconds(3));
                }
            }
            catch
            {
            }
            ResetWatchers();
            _cancellation.Dispose();
        }
    }
}
