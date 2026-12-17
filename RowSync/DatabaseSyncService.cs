using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using WeChatSync.KeyChain;
using static WeChatSync.RowSync.WeChatLibrary;

namespace WeChatSync.RowSync
{
    /// <summary>时钟 seam：调度等待与重试延迟可替换，测试可注入 fake。</summary>
    internal interface ISyncClock
    {
        DateTime Now { get; }
        bool Wait(TimeSpan duration, CancellationToken token);
        Task DelayAsync(TimeSpan duration, CancellationToken token);
    }

    internal sealed class SystemSyncClock : ISyncClock
    {
        public DateTime Now => DateTime.Now;

        public bool Wait(TimeSpan duration, CancellationToken token)
        {
            if (token.IsCancellationRequested) return false;
            return !token.WaitHandle.WaitOne(duration);
        }

        public Task DelayAsync(TimeSpan duration, CancellationToken token)
        {
            return Task.Delay(duration, token);
        }
    }

    internal enum RowSyncMode
    {
        Backlog,
        Reconcile,
        Today,
        Realtime
    }

    internal static class RowSyncModeExtensions
    {
        public static bool IsFast(this RowSyncMode mode)
        {
            return mode != RowSyncMode.Backlog;
        }

        /// <summary>
        /// 合并同一数据库的多个触发模式：保留数据覆盖更完整的 durable 模式，其次保持 fast 优先级。
        /// Reconcile 覆盖全表重读；Realtime 覆盖增量读取（含当日）；Today 只覆盖当日新增。
        /// </summary>
        public static RowSyncMode Merge(RowSyncMode a, RowSyncMode b)
        {
            if (a == RowSyncMode.Reconcile || b == RowSyncMode.Reconcile) return RowSyncMode.Reconcile;
            if (a == RowSyncMode.Realtime || b == RowSyncMode.Realtime) return RowSyncMode.Realtime;
            if (a == RowSyncMode.Today || b == RowSyncMode.Today) return RowSyncMode.Today;
            return RowSyncMode.Backlog;
        }
    }

    /// <summary>行级同步 HTTP transport seam 的原始响应（状态码 + body）。</summary>
    public sealed class RowSyncRawResponse
    {
        public bool IsSuccessStatusCode { get; set; }
        public string Body { get; set; }
    }

    /// <summary>行级同步 module 的窄网络 adapter seam；生产为 HttpUploadClient，测试为 in-memory adapter。</summary>
    public interface IRowSyncTransport
    {
        Task<RowSyncRawResponse> SendDatabaseChangesAsync(string accountId, string payloadJson, CancellationToken cancellationToken);
    }

    internal sealed class RowSyncIndexError
    {
        public string Table { get; set; }
        public long RowId { get; set; }
        public string Message { get; set; }
    }

    internal sealed class RowSyncBatchOutcome
    {
        public bool Success { get; set; }
        public int Applied { get; set; }
        public int Watermarks { get; set; }
        public List<RowSyncIndexError> IndexErrors { get; } = new List<RowSyncIndexError>();
    }

    /// <summary>
    /// 数据库行级同步 module：对外 interface 只保留 Start / RequestRescan / OnDatabaseFileChanged /
    /// PendingCount / Dispose。内部拥有调度、队列与优先级、同库 in-flight 事件合并、增量读取、
    /// 批次上传（经窄 transport adapter seam）、2xx 后游标提交与响应结果解析。
    /// </summary>
    public sealed class DatabaseSyncService : IDisposable
    {
        private static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(30);
        private static readonly string[] SmallTableDatabases =
        {
            "db_storage/contact/contact.db",
            "db_storage/session/session.db",
        };

        private readonly SyncConfig _config;
        private readonly IRowSyncTransport _transport;
        private readonly Func<string, string> _keyProvider;
        private readonly Func<bool> _hasKeys;
        private readonly Action<string> _invalidateKey;
        private readonly SyncGate _gate;
        private readonly ISyncClock _clock;
        private readonly DatabaseRowCursorStore _cursorStore;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly SemaphoreSlim _workSignal = new SemaphoreSlim(0);
        private readonly object _syncRoot = new object();
        private readonly Dictionary<string, SlotState> _slots =
            new Dictionary<string, SlotState>(StringComparer.OrdinalIgnoreCase);
        private long _nextSequence;
        private Task _worker;
        private Thread _todayThread;
        private Thread _reconcileThread;
        private SqlcipherConnection _rowConnection;
        private string _rowConnectionAccount;

        public int PendingCount
        {
            get
            {
                lock (_syncRoot)
                {
                    var count = 0;
                    foreach (var slot in _slots.Values)
                    {
                        if (slot.QueuedItem != null || slot.DirtyItem != null) count++;
                    }
                    return count;
                }
            }
        }

