using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync
{
    /// <summary>
    /// 后台同步服务负责把账号发现、全量扫描、实时监听、上传队列和 checkpoint 串成一条流水线。
    /// </summary>
    public sealed class BackupSyncService : IDisposable
    {
        private readonly SyncConfig _config;
        private readonly IAccountDiscoveryService _accountDiscovery;
        private readonly ISyncCheckpointStore _checkpointStore;
        private readonly FileSyncPlanner _planner;
        private readonly UploadQueue _uploadQueue;
        private readonly DatabaseSyncQueue _databaseSyncQueue;
        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();
        private CancellationTokenSource _cts;
        private Task _scanTask;
        private Task _uploadTask;
        private Task _databaseSyncTask;

        public BackupSyncService(
            SyncConfig config,
            IAccountDiscoveryService accountDiscovery,
            ISyncCheckpointStore checkpointStore,
            FileSyncPlanner planner,
            UploadQueue uploadQueue,
            DatabaseSyncQueue databaseSyncQueue,
        {
            if (config == null) throw new ArgumentNullException("config");
            if (accountDiscovery == null) throw new ArgumentNullException("accountDiscovery");
            if (checkpointStore == null) throw new ArgumentNullException("checkpointStore");
            if (planner == null) throw new ArgumentNullException("planner");
            if (uploadQueue == null) throw new ArgumentNullException("uploadQueue");
            if (databaseSyncQueue == null) throw new ArgumentNullException("databaseSyncQueue");

            _config = config;
            _accountDiscovery = accountDiscovery;
            _checkpointStore = checkpointStore;
            _planner = planner;
            _uploadQueue = uploadQueue;
            _databaseSyncQueue = databaseSyncQueue;
        }

        public void Start()
        {
            if (_cts != null) return;

            // Start 后保持两个长期任务：上传队列持续消费，扫描任务按间隔补漏。
            Directory.CreateDirectory(_config.StateDirectory);
            _cts = new CancellationTokenSource();
            _uploadTask = _uploadQueue.StartAsync(MarkUploaded, _cts.Token);
            _databaseSyncTask = _databaseSyncQueue.StartAsync(MarkDatabaseSynced, _cts.Token);
            _scanTask = Task.Run(() => RunPeriodicScanAsync(_cts.Token), _cts.Token);
        }

        public void Stop()
        {
            if (_cts == null) return;
            _cts.Cancel();

            // watcher 持有系统资源，停止服务时必须显式关闭事件和句柄。
            foreach (var watcher in _watchers)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            _watchers.Clear();
            _cts.Dispose();
            _cts = null;
        }

        public int ScanOnce()
        {
            var count = 0;
            var accounts = _accountDiscovery.DiscoverAccounts(_config.RootSearchPath);

            // 每轮全量扫描后重建 watcher，让新登录账号或新目录能被实时监听覆盖。
            ResetWatchers(accounts);

            foreach (var account in accounts)
            {
                var items = _planner.PlanAccountFiles(account, _checkpointStore);
                foreach (var item in items)
                {
                    if (_uploadQueue.Enqueue(item)) count++;
                }

                foreach (var dbItem in PlanDatabaseSyncItems(account))
                {
                    if (_databaseSyncQueue.Enqueue(dbItem)) count++;
                }
            }

            return count;
        }

        private async Task RunPeriodicScanAsync(CancellationToken cancellationToken)
        {
            // FileSystemWatcher 可能漏事件或遇到程序离线期，周期性全量扫描负责最终一致性。
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    ScanOnce();
                }
                catch (Exception ex)
                {
                }

                await Task.Delay(_config.FullScanInterval, cancellationToken).ConfigureAwait(false);
            }
        }

        private void ResetWatchers(IList<WeChatAccount> accounts)
        {
            if (!_config.EnableRealtimeWatch) return;

            // 简化 watcher 生命周期：账号集合变化时整体重建，避免残留监听旧目录。
            foreach (var watcher in _watchers)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            _watchers.Clear();

            foreach (var account in accounts)
            {
                if (!Directory.Exists(account.DirectoryPath)) continue;
                var watcher = new FileSystemWatcher(account.DirectoryPath)
                {
                    IncludeSubdirectories = true,

                    // 只关心会影响上传版本判断的变化，降低无关属性事件数量。
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };
                watcher.Created += (sender, args) => QueueChangedFile(account, args.FullPath);
                watcher.Changed += (sender, args) => QueueChangedFile(account, args.FullPath);
                watcher.Renamed += (sender, args) => QueueChangedFile(account, args.FullPath);
                _watchers.Add(watcher);
            }
        }

        private void QueueChangedFile(WeChatAccount account, string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                var item = _planner.CreateUploadItem(account, path);
                if (item == null)
                {
                    QueueDatabaseChangedFile(account, path, "changed");
                    return;
                }

                // 实时事件也走 checkpoint，避免刚刚上传成功的文件被重复上传。
                if (_checkpointStore.IsUpToDate(FileSyncPlanner.GetCheckpointKey(item), new FileInfo(item.SourcePath))) return;
                _uploadQueue.Enqueue(item);
            }
            catch (Exception ex)
            {
            }
        }

        private void MarkUploaded(UploadItem item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.SourcePath)) return;

            // 只有上传客户端确认成功后才推进 checkpoint；失败重试不会污染状态。
            // 数据库使用快照上传时，checkpoint 记录的是“本次快照对应的源文件水位”，
            // 如果微信在上传过程中继续写入，下一轮扫描仍能发现新的文件版本。
            if (item.UploadedLastWriteUtc != default(DateTime))
            {
                _checkpointStore.MarkUploaded(
                    FileSyncPlanner.GetCheckpointKey(item),
                    new FileSyncState
                    {
                        Length = item.UploadedLength,
                        LastWriteUtc = item.UploadedLastWriteUtc
                    });
                return;
            }

            if (File.Exists(item.SourcePath))
            {
                _checkpointStore.MarkUploaded(FileSyncPlanner.GetCheckpointKey(item), new FileInfo(item.SourcePath));
            }
        }

        private IList<DatabaseSyncItem> PlanDatabaseSyncItems(WeChatAccount account)
        {
            var result = new List<DatabaseSyncItem>();
            if (account == null || string.IsNullOrWhiteSpace(account.DirectoryPath) || !Directory.Exists(account.DirectoryPath))
            {
                return result;
            }

            var dbStoragePath = Path.Combine(account.DirectoryPath, "db_storage");
            if (!Directory.Exists(dbStoragePath)) return result;

            // 全量扫描时也把数据库主文件和 WAL/JOURNAL 纳入队列，弥补程序离线期间漏掉的写入。
            foreach (var path in Directory.GetFiles(dbStoragePath, "*", SearchOption.AllDirectories))
            {
                var item = DatabaseSyncItem.Create(account, path, "scan");
                if (item == null) continue;
                if (_checkpointStore.IsUpToDate(DatabaseSyncQueue.GetCheckpointKey(item), new FileInfo(item.SourcePath))) continue;
                result.Add(item);
            }

            return result;
        }

        private void QueueDatabaseChangedFile(WeChatAccount account, string path, string changeKind)
        {
            try
            {
                var item = DatabaseSyncItem.Create(account, path, changeKind);
                if (item == null) return;

                if (_checkpointStore.IsUpToDate(DatabaseSyncQueue.GetCheckpointKey(item), new FileInfo(item.SourcePath))) return;
                _databaseSyncQueue.Enqueue(item);
            }
            catch (Exception ex)
            {
            }
        }

        private void MarkDatabaseSynced(DatabaseSyncItem item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.SourcePath) || !File.Exists(item.SourcePath)) return;
            // 数据库 checkpoint 记录触发文件状态；row 级游标由 DatabaseRowCursorStore 单独维护。
            _checkpointStore.MarkUploaded(DatabaseSyncQueue.GetCheckpointKey(item), new FileInfo(item.SourcePath));
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
