using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WeChatSync;

namespace WeChatSync.Tests.TestSupport
{
    internal sealed class RecordedFileUpload
    {
        public string AccountId { get; set; }
        public string RelativePath { get; set; }
        public string Sha256 { get; set; }
        public int ChunkIndex { get; set; }
        public int ChunkTotal { get; set; }
        public int ChunkLength { get; set; }
        public int ItemCount { get; set; }
    }

    internal sealed class InMemoryFileUploadTransport : IFileUploadTransport, IDisposable
    {
        private readonly object _syncRoot = new object();
        private readonly List<RecordedFileUpload> _wholeCalls = new List<RecordedFileUpload>();
        private readonly List<RecordedFileUpload> _chunkCalls = new List<RecordedFileUpload>();
        private readonly List<RecordedFileUpload> _batchCalls = new List<RecordedFileUpload>();
        private readonly List<string> _chunkQueries = new List<string>();

        public Func<UploadItem, string, bool> WholeHandler { get; set; }
        public Func<UploadItem, int, bool> ChunkHandler { get; set; }
        public Func<string, int, bool> BatchHandler { get; set; }
        public HashSet<int> ReceivedChunks { get; set; } = new HashSet<int>();

        public int WholeCount { get { lock (_syncRoot) return _wholeCalls.Count; } }
        public int ChunkCount { get { lock (_syncRoot) return _chunkCalls.Count; } }
        public int BatchCount { get { lock (_syncRoot) return _batchCalls.Count; } }

        public List<RecordedFileUpload> SnapshotWhole()
        {
            lock (_syncRoot) return new List<RecordedFileUpload>(_wholeCalls);
        }

        public List<RecordedFileUpload> SnapshotChunks()
        {
            lock (_syncRoot) return new List<RecordedFileUpload>(_chunkCalls);
        }

        public List<RecordedFileUpload> SnapshotBatch()
        {
            lock (_syncRoot) return new List<RecordedFileUpload>(_batchCalls);
        }

        public Task<bool> UploadWholeAsync(UploadItem item, string sha256, DateTime lastWriteUtc, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_syncRoot)
            {
                _wholeCalls.Add(new RecordedFileUpload
                {
                    AccountId = item.AccountId,
                    RelativePath = item.RelativePath,
                    Sha256 = sha256
                });
            }
            return Task.FromResult((WholeHandler ?? ((i, s) => true))(item, sha256));
        }

        public Task<HashSet<int>> QueryReceivedChunksAsync(string uploadId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_syncRoot)
            {
                _chunkQueries.Add(uploadId);
                return Task.FromResult(new HashSet<int>(ReceivedChunks));
            }
        }

        public Task<bool> UploadChunkAsync(
            UploadItem item,
            string sha256,
            DateTime lastWriteUtc,
            string uploadId,
            int index,
            int total,
            byte[] buffer,
            int count,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_syncRoot)
            {
                _chunkCalls.Add(new RecordedFileUpload
                {
                    AccountId = item.AccountId,
                    RelativePath = item.RelativePath,
                    Sha256 = sha256,
                    ChunkIndex = index,
                    ChunkTotal = total,
                    ChunkLength = count
                });
            }
            return Task.FromResult((ChunkHandler ?? ((i, idx) => true))(item, index));
        }

        public Task<bool> UploadBatchAsync(string accountId, string tarPath, string sha256, int itemCount, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_syncRoot)
            {
                _batchCalls.Add(new RecordedFileUpload
                {
                    AccountId = accountId,
                    Sha256 = sha256,
                    ItemCount = itemCount
                });
            }
            return Task.FromResult((BatchHandler ?? ((s, count) => true))(sha256, itemCount));
        }

        public void Dispose()
        {
            lock (_syncRoot)
            {
                WholeHandler = null;
                ChunkHandler = null;
                BatchHandler = null;
            }
        }
    }

    internal sealed class UploadTempFixture : IDisposable
    {
        private readonly string _tempRoot;

        public UploadTempFixture()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "wcs-upload-tests-" + Guid.NewGuid().ToString("N"));
            StateDirectory = Path.Combine(_tempRoot, "state");
            FilesDirectory = Path.Combine(_tempRoot, "files");
            Directory.CreateDirectory(StateDirectory);
            Directory.CreateDirectory(FilesDirectory);
        }

        public string StateDirectory { get; private set; }
        public string FilesDirectory { get; private set; }

        public SyncConfig Config()
        {
            return new SyncConfig
            {
                StateDirectory = StateDirectory,
                SmallFileThreshold = 4,
                ChunkThreshold = 8,
                ChunkSize = 4,
                BatchMaxBytes = 1024 * 1024,
                BatchMaxFiles = 2,
                BatchMaxDelay = TimeSpan.Zero,
                UploadConcurrency = 2,
                RetryDelay = TimeSpan.Zero,
                UploadFileTimeout = TimeSpan.FromSeconds(5),
                ThrottleMinDelay = TimeSpan.Zero,
                ThrottleMaxDelay = TimeSpan.Zero,
            };
        }

        public UploadItem CreateFile(string name, int length, byte fill = 1, string contentKind = "file")
        {
            var path = Path.Combine(FilesDirectory, name);
            var bytes = new byte[length];
            for (var i = 0; i < bytes.Length; i++) bytes[i] = fill;
            File.WriteAllBytes(path, bytes);
            var info = new FileInfo(path);
            return ToItem(name, info, contentKind);
        }

        public UploadItem Refresh(UploadItem item, int length, byte fill)
        {
            var bytes = new byte[length];
            for (var i = 0; i < bytes.Length; i++) bytes[i] = fill;
            File.WriteAllBytes(item.SourcePath, bytes);
            File.SetLastWriteTimeUtc(item.SourcePath, DateTime.UtcNow);
            var info = new FileInfo(item.SourcePath);
            return new UploadItem
            {
                AccountId = item.AccountId,
                SourcePath = item.SourcePath,
                RelativePath = item.RelativePath,
                ContentKind = item.ContentKind,
                Length = info.Length,
                LastWriteUtc = info.LastWriteTimeUtc,
            };
        }

        private static UploadItem ToItem(string relativeName, FileInfo info, string contentKind)
        {
            return new UploadItem
            {
                AccountId = "wxid_test",
                SourcePath = info.FullName,
                RelativePath = "files/" + relativeName,
                ContentKind = contentKind,
                Length = info.Length,
                LastWriteUtc = info.LastWriteTimeUtc,
            };
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempRoot, true); } catch { }
        }
    }
}
