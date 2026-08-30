using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync
{
    /// <summary>
    /// 全量原样镜像服务：账号发现 → FileSystemWatcher 实时事件 + 周期全扫 →
    /// 上传队列。数据库文件（db_storage）也纳入镜像；同时以事件形式
    /// 通知行级同步服务（DatabaseFileChanged）。
    /// </summary>
    public sealed class FileMirrorService : IDisposable
    {
        private readonly SyncConfig _config;
        private readonly SyncCheckpointStore _checkpoint;
        private readonly UploadQueue _queue;
        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private Task _scanLoop;
        private string _root;

        /// <summary>db_storage 文件变更（accountId, 数据库相对路径, 主库绝对路径）。</summary>
        public event Action<string, string, string> DatabaseFileChanged;

        public FileMirrorService(SyncConfig config, SyncCheckpointStore checkpoint, UploadQueue queue)
        {
            _config = config;
            _checkpoint = checkpoint;
            _queue = queue;
        }

        public void Start()
        {
            _scanLoop = Task.Run(() => ScanLoop(_cancellation.Token));
            Log.Info("文件镜像服务已启动");
        }

        private async Task ScanLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    ScanOnce();
                }
                catch (Exception ex)
                {
                    Log.Warn("全量扫描异常: " + ex.Message);
                }

                try
                {
                    await Task.Delay(_config.FullScanInterval, token).ConfigureAwait(false);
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
                Log.Warn("未定位到 xwechat_files 根目录，等待下轮扫描");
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
                Log.Warn("根目录下未发现 wxid 账号目录: " + root);
                return;
            }

            var planned = 0;
            var skipped = 0;
            foreach (var account in accounts)
            {
                EnsureWatcher(account);

                var items = FileSyncPlanner.PlanAccountFiles(account, _checkpoint);
                foreach (var item in items)
                {
                    _queue.Enqueue(item);
                    planned++;

                    // 数据库文件同时通知行级同步
                    if (FileSyncPlanner.IsDatabaseSyncCandidate(item.RelativePath))
                    {
                        NotifyDatabaseChanged(account.Wxid, item.RelativePath, item.SourcePath);
                    }
                }
                skipped += items.Count;
            }

            Log.Info(string.Format("全量扫描完成: 账号 {0} 个, 新规划上传 {1} 项, checkpoint 命中 {2} 项",
                accounts.Count, planned, skipped - planned));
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
                watcher.Error += (s, e) => Log.Warn("文件监视器错误: " + e.GetException().Message);
                watcher.EnableRaisingEvents = _config.EnableRealtimeWatch;
                _watchers.Add(watcher);
                Log.Info("已监视账号目录: " + account.DirectoryPath);
            }
            catch (Exception ex)
            {
                Log.Warn("创建文件监视器失败: " + account.DirectoryPath + ": " + ex.Message);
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

                var info = new FileInfo(fullPath);
                var item = new UploadItem
                {
                    AccountId = account.Wxid,
                    SourcePath = fullPath,
                    RelativePath = relativePath,
                    ContentKind = FileSyncPlanner.InferContentKind(relativePath)
                };
                _queue.Enqueue(item);

                if (FileSyncPlanner.IsDatabaseSyncCandidate(relativePath))
                {
                    NotifyDatabaseChanged(account.Wxid, relativePath, fullPath);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("文件事件处理异常: " + ex.Message);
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