        /// <summary>最近一次 2xx 批次的解析结果；只供 module 内部与测试使用，不改变外部提交契约。</summary>
        internal RowSyncBatchOutcome LastBatchOutcome { get; private set; }

        public DatabaseSyncService(
            SyncConfig config,
            IRowSyncTransport transport,
            KeyStore keyStore,
            SyncGate gate)
            : this(
                config,
                transport,
                wxid =>
                {
                    var key = keyStore.GetKey(wxid);
                    return key == null ? null : key.DbKey;
                },
                () => keyStore.Snapshot().Count > 0,
                wxid => keyStore.InvalidateKey(wxid),
                gate,
                new SystemSyncClock())
        {
        }

        internal DatabaseSyncService(
            SyncConfig config,
            IRowSyncTransport transport,
            Func<string, string> keyProvider,
            Func<bool> hasKeys,
            Action<string> invalidateKey,
            SyncGate gate,
            ISyncClock clock)
        {
            _config = config ?? throw new ArgumentNullException("config");
            _transport = transport ?? throw new ArgumentNullException("transport");
            _keyProvider = keyProvider ?? throw new ArgumentNullException("keyProvider");
            _hasKeys = hasKeys ?? (() => true);
            _invalidateKey = invalidateKey ?? (wxid => { });
            _gate = gate ?? new SyncGate();
            _clock = clock ?? new SystemSyncClock();
            _cursorStore = new DatabaseRowCursorStore(config.DatabaseRowCursorPath);
        }

        public void Start()
        {
            if (_worker != null) return;
            _worker = Task.Run(() => WorkerLoop());
            _todayThread = new Thread(TodayLoop) { IsBackground = true, Name = "TodayPrioritySync" };
            _todayThread.Start();
            _reconcileThread = new Thread(ReconcileLoop) { IsBackground = true, Name = "SmallTableReconcile" };
            _reconcileThread.Start();
        }

        /// <summary>密钥就绪/账号新增后立即重排当日、对账与（由镜像触发的）backlog。</summary>
        public void RequestRescan()
        {
            RequestSmallTableReconcile();
            RequestTodaySync();
        }

        public void OnDatabaseFileChanged(string accountId, string primaryRelativePath, string primarySourcePath)
        {
            if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(primaryRelativePath)) return;
            var item = BuildItem(accountId, primaryRelativePath, primarySourcePath);
            if (item == null) return;
            Admit(item, RowSyncMode.Realtime);
        }

        private sealed class SlotState
        {
            public DatabaseSyncItem QueuedItem;
            public RowSyncMode QueuedMode;
            public long Sequence;
            public bool InFlight;
            public DatabaseSyncItem DirtyItem;
            public RowSyncMode DirtyMode;
        }

        private sealed class ReadyWork
        {
            public string Key;
            public SlotState Slot;
            public DatabaseSyncItem Item;
            public RowSyncMode Mode;
        }

        private static string GetSlotKey(string accountId, string relativePath)
        {
            return (accountId ?? string.Empty) + "|" + (relativePath ?? string.Empty).Replace('\\', '/');
        }

        private void Admit(DatabaseSyncItem item, RowSyncMode mode)
        {
            // 无密钥账号（如未登录/未提取到 key）不入队，避免堵塞有密钥账号；
            // 密钥就绪后由 KeyRefreshed 回调触发重扫重新入队。
            if (item == null || string.IsNullOrWhiteSpace(_keyProvider(item.AccountId)))
            {
                return;
            }

            var key = GetSlotKey(item.AccountId, item.DatabaseRelativePath);
            var shouldSignal = false;
            lock (_syncRoot)
            {
                SlotState slot;
                if (!_slots.TryGetValue(key, out slot))
                {
                    slot = new SlotState();
                    _slots[key] = slot;
                }

                if (slot.InFlight)
                {
                    // 同库正在读取/上传：不丢弃事件，记录 dirty 供当前条目完成后按最高优先级重跑。
                    var previousMode = slot.DirtyItem != null ? slot.DirtyMode : mode;
                    slot.DirtyItem = item;
                    slot.DirtyMode = RowSyncModeExtensions.Merge(previousMode, mode);
                }
                else
                {
                    var mergedMode = slot.QueuedItem == null
                        ? mode
                        : RowSyncModeExtensions.Merge(slot.QueuedMode, mode);
                    slot.QueuedItem = item;
                    slot.QueuedMode = mergedMode;
                    slot.Sequence = ++_nextSequence;
                    shouldSignal = true;
                }
            }
            if (shouldSignal) _workSignal.Release();
        }

