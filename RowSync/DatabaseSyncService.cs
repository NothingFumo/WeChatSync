using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using WeChatSync.KeyChain;
using static WeChatSync.RowSync.WeChatLibrary;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// 数据库行级同步服务：对外 interface 只保留 Start / OnDatabaseFileChanged / Dispose
    /// （另向内存修剪暴露 PendingCount）。
    /// - 调度（何时读）：[SyncScheduler]，时钟可注入；
    /// - 执行（怎么读）：[RowSyncWorker]，队列、连接复用与重试。
    /// 订阅镜像服务的 db_storage 文件变更事件，按主库路径去重入队 → 增量读取（batch 1000）→
    /// POST /api/sync/database-changes → 仅 2xx 后推进 rowid 游标。
    /// </summary>
    public sealed class DatabaseSyncService : IDisposable
    {
        private readonly SyncConfig _config;
        private readonly KeyStore _keyStore;
        private readonly DatabaseRowCursorStore _cursorStore;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly RowSyncWorker _worker;
        private readonly SyncScheduler _scheduler;

        public int PendingCount => _worker.PendingCount;

        public DatabaseSyncService(SyncConfig config, IDatabaseSyncClient client, KeyStore keyStore, DatabaseRowCursorStore cursorStore, SyncGate gate)
            : this(config, client, keyStore, cursorStore, gate, new SystemSyncClock())
        {
        }

        internal DatabaseSyncService(
            SyncConfig config,
            IDatabaseSyncClient client,
            KeyStore keyStore,
            DatabaseRowCursorStore cursorStore,
            SyncGate gate,
            ISyncClock clock)
        {
            _config = config;
            _keyStore = keyStore;
            _cursorStore = cursorStore;
            Func<string, string> keyProvider = wxid =>
            {
                var key = keyStore.GetKey(wxid);
                return key == null ? null : key.DbKey;
            };
            _worker = new RowSyncWorker(config, client, keyStore, cursorStore, gate, keyProvider, clock, _cancellation.Token);
            _scheduler = new SyncScheduler(
                clock,
                () => keyStore.Snapshot().Count > 0,
                RequestSmallTableReconcile,
                RequestTodaySync,
                _cancellation.Token);
        }

        public void Start()
        {
            _worker.Start();
            _scheduler.Start();
        }

        /// <summary>密钥就绪/账号新增后立即重排当日、对账与（由镜像触发的）backlog。</summary>
        public void RequestRescan()
        {
            RequestSmallTableReconcile();
            RequestTodaySync();
        }

        private static readonly string[] SmallTableDatabases =
        {
            "db_storage/contact/contact.db",
            "db_storage/session/session.db",
        };

        private void RequestSmallTableReconcile()
        {
            var root = AccountDiscovery.FindRoot(_config.RootSearchPath);
            if (root == null) return;
            foreach (var account in AccountDiscovery.DiscoverAccounts(root))
            {
                foreach (var relative in SmallTableDatabases)
                {
                    var path = Path.Combine(account.DirectoryPath, relative.Replace('/', '\\'));
                    if (!File.Exists(path)) continue;
                    var item = BuildItem(account.Wxid, relative, path);
                    if (item == null) continue;
                    item.Mode = "reconcile";
                    _cursorStore.ResetDatabase(account.Wxid, relative);
                    _worker.Enqueue(item, false);
                }
            }
        }

        private void RequestTodaySync()
        {
            var root = AccountDiscovery.FindRoot(_config.RootSearchPath);
            if (root == null) return;
            foreach (var account in AccountDiscovery.DiscoverAccounts(root))
            {
                var messageDir = Path.Combine(account.DirectoryPath, "db_storage", "message");
                if (!Directory.Exists(messageDir)) continue;
                foreach (var dbFile in Directory.GetFiles(messageDir, "*.db", SearchOption.TopDirectoryOnly))
                {
                    if (Path.GetFileName(dbFile).IndexOf("fts", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    var relative = "db_storage/message/" + Path.GetFileName(dbFile);
                    var item = BuildItem(account.Wxid, relative, dbFile);
                    if (item == null) continue;
                    item.Mode = "today";
                    _worker.Enqueue(item, true);
                }
            }
        }

        public void OnDatabaseFileChanged(string accountId, string primaryRelativePath, string primarySourcePath)
        {
            if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(primaryRelativePath)) return;
            var item = BuildItem(accountId, primaryRelativePath, primarySourcePath);
            if (item == null) return;
            _worker.Enqueue(item, false);
        }

        private DatabaseSyncItem BuildItem(string accountId, string primaryRelativePath, string primarySourcePath)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(primarySourcePath);
                if (!info.Exists) return null;
            }
            catch
            {
                return null;
            }
            return new DatabaseSyncItem
            {
                AccountId = accountId,
                AccountDirectoryPath = FindAccountDirectory(AccountDiscovery.FindRoot(_config.RootSearchPath), accountId),
                DatabaseRelativePath = primaryRelativePath,
                PrimaryDatabasePath = primarySourcePath,
                ChangeKind = "changed",
                LastWriteUtc = info.LastWriteTimeUtc,
                CreationTimeUtcTicks = info.CreationTimeUtc.Ticks,
                Length = info.Length,
                RowReadStatus = "pending",
                Rows = new List<DatabaseSyncedRow>(),
                Watermarks = new List<DatabaseRowWatermark>()
            };
        }

        public void Dispose()
        {
            _cancellation.Cancel();
            _worker.Dispose();
            _cancellation.Dispose();
        }
    }
}
