using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WeChatSync.RowSync;

namespace WeChatSync.Tests.TestSupport
{
    internal sealed class FakeSyncClock : ISyncClock
    {
        public DateTime Now { get; set; } = DateTime.Now;
        public int WaitCalls { get; private set; }
        public int DelayCalls { get; private set; }

        public bool Wait(TimeSpan duration, CancellationToken token)
        {
            WaitCalls++;
            if (token.IsCancellationRequested) return false;
            return false;
        }

        public Task DelayAsync(TimeSpan duration, CancellationToken token)
        {
            DelayCalls++;
            token.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        }
    }

    internal sealed class RecordedRowSyncBatch
    {
        public string AccountId { get; set; }
        public string PayloadJson { get; set; }
    }

    internal sealed class InMemoryRowSyncTransport : IRowSyncTransport, IDisposable
    {
        private readonly object _syncRoot = new object();
        private readonly List<RecordedRowSyncBatch> _batches = new List<RecordedRowSyncBatch>();
        private readonly Queue<Func<string, string, RowSyncRawResponse>> _responses =
            new Queue<Func<string, string, RowSyncRawResponse>>();
        private readonly Func<string, string, RowSyncRawResponse> _defaultHandler;

        public InMemoryRowSyncTransport()
            : this((accountId, payload) => new RowSyncRawResponse
            {
                IsSuccessStatusCode = true,
                Body = "{\"applied\":0,\"watermarks\":0,\"indexErrors\":[]}"
            })
        {
        }

        public InMemoryRowSyncTransport(Func<string, string, RowSyncRawResponse> defaultHandler)
        {
            _defaultHandler = defaultHandler;
        }

        public int BatchCount
        {
            get
            {
                lock (_syncRoot) return _batches.Count;
            }
        }

        public void EnqueueResponse(bool success, string body)
        {
            EnqueueHandler((accountId, payload) => new RowSyncRawResponse
            {
                IsSuccessStatusCode = success,
                Body = body
            });
        }

        public void EnqueueHandler(Func<string, string, RowSyncRawResponse> handler)
        {
            lock (_syncRoot)
            {
                _responses.Enqueue(handler);
            }
        }

        public Task<RowSyncRawResponse> SendDatabaseChangesAsync(
            string accountId,
            string payloadJson,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Func<string, string, RowSyncRawResponse> handler;
            lock (_syncRoot)
            {
                _batches.Add(new RecordedRowSyncBatch { AccountId = accountId, PayloadJson = payloadJson });
                handler = _responses.Count > 0 ? _responses.Dequeue() : null;
            }
            return Task.FromResult((handler ?? _defaultHandler)(accountId, payloadJson));
        }

        public RecordedRowSyncBatch WaitForBatch(int count, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                lock (_syncRoot)
                {
                    if (_batches.Count >= count) return _batches[count - 1];
                }
                Thread.Sleep(10);
            }
            throw new TimeoutException("等待第 " + count + " 个行级同步批次超时");
        }

        public RecordedRowSyncBatch WaitForBatchContaining(string fragment, int timeoutMs = 5000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                lock (_syncRoot)
                {
                    foreach (var batch in _batches)
                    {
                        if (batch.PayloadJson.IndexOf(fragment, StringComparison.Ordinal) >= 0) return batch;
                    }
                }
                Thread.Sleep(10);
            }
            throw new TimeoutException("等待包含 " + fragment + " 的行级同步批次超时");
        }

        public List<RecordedRowSyncBatch> Snapshot()
        {
            lock (_syncRoot) return new List<RecordedRowSyncBatch>(_batches);
        }

        public void Dispose()
        {
            lock (_syncRoot)
            {
                _responses.Clear();
            }
        }
    }

    internal sealed class EncryptedWeChatFixture : IDisposable
    {
        private const int CreateFlag = 4;
        private readonly string _tempRoot;

        public EncryptedWeChatFixture()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "wcs-row-tests-" + Guid.NewGuid().ToString("N"));
            Root = Path.Combine(_tempRoot, "xwechat_files");
            StateDirectory = Path.Combine(_tempRoot, "state");
            var accountDir = Path.Combine(Root, "wxid_test_203d");
            SessionDbPath = Path.Combine(accountDir, "db_storage", "session_store", "session.db");
            MessageDbPath = Path.Combine(accountDir, "db_storage", "message", "message_0.db");
            Directory.CreateDirectory(StateDirectory);
            CreateEncryptedDatabase(SessionDbPath, "CREATE TABLE session_probe (id INTEGER PRIMARY KEY, name TEXT);");
            CreateEncryptedDatabase(MessageDbPath, "CREATE TABLE msg (id INTEGER PRIMARY KEY, local_type INTEGER, create_time INTEGER, content TEXT);");
        }

        public string Root { get; private set; }
        public string StateDirectory { get; private set; }
        public string AccountId { get { return "wxid_test"; } }
        public string KeyHex { get; private set; } = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
        public string SessionDbPath { get; private set; }
        public string MessageDbPath { get; private set; }

        public void InsertMessage(long id, long createTime, string content)
        {
            var escaped = (content ?? string.Empty).Replace("'", "''");
            ExecuteOnEncryptedDatabase(
                MessageDbPath,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "INSERT INTO msg (id, local_type, create_time, content) VALUES ({0}, 1, {1}, '{2}');",
                    id,
                    createTime,
                    escaped));
        }

        public static long TodayStartUnix()
        {
            return new DateTimeOffset(DateTime.Today).ToUnixTimeSeconds();
        }

        private void CreateEncryptedDatabase(string path, string ddl)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            ExecuteOnEncryptedDatabase(path, ddl);
        }

        private void ExecuteOnEncryptedDatabase(string path, string sql)
        {
            var keyBytes = ToKeyBytes(KeyHex);
            IntPtr db;
            var flags = SqlcipherInterop.OpenReadWrite | CreateFlag;
            var rc = SqlcipherInterop.sqlite3_open_v2(SqlcipherInterop.ToUtf8Z(path), out db, flags, null);
            if (rc != SqlcipherInterop.Ok)
            {
                throw new InvalidOperationException("sqlite3_open_v2 failed: " + rc);
            }
            try
            {
                rc = SqlcipherInterop.sqlite3_key(db, keyBytes, keyBytes.Length);
                if (rc != SqlcipherInterop.Ok)
                {
                    throw new InvalidOperationException("sqlite3_key failed: " + rc);
                }
                var busyError = SqlcipherInterop.Execute(db, "PRAGMA busy_timeout = 5000;");
                if (busyError != null)
                {
                    throw new InvalidOperationException("sqlcipher busy_timeout failed: " + busyError);
                }
                var error = SqlcipherInterop.Execute(db, sql);
                if (error != null)
                {
                    throw new InvalidOperationException("sqlcipher exec failed: " + error);
                }
            }
            finally
            {
                SqlcipherInterop.sqlite3_close_v2(db);
            }
        }

        private static byte[] ToKeyBytes(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            }
            return bytes;
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }
    }
}
