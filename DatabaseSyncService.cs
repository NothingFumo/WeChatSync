using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync
{
    /// <summary>
    /// 一次数据库同步事件。db_storage 下的数据库不再上传二进制文件，
    /// 而是通过此结构把数据库变化水位和后续可扩展的行级变更发送到服务端。
    /// </summary>
    public sealed class DatabaseSyncItem
    {
        public string AccountId { get; set; }
        public string AccountDirectoryPath { get; set; }
        public string SourcePath { get; set; }
        public string PrimaryDatabasePath { get; set; }
        public string DatabaseRelativePath { get; set; }
        public string ChangeKind { get; set; }
        public IList<string> SchemaSqls { get; set; }
        public IList<DatabaseSyncedRow> Rows { get; set; }
        public bool HasMoreRows { get; set; }
        public string RowReadStatus { get; set; }
        public string RowReadError { get; set; }
        public long Length { get; private set; }
        public DateTime LastWriteUtc { get; private set; }

        public bool RefreshFileState()
        {
            if (string.IsNullOrWhiteSpace(SourcePath) || !File.Exists(SourcePath)) return false;
            // 上传前刷新长度和修改时间，确保连续写入后的水位反映最新文件版本。
            var file = new FileInfo(SourcePath);
            Length = file.Length;
            LastWriteUtc = file.LastWriteTimeUtc;
            return true;
        }

        public static DatabaseSyncItem Create(WeChatAccount account, string changedPath, string changeKind)
        {
            if (account == null || string.IsNullOrWhiteSpace(changedPath)) return null;
            if (string.IsNullOrWhiteSpace(account.DirectoryPath) || !Directory.Exists(account.DirectoryPath)) return null;

            var changedRelativePath = FileSyncPlanner.GetRelativePath(account.DirectoryPath, changedPath);
            if (!FileSyncPlanner.IsDatabaseSyncCandidate(changedRelativePath)) return null;

            // WAL/SHM 事件统一映射回主 DB 文件，服务端只关心数据库维度的变化水位。
            var databaseRelativePath = FileSyncPlanner.GetPrimaryDatabaseRelativePath(changedRelativePath);
            var primaryDatabasePath = Path.Combine(account.DirectoryPath, databaseRelativePath.Replace('/', Path.DirectorySeparatorChar));
            var sourcePath = changedPath;
            if (!File.Exists(sourcePath)) return null;

            var item = new DatabaseSyncItem
            {
                AccountId = account.Wxid,
                AccountDirectoryPath = account.DirectoryPath,
                SourcePath = sourcePath,
                PrimaryDatabasePath = primaryDatabasePath,
                DatabaseRelativePath = databaseRelativePath,
                ChangeKind = string.IsNullOrWhiteSpace(changeKind) ? "changed" : changeKind,
                SchemaSqls = new List<string>(),
                Rows = new List<DatabaseSyncedRow>(),
                RowReadStatus = "pending"
            };
            return item.RefreshFileState() ? item : null;
        }
    }

    public interface IDatabaseSyncClient
    {
        Task<bool> UploadDatabaseChangesAsync(DatabaseSyncItem item, CancellationToken cancellationToken);
    }

    /// <summary>
    /// 数据库同步队列用于合并 db_storage 高频写入事件。上传时刷新文件状态，
    /// 因此短时间内的 WAL/DB 连续变化会被合并成最新水位。
    /// </summary>
    public sealed class DatabaseSyncQueue
    {
        private readonly Queue<DatabaseSyncItem> _queue = new Queue<DatabaseSyncItem>();
        private readonly HashSet<string> _knownItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _lockObj = new object();
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly IDatabaseSyncClient _client;
        private readonly IDatabaseRowReader _rowReader;
        private readonly IDatabaseRowCursorStore _rowCursorStore;
        private readonly TimeSpan _retryDelay;
        private readonly int _maxRowsPerBatch;
        private readonly Action<DatabaseSyncItem, string> _onCredentialFailure;

        public DatabaseSyncQueue(IDatabaseSyncClient client, TimeSpan retryDelay)
            : this(client, retryDelay, null, null, 1000)
        {
        }

        /// <summary>
        /// 创建数据库同步队列；rowReader 为空时只上传文件水位，非空时先读取新增 rows 再上传。
        /// </summary>
        public DatabaseSyncQueue(
            IDatabaseSyncClient client,
            TimeSpan retryDelay,
            IDatabaseRowReader rowReader,
            IDatabaseRowCursorStore rowCursorStore,
            int maxRowsPerBatch)
            : this(client, retryDelay, rowReader, rowCursorStore, maxRowsPerBatch, null)
        {
        }

        public DatabaseSyncQueue(
            IDatabaseSyncClient client,
            TimeSpan retryDelay,
            IDatabaseRowReader rowReader,
            IDatabaseRowCursorStore rowCursorStore,
            int maxRowsPerBatch,
            Action<DatabaseSyncItem, string> onCredentialFailure)
        {
            if (client == null) throw new ArgumentNullException("client");
            _client = client;
            _rowReader = rowReader;
            _rowCursorStore = rowCursorStore;
            _retryDelay = retryDelay;
            _maxRowsPerBatch = maxRowsPerBatch > 0 ? maxRowsPerBatch : 1000;
            _onCredentialFailure = onCredentialFailure;
        }

        public int Count
        {
            get
            {
                // Count 仅用于测试和状态观察，仍通过锁读取避免看到队列修改中的瞬时状态。
                lock (_lockObj) return _queue.Count;
            }
        }

        /// <summary>
        /// 将数据库变化放入单线程队列；同一账号同一数据库在处理完成前只保留一份。
        /// </summary>
        public bool Enqueue(DatabaseSyncItem item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.SourcePath)) return false;
            var key = BuildKey(item);
            lock (_lockObj)
            {
                // db_storage 写入会高频触发 DB/WAL 事件；同一数据库在队列里只保留一份待处理项。
                if (_knownItems.Contains(key)) return false;
                _knownItems.Add(key);
                _queue.Enqueue(item);
            }

            _signal.Set();
            return true;
        }

        /// <summary>
        /// 启动队列消费任务，负责读取 rows、上传 payload、推进 cursor 和失败重试。
        /// </summary>
        public Task StartAsync(Action<DatabaseSyncItem> onUploaded, CancellationToken cancellationToken)
        {
            return Task.Run(async () =>
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    DatabaseSyncItem item = null;
                    lock (_lockObj)
                    {
                        if (_queue.Count > 0)
                        {
                            item = _queue.Dequeue();
                        }
                    }

                    if (item == null)
                    {
                        _signal.WaitOne(TimeSpan.FromSeconds(1));
                        continue;
                    }

                    var key = BuildKey(item);
                    try
                    {
                        if (!item.RefreshFileState())
                        {
                            lock (_lockObj) _knownItems.Remove(key);
                            continue;
                        }

                        DatabaseRowReadResult rowReadResult = null;
                        if (_rowReader != null)
                        {
                            // 行读取失败时不上传空 rows，保留队列项等待 key 或 WCDB 状态恢复后重试。
                            rowReadResult = await _rowReader.ReadRowsAsync(
                                item,
                                _rowCursorStore,
                                _maxRowsPerBatch,
                                cancellationToken).ConfigureAwait(false);

                            if (rowReadResult == null || !rowReadResult.Success)
                            {
                                item.SchemaSqls = new List<string>();
                                item.Rows = new List<DatabaseSyncedRow>();
                                item.RowReadStatus = "failed";
                                item.RowReadError = rowReadResult == null ? "Database row reader returned no result." : rowReadResult.Error;
                                if (IsCredentialFailure(item.RowReadError))
                                {
                                    // 只有明确属于 key/密码不可用的失败才触发重新获取。网络或服务端错误不走这里。
                                    if (_onCredentialFailure != null) _onCredentialFailure(item, item.RowReadError);
                                }
                                Requeue(item, key);
                                await Task.Delay(_retryDelay, cancellationToken).ConfigureAwait(false);
                                continue;
                            }

                            item.SchemaSqls = rowReadResult.SchemaSqls ?? new List<string>();
                            item.Rows = rowReadResult.Rows ?? new List<DatabaseSyncedRow>();
                            item.HasMoreRows = rowReadResult.HasMoreRows;
                            item.RowReadStatus = item.HasMoreRows ? "partial" : "ok";
                            item.RowReadError = rowReadResult.Error;
                        }
                        else
                        {
                            item.SchemaSqls = item.SchemaSqls ?? new List<string>();
                            item.Rows = item.Rows ?? new List<DatabaseSyncedRow>();
                            item.HasMoreRows = false;
                            item.RowReadStatus = "not_configured";
                            item.RowReadError = null;
                        }

                        if (await _client.UploadDatabaseChangesAsync(item, cancellationToken).ConfigureAwait(false))
                        {
                            if (rowReadResult != null && _rowCursorStore != null)
                            {
                                // 只有服务端确认接收后才推进 row 游标，避免上传失败造成数据缺口。
                                _rowCursorStore.MarkSynced(rowReadResult.Watermarks);
                            }

                            if (item.HasMoreRows)
                            {
                                // 本批超过 maxRows 时立即重排同一数据库，直到服务端追上所有新增行。
                                Requeue(item, key);
                                continue;
                            }

                            lock (_lockObj) _knownItems.Remove(key);
                            if (onUploaded != null) onUploaded(item);
                        }
                        else
                        {
                            Requeue(item, key);
                            await Task.Delay(_retryDelay, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        Requeue(item, key);
                        break;
                    }
                    catch (Exception ex)
                    {
                        Requeue(item, key);
                        await Task.Delay(_retryDelay, cancellationToken).ConfigureAwait(false);
                    }
                }
            }, cancellationToken);
        }

        public static string GetCheckpointKey(DatabaseSyncItem item)
        {
            return "dbsync/" + (item.AccountId ?? string.Empty) + "/" +
                   (item.DatabaseRelativePath ?? string.Empty).Replace('\\', '/');
        }

        private void Requeue(DatabaseSyncItem item, string key)
        {
            lock (_lockObj)
            {
                _knownItems.Add(key);
                _queue.Enqueue(item);
            }
            _signal.Set();
        }

        private static string BuildKey(DatabaseSyncItem item)
        {
            return string.Join("|", item.AccountId ?? string.Empty, item.DatabaseRelativePath ?? string.Empty);
        }

        internal static bool IsCredentialFailure(string error)
        {
            if (string.IsNullOrWhiteSpace(error)) return false;
            return error.IndexOf("Database key is not available", StringComparison.OrdinalIgnoreCase) >= 0
                   || error.IndexOf("WCDB account open failed", StringComparison.OrdinalIgnoreCase) >= 0
                   || error.IndexOf("key", StringComparison.OrdinalIgnoreCase) >= 0
                   && error.IndexOf("not available", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