        private ReadyWork TakeReadyLocked()
        {
            ReadyWork best = null;
            foreach (var pair in _slots)
            {
                var slot = pair.Value;
                if (slot.InFlight || slot.QueuedItem == null) continue;
                var fast = slot.QueuedMode.IsFast();
                if (best == null)
                {
                    best = new ReadyWork { Key = pair.Key, Slot = slot, Item = slot.QueuedItem, Mode = slot.QueuedMode };
                    continue;
                }
                var bestFast = best.Mode.IsFast();
                if ((fast && !bestFast)
                    || (fast == bestFast && slot.Sequence < best.Slot.Sequence))
                {
                    best = new ReadyWork { Key = pair.Key, Slot = slot, Item = slot.QueuedItem, Mode = slot.QueuedMode };
                }
            }
            if (best == null) return null;
            best.Slot.InFlight = true;
            best.Slot.QueuedItem = null;
            return best;
        }

        private async Task WorkerLoop()
        {
            var token = _cancellation.Token;
            var reader = new SqlcipherRowReader(_keyProvider);
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await _workSignal.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                while (!token.IsCancellationRequested)
                {
                    ReadyWork work;
                    lock (_syncRoot)
                    {
                        work = TakeReadyLocked();
                    }
                    if (work == null) break;

                    var requeue = false;
                    try
                    {
                        _gate.Wait(token);
                        requeue = await ProcessItem(reader, work.Item, work.Mode, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        CompleteSlot(work, false);
                        break;
                    }
                    catch (Exception)
                    {
                        // 与既有 worker 一致：意外异常延迟后结束当前条目，有 dirty 事件则继续重跑。
                        await DelayRetry(token).ConfigureAwait(false);
                    }

                    if (requeue && !token.IsCancellationRequested)
                    {
                        await DelayRetry(token).ConfigureAwait(false);
                    }
                    CompleteSlot(work, requeue);
                }
            }
        }

        private void CompleteSlot(ReadyWork work, bool requeue)
        {
            var shouldSignal = false;
            lock (_syncRoot)
            {
                SlotState slot;
                if (!_slots.TryGetValue(work.Key, out slot)) return;
                slot.InFlight = false;

                if (slot.DirtyItem != null)
                {
                    slot.QueuedItem = slot.DirtyItem;
                    slot.QueuedMode = slot.DirtyMode;
                    slot.Sequence = ++_nextSequence;
                    slot.DirtyItem = null;
                }
                else if (requeue)
                {
                    slot.QueuedItem = work.Item;
                    slot.QueuedMode = work.Mode;
                    slot.Sequence = ++_nextSequence;
                }

                if (slot.QueuedItem != null)
                {
                    shouldSignal = true;
                }
                else
                {
                    _slots.Remove(work.Key);
                }
            }
            if (shouldSignal) _workSignal.Release();
        }

