using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WeChatSync.KeyChain;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// 数据库行级同步服务：订阅镜像服务的 db_storage 文件变更事件，
    /// 按主库路径去重入队 → 增量读取（batch 1000）→
    /// POST /api/sync/database-changes → 仅 2xx 后推进 rowid 游标。
    /// hasMoreRows 时立即续读直到追上；失败按重试间隔无限重试。
    /// 密钥门控：账号无密钥时跳过（rowReadStatus=not_configured）。
    /// </summary>
    public sealed class DatabaseSyncService : IDisposable
    {
        private readonly SyncConfig _config;
        private readonly IDatabaseSyncClient _client;
        private readonly KeyStore _keyStore;
        private readonly DatabaseRowCursorStore _cursorStore;
        private readonly BlockingCollection<DatabaseSyncItem> _pending = new BlockingCollection<DatabaseSyncItem>();
        private readonly object _syncRoot = new object();
        private readonly HashSet<string> _known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly SyncGate _gate;

        private readonly BlockingCollection<DatabaseSyncItem> _todayPending =
            new BlockingCollection<DatabaseSyncItem>();

        public int PendingCount { get { return _pending.Count + _todayPending.Count; } }
        private Task _worker;
        private readonly Func<string, string> _keyProvider;
        private SqlcipherConnection _rowConnection;
        private string _rowConnectionAccount;

        public DatabaseSyncService(SyncConfig config, IDatabaseSyncClient client, KeyStore keyStore, DatabaseRowCursorStore cursorStore, SyncGate gate)
        {
            _config = config;
            _client = client;
            _keyStore = keyStore;
            _cursorStore = cursorStore;
            _gate = gate;
            _keyProvider = wxid =>
            {
                var key = keyStore.GetKey(wxid);
                return key == null ? null : key.DbKey;
            };
        }

        public void Start()
        {
            _worker = Task.Run(() => WorkerLoop());
            var todayThread = new Thread(TodayLoop) { IsBackground = true, Name = "TodayPrioritySync" };
            todayThread.Start();
            var reconcileThread = new Thread(ReconcileLoop) { IsBackground = true, Name = "SmallTableReconcile" };
            reconcileThread.Start();
        }

        /// <summary>
        /// 小表周期性重读：contact.db / session.db 的更新是**原地 UPDATE**（改备注、
        /// delete_flag、未读数、最后消息），rowid 水位只读新增行，读不到这些变化。
        /// 这两张表体量小（实测 contact 2.9k 行、session 300 行），定期重置游标全量重读
        /// 比在微信库里装全量变更日志便宜得多，且不触碰微信的写入路径。
        /// </summary>
        private static readonly string[] SmallTableDatabases =
        {
            "db_storage/contact/contact.db",
            "db_storage/session/session.db",
        };

        private static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(30);

        private void ReconcileLoop()
        {
            while (!_cancellation.IsCancellationRequested)
            {
                try
                {
                    if (_keyStore.Snapshot().Count > 0) break;
                }
                catch
                {
                }
                Thread.Sleep(TimeSpan.FromSeconds(5));
            }

            while (!_cancellation.IsCancellationRequested)
            {
                try
                {
                    RequestSmallTableReconcile();
                }
                catch
                {
                }
                if (_cancellation.Token.WaitHandle.WaitOne(ReconcileInterval))
                {
                    return;
                }
            }
        }

        /// <summary>把 contact/session 两张小表排入重读（重置游标 → 全量再读一遍）。</summary>
        public void RequestSmallTableReconcile()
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
                    // 先重置游标再入队：即使入队去重命中，下一轮也会读到全量
                    _cursorStore.ResetDatabase(account.Wxid, relative);
                    var key = ItemKey(item);
                    lock (_syncRoot)
                    {
                        if (_known.Add(key))
                        {
                            _pending.Add(item);
                        }
                    }
                }
            }
        }

        /// <summary>当日消息优先通道：启动后立即跑一轮，之后每天 0 点后重跑。</summary>
        private void TodayLoop()
        {
            while (!_cancellation.IsCancellationRequested)
            {
                try
                {
                    if (_keyStore.Snapshot().Count > 0)
                    {
                        break;
                    }
                }
                catch
                {
                }
                Thread.Sleep(TimeSpan.FromSeconds(5));
            }

            while (!_cancellation.IsCancellationRequested)
            {
                try
                {
                    RequestTodaySync();
                }
                catch
                {
                }
                var next = DateTime.Today.AddDays(1).AddMinutes(1) - DateTime.Now;
                if (next < TimeSpan.FromMinutes(1))
                {
                    next = TimeSpan.FromMinutes(1);
                }
                if (_cancellation.Token.WaitHandle.WaitOne(next))
                {
                    return;
                }
            }
        }

        /// <summary>把各账号消息库排入“当日优先”通道（不推进历史游标）。</summary>
        public void RequestTodaySync()
        {
            var root = AccountDiscovery.FindRoot(_config.RootSearchPath);
            if (root == null)
            {
                return;
            }
            foreach (var account in AccountDiscovery.DiscoverAccounts(root))
            {
                var messageDir = Path.Combine(account.DirectoryPath, "db_storage", "message");
                if (!Directory.Exists(messageDir))
                {
                    continue;
                }
                foreach (var dbFile in Directory.GetFiles(messageDir, "*.db", SearchOption.TopDirectoryOnly))
                {
                    if (Path.GetFileName(dbFile).IndexOf("fts", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        continue;
                    }
                    var relative = "db_storage/message/" + Path.GetFileName(dbFile);
                    var item = BuildItem(account.Wxid, relative, dbFile);
                    if (item == null)
                    {
                        continue;
                    }
                    item.Mode = "today";
                    var key = ItemKey(item);
                    lock (_syncRoot)
                    {
                        if (_known.Add(key))
                        {
                            _todayPending.Add(item);
                        }
                    }
                }
            }
        }

        private static string ItemKey(DatabaseSyncItem item)
        {
            var prefix = string.Equals(item.Mode, "today", StringComparison.OrdinalIgnoreCase) ? "today|" : "";
            return prefix + item.AccountId + "|" + item.DatabaseRelativePath;
        }

        /// <summary>镜像服务 db 文件变更回调（accountId, 主库相对路径, 主库绝对路径）。</summary>
        public void OnDatabaseFileChanged(string accountId, string primaryRelativePath, string primarySourcePath)
        {
            if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(primaryRelativePath))
            {
                return;
            }

            var item = BuildItem(accountId, primaryRelativePath, primarySourcePath);
            if (item == null)
            {
                return;
            }

            var key = accountId + "|" + primaryRelativePath;
            lock (_syncRoot)
            {
                if (_known.Add(key))
                {
                    _pending.Add(item);
                }
            }
        }

        private DatabaseSyncItem BuildItem(string accountId, string primaryRelativePath, string primarySourcePath)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(primarySourcePath);
                if (!info.Exists)
                {
                    return null;
                }
            }
            catch
            {
                return null;
            }

            return new DatabaseSyncItem
            {
                AccountId = accountId,
                AccountDirectoryPath = FindAccountDirectory(accountId),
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

        private string FindAccountDirectory(string accountId)
        {
            // 账号目录由镜像服务持有；此处通过发现兜底定位（同一根目录）
            var root = AccountDiscovery.FindRoot(_config.RootSearchPath);
            if (root == null) return null;
            foreach (var account in AccountDiscovery.DiscoverAccounts(root))
            {
                if (string.Equals(account.Wxid, accountId, StringComparison.OrdinalIgnoreCase))
                {
                    return account.DirectoryPath;
                }
            }
            return null;
        }

        private async Task WorkerLoop()
        {
            var token = _cancellation.Token;
            var reader = new SqlcipherRowReader(_keyProvider);
            var queues = new[] { _todayPending, _pending };

            while (!token.IsCancellationRequested)
            {
                DatabaseSyncItem item;
                try
                {
                    // 数组顺序即优先级：当日消息通道先于历史 backlog
                    var queueIndex = BlockingCollection<DatabaseSyncItem>.TryTakeFromAny(
                        queues, out item, Timeout.Infinite, token);
                    if (queueIndex < 0)
                    {
                        continue;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                _gate.Wait(token);
                try
                {
                    await ProcessItem(reader, item, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    await DelayRetry(token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_syncRoot)
                    {
                        _known.Remove(ItemKey(item));
                    }
                }
            }
        }

        private async Task ProcessItem(SqlcipherRowReader reader, DatabaseSyncItem item, CancellationToken token)
        {
            var today = string.Equals(item.Mode, "today", StringComparison.OrdinalIgnoreCase);
            // 小表重读是一次性的全量补齐，走快通道（大 batch、短间隔）尽快追上
            var fast = today || string.Equals(item.Mode, "reconcile", StringComparison.OrdinalIgnoreCase);
            var batchSize = fast ? _config.DatabaseRowBatchSize : _config.DatabaseBacklogBatchSize;
            while (!token.IsCancellationRequested)
            {
                // 长连接复用：连接失效（微信重启/文件锁）时重建，避免每批 KDF 重派生
                var connection = GetOrOpenRowConnection(item);
                if (connection == null)
                {
                    // 连接不可用（微信未启动/目录缺失）：让位等下一个 db 事件，避免单 worker 15s 自旋阻塞全部账号
                    item.RowReadStatus = "failed";
                    item.RowReadError = "数据库连接不可用";
                    return;
                }

                DatabaseRowReadResult result;
                try
                {
                    result = await reader.ReadRowsAsync(item, _cursorStore, batchSize, connection, token).ConfigureAwait(false);
                }
                catch (SqlcipherException)
                {
                    // 运行中连接失效（微信重启重建库文件等）→ 丢弃重建，避免坏连接被无限复用
                    DropRowConnection();
                    await DelayRetry(token).ConfigureAwait(false);
                    continue;
                }
                if (!result.Success)
                {
                    // 密钥缺失等门控场景：标记 not_configured 并让位，避免空转刷错误日志
                    item.RowReadStatus = "failed";
                    item.RowReadError = result.Error;
                    if (result.Error != null && result.Error.Contains("密钥不可用"))
                    {
                        item.RowReadStatus = "not_configured";

                        return;
                    }

                    await DelayRetry(token).ConfigureAwait(false);
                    continue;
                }

                item.Rows = result.Rows;
                item.Watermarks = result.Watermarks;
                item.SchemaSqls = result.SchemaSqls;
                item.HasMoreRows = result.HasMoreRows;
                item.RowReadStatus = "ok";
                item.RowReadError = string.Empty;

                var uploaded = await _client.UploadDatabaseChangesAsync(item, token).ConfigureAwait(false);
                if (!uploaded)
                {

                    await DelayRetry(token).ConfigureAwait(false);
                    continue;
                }

                // 仅服务端确认后推进游标，避免上传失败造成数据缺口
                foreach (var watermark in result.Watermarks)
                {
                    _cursorStore.Advance(watermark.AccountId, watermark.DatabaseRelativePath, watermark.TableName, watermark.RowId);
                }

                if (!result.HasMoreRows)
                {
                    return;
                }
                // 当日优先尽快追上；历史消息后台慢速推进
                await Task.Delay(fast ? _config.DatabaseTodayDelay : _config.DatabaseBacklogDelay, token)
                    .ConfigureAwait(false);
            }
        }

        private void DropRowConnection()
        {
            if (_rowConnection != null)
            {
                _rowConnection.Dispose();
                _rowConnection = null;
                _rowConnectionAccount = null;
            }
        }

        private SqlcipherConnection GetOrOpenRowConnection(DatabaseSyncItem item)
        {
            if (_rowConnection != null
                && string.Equals(_rowConnectionAccount, item.AccountId, StringComparison.OrdinalIgnoreCase))
            {
                return _rowConnection;
            }
            try
            {
                DropRowConnection();
                var sessionDbPath = FindSessionDb(Path.Combine(item.AccountDirectoryPath, "db_storage"));
                if (string.IsNullOrWhiteSpace(sessionDbPath))
                {
                    return null;
                }
                var key = _keyProvider(item.AccountId);
                if (string.IsNullOrWhiteSpace(key))
                {
                    return null;
                }
                _rowConnection = SqlcipherConnection.Open(sessionDbPath, key);
                _rowConnectionAccount = item.AccountId;
                return _rowConnection;
            }
            catch (SqlcipherException)
            {
                // 打开/解密失败（密钥失效）→ 标记失效触发重新提取
                _rowConnection = null;
                _keyStore.InvalidateKey(item.AccountId);
                return null;
            }
            catch (Exception)
            {
                // 账号目录/session.db 缺失等非密钥问题：不触发失效（避免 InvalidateKey 抖动）
                _rowConnection = null;
                return null;
            }
        }

        private static string FindSessionDb(string dbStoragePath)
        {
            if (string.IsNullOrWhiteSpace(dbStoragePath) || !Directory.Exists(dbStoragePath)) return null;
            return FindSessionDb(dbStoragePath, 0);
        }

        private static string FindSessionDb(string directory, int depth)
        {
            if (depth > 5) return null;
            try
            {
                foreach (var file in Directory.GetFiles(directory, "session.db", SearchOption.TopDirectoryOnly))
                {
                    return file;
                }
                foreach (var childDirectory in Directory.GetDirectories(directory))
                {
                    var found = FindSessionDb(childDirectory, depth + 1);
                    if (!string.IsNullOrWhiteSpace(found)) return found;
                }
            }
            catch
            {
            }
            return null;
        }

        private async Task DelayRetry(CancellationToken token)
        {
            try
            {
                await Task.Delay(_config.RetryDelay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        public void Dispose()
        {
            _cancellation.Cancel();
            if (_rowConnection != null)
            {
                _rowConnection.Dispose();
                _rowConnection = null;
            }
            try
            {
                if (_worker != null)
                {
                    _worker.Wait(TimeSpan.FromSeconds(3));
                }
            }
            catch
            {
            }
            _pending.Dispose();
            _todayPending.Dispose();
            _cancellation.Dispose();
        }
    }
}
