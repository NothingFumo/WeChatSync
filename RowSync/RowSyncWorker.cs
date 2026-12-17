using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WeChatSync.KeyChain;
using static WeChatSync.RowSync.WeChatLibrary;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// 行级同步的队列与 worker：按主库路径去重入队 → 增量读取（batch 1000）→
    /// 上传 → 仅 2xx 后推进游标；hasMoreRows 时续读到追上，失败按注入时钟重试。
    /// </summary>
    internal sealed class RowSyncWorker : IDisposable
    {
        private readonly SyncConfig _config;
        private readonly IDatabaseSyncClient _client;
        private readonly KeyStore _keyStore;
        private readonly DatabaseRowCursorStore _cursorStore;
        private readonly SyncGate _gate;
        private readonly Func<string, string> _keyProvider;
        private readonly ISyncClock _clock;
        private readonly CancellationToken _token;
        private readonly BlockingCollection<DatabaseSyncItem> _pending = new BlockingCollection<DatabaseSyncItem>();
        private readonly BlockingCollection<DatabaseSyncItem> _todayPending = new BlockingCollection<DatabaseSyncItem>();
        private readonly object _syncRoot = new object();
        private readonly HashSet<string> _known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Task _worker;
        private SqlcipherConnection _rowConnection;
        private string _rowConnectionAccount;

        public RowSyncWorker(
            SyncConfig config,
            IDatabaseSyncClient client,
            KeyStore keyStore,
            DatabaseRowCursorStore cursorStore,
            SyncGate gate,
            Func<string, string> keyProvider,
            ISyncClock clock,
            CancellationToken token)
        {
            _config = config;
            _client = client;
            _keyStore = keyStore;
            _cursorStore = cursorStore;
            _gate = gate;
            _keyProvider = keyProvider;
            _clock = clock;
            _token = token;
        }

        public int PendingCount => _pending.Count + _todayPending.Count;

        public void Start()
        {
            _worker = Task.Run(() => WorkerLoop());
        }

        public void Enqueue(DatabaseSyncItem item, bool today)
        {
            // 无密钥账号（如未登录/未提取到 key）不入队，避免堵塞有密钥账号的 backlog；
            // 密钥就绪后由 KeyRefreshed 回调触发重扫重新入队。
            if (item == null || string.IsNullOrWhiteSpace(_keyProvider(item.AccountId)))
            {
                return;
            }
            var key = ItemKey(item);
            lock (_syncRoot)
            {
                if (_known.Add(key))
                {
                    if (today)
                    {
                        _todayPending.Add(item);
                    }
                    else
                    {
                        _pending.Add(item);
                    }
                }
            }
        }

        private static string ItemKey(DatabaseSyncItem item)
        {
            var prefix = string.Equals(item.Mode, "today", StringComparison.OrdinalIgnoreCase) ? "today|" : "";
            return prefix + item.AccountId + "|" + item.DatabaseRelativePath;
        }

        private async Task WorkerLoop()
        {
            var token = _token;
            var reader = new SqlcipherRowReader(_keyProvider);
            var queues = new[] { _todayPending, _pending };
            while (!token.IsCancellationRequested)
            {
                DatabaseSyncItem item;
                try
                {
                    var queueIndex = BlockingCollection<DatabaseSyncItem>.TryTakeFromAny(queues, out item, Timeout.Infinite, token);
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
                var requeue = false;
                try
                {
                    requeue = await ProcessItem(reader, item, token).ConfigureAwait(false);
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
                if (requeue && !token.IsCancellationRequested)
                {
                    // 启动初期密钥尚未提取完成时不得丢弃行级同步项：延迟后重排，避免
                    // message_1..6 / contact 等 backlog 在首次全扫时被静默吞掉。
                    try
                    {
                        await _clock.DelayAsync(_config.RetryDelay, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    if (string.Equals(item.Mode, "today", StringComparison.OrdinalIgnoreCase))
                    {
                        _todayPending.Add(item);
                    }
                    else
                    {
                        _pending.Add(item);
                    }
                }
            }
        }

        private async Task<bool> ProcessItem(SqlcipherRowReader reader, DatabaseSyncItem item, CancellationToken token)
        {
            var today = string.Equals(item.Mode, "today", StringComparison.OrdinalIgnoreCase);
            var fast = today || string.Equals(item.Mode, "reconcile", StringComparison.OrdinalIgnoreCase);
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
                    result = await reader.ReadRowsAsync(item, _cursorStore, batchSize, connection, token).ConfigureAwait(false);
                }
                catch (SqlcipherException ex)
                {
                    DropRowConnection();
                    // 只有确认密钥错误（SQLITE_NOTADB=26）才让密钥失效并重新提取；
                    // busy/locked/IO 等瞬时错误只丢弃连接、稍后重建重试，否则会把有效密钥缓存删掉并触发每分钟重复全文提取。
                    if (WeChatLibrary.IsKeyFailure(ex.Code))
                    {
                        _keyStore.InvalidateKey(item.AccountId);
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

                var uploaded = await _client.UploadDatabaseChangesAsync(item, token).ConfigureAwait(false);
                if (!uploaded)
                {
                    item.Rows = null;
                    item.Watermarks = null;
                    item.SchemaSqls = null;
                    await DelayRetry(token).ConfigureAwait(false);
                    continue;
                }

                foreach (var watermark in result.Watermarks)
                {
                    _cursorStore.Advance(watermark.AccountId, watermark.DatabaseRelativePath, watermark.TableName, watermark.RowId);
                }

                // 批次上传完毕即释放行数据引用，让 GC 回收序列化对象，避免积压到工作集峰值
                item.Rows = null;
                item.Watermarks = null;
                item.SchemaSqls = null;
                ProcessMemoryTrimmer.MaybeTrim();

                if (!result.HasMoreRows)
                {
                    return false;
                }
                await _clock.DelayAsync(fast ? _config.DatabaseTodayDelay : _config.DatabaseBacklogDelay, token).ConfigureAwait(false);
            }
            return false;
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
                    _keyStore.InvalidateKey(item.AccountId);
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
        }
    }
}