        private async Task<bool> ProcessItem(
            SqlcipherRowReader reader,
            DatabaseSyncItem item,
            RowSyncMode mode,
            CancellationToken token)
        {
            var fast = mode.IsFast();
            var batchSize = fast ? _config.DatabaseRowBatchSize : _config.DatabaseBacklogBatchSize;
            while (!token.IsCancellationRequested)
            {
                var connection = GetOrOpenRowConnection(item);
                if (connection == null)
                {
                    item.RowReadStatus = "failed";
                    item.RowReadError = "数据库连接不可用";
                    return true;
                }

                DatabaseRowReadResult result;
                try
                {
                    result = await reader.ReadRowsAsync(item, _cursorStore, batchSize, connection, mode, token)
                        .ConfigureAwait(false);
                }
                catch (SqlcipherException ex)
                {
                    DropRowConnection();
                    // 只有确认密钥错误（SQLITE_NOTADB=26）才让密钥失效；
                    // busy/locked/IO 等瞬时错误只丢弃连接、稍后重建重试。
                    if (WeChatLibrary.IsKeyFailure(ex.Code))
                    {
                        _invalidateKey(item.AccountId);
                    }
                    await DelayRetry(token).ConfigureAwait(false);
                    continue;
                }
                if (!result.Success)
                {
                    item.RowReadStatus = "failed";
                    item.RowReadError = result.Error;
                    if (result.Error != null && result.Error.Contains("密钥不可用"))
                    {
                        item.RowReadStatus = "not_configured";
                        return true;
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

                RowSyncRawResponse response;
                try
                {
                    var payloadJson = DatabaseSyncPayload.Build(item);
                    response = await _transport.SendDatabaseChangesAsync(item.AccountId, payloadJson, token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    ReleaseBatch(item);
                    throw;
                }
                catch (Exception)
                {
                    response = null;
                }

                if (response == null || !response.IsSuccessStatusCode)
                {
                    ReleaseBatch(item);
                    await DelayRetry(token).ConfigureAwait(false);
                    continue;
                }

                LastBatchOutcome = ParseBatchOutcome(response.Body);
                foreach (var watermark in result.Watermarks)
                {
                    _cursorStore.Advance(
                        watermark.AccountId,
                        watermark.DatabaseRelativePath,
                        watermark.TableName,
                        watermark.RowId);
                }

                ReleaseBatch(item);
                ProcessMemoryTrimmer.MaybeTrim();

                if (!result.HasMoreRows)
                {
                    return false;
                }
                await _clock.DelayAsync(fast ? _config.DatabaseTodayDelay : _config.DatabaseBacklogDelay, token)
                    .ConfigureAwait(false);
            }
            return false;
        }

        private static void ReleaseBatch(DatabaseSyncItem item)
        {
            item.Rows = null;
            item.Watermarks = null;
            item.SchemaSqls = null;
        }

        private static RowSyncBatchOutcome ParseBatchOutcome(string body)
        {
            var outcome = new RowSyncBatchOutcome { Success = true };
            if (string.IsNullOrWhiteSpace(body)) return outcome;
            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var root = serializer.DeserializeObject(body) as IDictionary<string, object>;
                if (root == null) return outcome;
                outcome.Applied = ReadInt(root, "applied");
                outcome.Watermarks = ReadInt(root, "watermarks");
                object errorsValue;
                if (root.TryGetValue("indexErrors", out errorsValue))
                {
                    var errors = errorsValue as IEnumerable;
                    if (errors != null && !(errorsValue is string))
                    {
                        foreach (var raw in errors)
                        {
                            var dict = raw as IDictionary<string, object>;
                            if (dict == null) continue;
                            outcome.IndexErrors.Add(new RowSyncIndexError
                            {
                                Table = ReadString(dict, "table"),
                                RowId = ReadLong(dict, "rowId"),
                                Message = ReadString(dict, "message"),
                            });
                        }
                    }
                }
            }
            catch
            {
                // 响应体损坏不改变 2xx 提交规则；保留已解析字段
            }
            return outcome;
        }

        private static int ReadInt(IDictionary<string, object> dict, string key)
        {
            object value;
            if (!dict.TryGetValue(key, out value) || value == null) return 0;
            try { return Convert.ToInt32(value, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        private static long ReadLong(IDictionary<string, object> dict, string key)
        {
            object value;
            if (!dict.TryGetValue(key, out value) || value == null) return 0;
            try { return Convert.ToInt64(value, CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        private static string ReadString(IDictionary<string, object> dict, string key)
        {
            object value;
            if (!dict.TryGetValue(key, out value) || value == null) return string.Empty;
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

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
                    _cursorStore.ResetDatabase(account.Wxid, relative);
                    Admit(item, RowSyncMode.Reconcile);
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
                    Admit(item, RowSyncMode.Today);
                }
            }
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

        private bool WaitForKeys()
        {
            while (!_cancellation.Token.IsCancellationRequested)
            {
                try
                {
                    if (_hasKeys()) return true;
                }
                catch
                {
                }
                if (!_clock.Wait(TimeSpan.FromSeconds(5), _cancellation.Token)) return false;
            }
            return false;
        }

        private void ReconcileLoop()
        {
            if (!WaitForKeys()) return;
            while (!_cancellation.Token.IsCancellationRequested)
            {
                try
                {
                    RequestSmallTableReconcile();
                }
                catch
                {
                }
                if (!_clock.Wait(ReconcileInterval, _cancellation.Token)) return;
            }
        }

        private void TodayLoop()
        {
            if (!WaitForKeys()) return;
            while (!_cancellation.Token.IsCancellationRequested)
            {
                try
                {
                    RequestTodaySync();
                }
                catch
                {
                }
                var now = _clock.Now;
                var next = now.Date.AddDays(1).AddMinutes(1) - now;
                if (next < TimeSpan.FromMinutes(1)) next = TimeSpan.FromMinutes(1);
                if (!_clock.Wait(next, _cancellation.Token)) return;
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
            catch (SqlcipherException ex)
            {
                _rowConnection = null;
                if (WeChatLibrary.IsKeyFailure(ex.Code))
                {
                    _invalidateKey(item.AccountId);
                }
                return null;
            }
            catch (Exception)
            {
                _rowConnection = null;
                return null;
            }
        }

        private async Task DelayRetry(CancellationToken token)
        {
            try
            {
                await _clock.DelayAsync(_config.RetryDelay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        public void Dispose()
        {
            _cancellation.Cancel();
            try
            {
                if (_worker != null) _worker.Wait(TimeSpan.FromSeconds(3));
            }
            catch
            {
            }
            try
            {
                if (_todayThread != null) _todayThread.Join(TimeSpan.FromSeconds(3));
                if (_reconcileThread != null) _reconcileThread.Join(TimeSpan.FromSeconds(3));
            }
            catch
            {
            }
            DropRowConnection();
            try { _workSignal.Dispose(); } catch { }
            _cancellation.Dispose();
        }
    }
}
