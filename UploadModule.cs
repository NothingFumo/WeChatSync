using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync
{
    /// <summary>
    /// upload module 的窄网络 adapter seam：只承载原始文件/批包/分片请求。
    /// 生产 adapter 为 HttpUploadClient，测试使用 in-memory adapter。
    /// </summary>
    public interface IFileUploadTransport
    {
        Task<bool> UploadWholeAsync(
            UploadItem item,
            string sha256,
            DateTime lastWriteUtc,
            CancellationToken cancellationToken);

        Task<HashSet<int>> QueryReceivedChunksAsync(string uploadId, CancellationToken cancellationToken);

        Task<bool> UploadChunkAsync(
            UploadItem item,
            string sha256,
            DateTime lastWriteUtc,
            string uploadId,
            int index,
            int total,
            byte[] buffer,
            int count,
            CancellationToken cancellationToken);

        Task<bool> UploadBatchAsync(
            string accountId,
            string tarPath,
            string sha256,
            int itemCount,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// 文件上传 module：拥有 checkpoint 查询/确认、大小分级、批包与分片、同路径去重、
    /// 重试/节流、临时 tar 生命周期以及网络 adapter seam。FileMirrorService 与 KeySyncService
    /// 只把观察到的文件交给这里；上传消费跟不上时由 PendingCount 反压。
    /// </summary>
    public sealed class UploadModule : IDisposable
    {
        private readonly SyncConfig _config;
        private readonly IFileUploadTransport _transport;
        private readonly SyncCheckpointStore _checkpoint;
        private readonly SyncGate _gate;
        private readonly AdaptiveThrottle _throttle;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly BlockingCollection<string> _singleQueue = new BlockingCollection<string>();
        private readonly BlockingCollection<string> _batchQueue = new BlockingCollection<string>();
        private readonly object _syncRoot = new object();
        private readonly Dictionary<string, FileSlot> _slots =
            new Dictionary<string, FileSlot>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _batchCurrent = new List<string>();
        private readonly List<Task> _singleWorkers = new List<Task>();
        private Task _batchWorker;
        private string _batchAccount;
        private long _batchCurrentBytes;
        private DateTime _batchCurrentSinceUtc = DateTime.UtcNow;

        private sealed class FileSlot
        {
            public UploadItem Item;
            public bool Queued;
            public bool InFlight;
            public UploadItem DirtyItem;
        }

        public UploadModule(
            SyncConfig config,
            IFileUploadTransport transport,
            SyncGate gate,
            AdaptiveThrottle throttle = null)
        {
            _config = config ?? throw new ArgumentNullException("config");
            _transport = transport ?? throw new ArgumentNullException("transport");
            _gate = gate ?? new SyncGate();
            _throttle = throttle;
            _checkpoint = new SyncCheckpointStore(config.CheckpointPath);
        }

        public int PendingCount
        {
            get
            {
                lock (_syncRoot)
                {
                    var count = 0;
                    foreach (var slot in _slots.Values)
                    {
                        if ((slot.Queued && !slot.InFlight) || slot.DirtyItem != null) count++;
                    }
                    return count;
                }
            }
        }

        /// <summary>接收一个观察到的文件：checkpoint 已是最新则跳过；同路径已排队/在途时合并。</summary>
        public void Enqueue(UploadItem item)
        {
            if (item == null
                || string.IsNullOrEmpty(item.AccountId)
                || string.IsNullOrEmpty(item.SourcePath)
                || string.IsNullOrEmpty(item.RelativePath))
            {
                return;
            }

            FileInfo info;
            try
            {
                info = new FileInfo(item.SourcePath);
                if (!info.Exists) return;
            }
            catch
            {
                return;
            }

            if (item.Length <= 0) item.Length = info.Length;
            if (item.LastWriteUtc == default(DateTime)) item.LastWriteUtc = info.LastWriteTimeUtc;

            if (_checkpoint.IsUpToDate(GetCheckpointKey(item.AccountId, item.RelativePath), item.Length, item.LastWriteUtc))
            {
                return;
            }

            var key = GetKey(item);
            var batch = ShouldRouteToBatch(item);
            var route = false;
            lock (_syncRoot)
            {
                FileSlot slot;
                if (_slots.TryGetValue(key, out slot))
                {
                    if (slot.InFlight)
                    {
                        // 当前文件正在上传：记录最新观察，完成后重跑；不并发上传同一路径。
                        slot.DirtyItem = item;
                        return;
                    }
                    slot.Item = item;
                    return;
                }
                slot = new FileSlot { Item = item, Queued = true };
                _slots[key] = slot;
                route = true;
            }

            if (route) Route(key, batch);
        }

        public void Start()
        {
            if (_batchWorker != null) return;
            var concurrency = Math.Max(1, _config.UploadConcurrency);
            for (var i = 0; i < concurrency; i++)
            {
                _singleWorkers.Add(Task.Run(() => SingleWorkerLoop()));
            }
            _batchWorker = Task.Run(() => BatchWorkerLoop());
        }

        private void Route(string key, bool batch)
        {
            try
            {
                if (batch) _batchQueue.Add(key);
                else _singleQueue.Add(key);
            }
            catch (InvalidOperationException)
            {
                // 队列已关闭
            }
        }

        private bool ShouldRouteToBatch(UploadItem item)
        {
            if (item == null) return false;
            if (string.Equals(item.ContentKind, "key", StringComparison.OrdinalIgnoreCase)) return false;
            return _config.SmallFileThreshold > 0 && item.Length < _config.SmallFileThreshold;
        }

        private async Task SingleWorkerLoop()
        {
            var token = _cancellation.Token;
            foreach (var key in _singleQueue.GetConsumingEnumerable(token))
            {
                try
                {
                    _gate.Wait(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                UploadItem item = null;
                lock (_syncRoot)
                {
                    FileSlot slot;
                    if (_slots.TryGetValue(key, out slot) && slot.Queued && !slot.InFlight)
                    {
                        slot.Queued = false;
                        slot.InFlight = true;
                        item = slot.Item;
                    }
                }
                if (item == null) continue;

                try
                {
                    await UploadSingleWithRetriesAsync(item, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    CompleteSingleSlot(key);
                    break;
                }
                catch (Exception)
                {
                    // 上传失败按原有队列语义结束当前条目；若有新的观察事件则继续重跑。
                }
                CompleteSingleSlot(key);
            }
        }

        private async Task UploadSingleWithRetriesAsync(UploadItem item, CancellationToken token)
        {
            var consecutiveFailures = 0;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var file = new FileInfo(item.SourcePath);
                    if (!file.Exists) return;
                    item.UploadedLength = file.Length;
                    item.UploadedLastWriteUtc = file.LastWriteTimeUtc;

                    if (await UploadSingleAttemptAsync(item, file, token).ConfigureAwait(false))
                    {
                        _checkpoint.MarkUploaded(
                            GetCheckpointKey(item.AccountId, item.RelativePath),
                            item.UploadedLength,
                            item.UploadedLastWriteUtc);
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                }

                if (!File.Exists(item.SourcePath)) return;
                consecutiveFailures++;
                if (consecutiveFailures >= 10) return;
                try
                {
                    await Task.Delay(_config.RetryDelay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
            }
        }

        private async Task<bool> UploadSingleAttemptAsync(UploadItem item, FileInfo file, CancellationToken token)
        {
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeoutCts.CancelAfter(_config.UploadFileTimeout);
                var uploadToken = timeoutCts.Token;
                var sha256 = ComputeSha256(item.SourcePath);
                if (_config.ChunkThreshold > 0 && file.Length > _config.ChunkThreshold)
                {
                    return await UploadChunkedAsync(item, file, sha256, uploadToken).ConfigureAwait(false);
                }
                return await _transport.UploadWholeAsync(item, sha256, file.LastWriteTimeUtc, uploadToken)
                    .ConfigureAwait(false);
            }
        }

        private async Task<bool> UploadChunkedAsync(
            UploadItem item,
            FileInfo file,
            string sha256,
            CancellationToken token)
        {
            var size = (int)Math.Max(1, _config.ChunkSize);
            var total = (int)((file.Length + size - 1) / size);
            var uploadId = sha256.Substring(0, 32) + "-" + file.Length.ToString(CultureInfo.InvariantCulture);
            var received = await _transport.QueryReceivedChunksAsync(uploadId, token).ConfigureAwait(false)
                           ?? new HashSet<int>();
            var buffer = new byte[size];
            for (var index = 0; index < total; index++)
            {
                // 已落分片跳过；末片始终重发——服务端组装动作挂在末片上。
                if (index != total - 1 && received.Contains(index))
                {
                    continue;
                }
                var offset = (long)index * size;
                var length = (int)Math.Min(size, file.Length - offset);
                using (var stream = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    stream.Seek(offset, SeekOrigin.Begin);
                    var read = 0;
                    while (read < length)
                    {
                        var n = stream.Read(buffer, read, length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read < length) return false;
                }

                if (!await _transport.UploadChunkAsync(
                    item,
                    sha256,
                    file.LastWriteTimeUtc,
                    uploadId,
                    index,
                    total,
                    buffer,
                    length,
                    token).ConfigureAwait(false))
                {
                    return false;
                }
            }
            return true;
        }

        private void CompleteSingleSlot(string key)
        {
            var route = false;
            var batch = false;
            lock (_syncRoot)
            {
                FileSlot slot;
                if (!_slots.TryGetValue(key, out slot)) return;
                slot.InFlight = false;
                if (slot.DirtyItem != null)
                {
                    slot.Item = slot.DirtyItem;
                    slot.DirtyItem = null;
                    slot.Queued = true;
                    route = true;
                    batch = ShouldRouteToBatch(slot.Item);
                }
                else
                {
                    _slots.Remove(key);
                }
            }
            if (route) Route(key, batch);
        }

        private async Task BatchWorkerLoop()
        {
            var token = _cancellation.Token;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    _gate.Wait(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                string key;
                var took = false;
                try
                {
                    took = _batchQueue.TryTake(out key, 1000, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (took && key != null)
                {
                    UploadItem item = null;
                    lock (_syncRoot)
                    {
                        FileSlot slot;
                        if (_slots.TryGetValue(key, out slot) && slot.Queued && !slot.InFlight)
                        {
                            item = slot.Item;
                        }
                    }
                    if (item == null) continue;

                    if (_batchCurrent.Count > 0
                        && !string.Equals(_batchAccount, item.AccountId, StringComparison.OrdinalIgnoreCase))
                    {
                        await FlushBatch(token).ConfigureAwait(false);
                    }
                    if (_batchCurrent.Count == 0)
                    {
                        _batchAccount = item.AccountId;
                        _batchCurrentSinceUtc = DateTime.UtcNow;
                    }
                    if (!_batchCurrent.Contains(key))
                    {
                        _batchCurrent.Add(key);
                        _batchCurrentBytes += item.Length;
                    }
                    if (_batchCurrent.Count >= _config.BatchMaxFiles || _batchCurrentBytes >= _config.BatchMaxBytes)
                    {
                        await FlushBatch(token).ConfigureAwait(false);
                    }
                    continue;
                }

                if (_batchCurrent.Count > 0
                    && (DateTime.UtcNow - _batchCurrentSinceUtc) >= _config.BatchMaxDelay)
                {
                    await FlushBatch(token).ConfigureAwait(false);
                }
            }
        }

        private async Task FlushBatch(CancellationToken token)
        {
            if (_batchCurrent.Count == 0) return;
            var keys = new List<string>(_batchCurrent);
            _batchCurrent.Clear();
            _batchCurrentBytes = 0;
            _batchAccount = null;

            var pack = new List<KeyValuePair<string, UploadItem>>();
            var accountId = (string)null;
            lock (_syncRoot)
            {
                foreach (var key in keys)
                {
                    FileSlot slot;
                    if (!_slots.TryGetValue(key, out slot) || !slot.Queued || slot.InFlight) continue;
                    slot.Queued = false;
                    slot.InFlight = true;
                    pack.Add(new KeyValuePair<string, UploadItem>(key, slot.Item));
                    if (accountId == null) accountId = slot.Item.AccountId;
                }
            }
            if (pack.Count == 0 || string.IsNullOrEmpty(accountId)) return;

            var tarPath = Path.Combine(Path.GetTempPath(), "wcs-" + Guid.NewGuid().ToString("N") + ".tar");
            var skipped = new List<string>();
            try
            {
                for (var attempt = 0; attempt < 10 && !token.IsCancellationRequested; attempt++)
                {
                    var files = new List<KeyValuePair<string, string>>();
                    foreach (var pair in pack)
                    {
                        if (File.Exists(pair.Value.SourcePath))
                        {
                            files.Add(new KeyValuePair<string, string>(pair.Value.SourcePath, pair.Value.RelativePath));
                        }
                    }
                    if (files.Count == 0) break;

                    List<string> writtenNames;
                    try
                    {
                        writtenNames = TarPackWriter.Write(tarPath, files, out skipped);
                    }
                    catch
                    {
                        writtenNames = new List<string>();
                    }
                    if (writtenNames == null || writtenNames.Count == 0) break;

                    var sha = ComputeSha256(tarPath);
                    var ok = false;
                    try
                    {
                        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            timeoutCts.CancelAfter(_config.UploadFileTimeout);
                            ok = await _transport.UploadBatchAsync(
                                accountId,
                                tarPath,
                                sha,
                                writtenNames.Count,
                                timeoutCts.Token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        if (token.IsCancellationRequested) throw;
                    }
                    catch
                    {
                        ok = false;
                    }

                    if (ok)
                    {
                        MarkPackUploaded(pack, writtenNames);
                        break;
                    }
                    if (_throttle != null) _throttle.Pace(token);
                }
            }
            finally
            {
                try { if (File.Exists(tarPath)) File.Delete(tarPath); } catch { }
                ProcessMemoryTrimmer.MaybeTrim();
                if (_throttle != null) _throttle.Pace(token);
            }

            CompleteBatchSlots(pack, skipped);
        }

        private void MarkPackUploaded(
            List<KeyValuePair<string, UploadItem>> pack,
            List<string> writtenNames)
        {
            var written = new HashSet<string>(writtenNames ?? new List<string>(), StringComparer.Ordinal);
            foreach (var pair in pack)
            {
                var item = pair.Value;
                if (!written.Contains(item.RelativePath ?? string.Empty)) continue;
                try
                {
                    var info = new FileInfo(item.SourcePath);
                    if (!info.Exists) continue;
                    _checkpoint.MarkUploaded(
                        GetCheckpointKey(item.AccountId, item.RelativePath),
                        info.Length,
                        info.LastWriteTimeUtc);
                }
                catch
                {
                    // checkpoint 失败只影响去重，不影响正确性
                }
            }
        }

        private void CompleteBatchSlots(
            List<KeyValuePair<string, UploadItem>> pack,
            List<string> skipped)
        {
            var skippedSet = new HashSet<string>(skipped ?? new List<string>(), StringComparer.Ordinal);
            var routeBatch = new List<string>();
            var routeSingle = new List<string>();
            lock (_syncRoot)
            {
                foreach (var pair in pack)
                {
                    var key = pair.Key;
                    FileSlot slot;
                    if (!_slots.TryGetValue(key, out slot)) continue;
                    slot.InFlight = false;

                    if (slot.DirtyItem != null)
                    {
                        var dirty = slot.DirtyItem;
                        slot.DirtyItem = null;
                        slot.Item = dirty;
                        slot.Queued = true;
                        if (skippedSet.Contains(dirty.RelativePath ?? string.Empty)) routeSingle.Add(key);
                        else if (ShouldRouteToBatch(dirty)) routeBatch.Add(key);
                        else routeSingle.Add(key);
                    }
                    else if (skippedSet.Contains(pair.Value.RelativePath ?? string.Empty))
                    {
                        // ustar 无法表示的超长单段文件名：改走单文件通道。
                        slot.Queued = true;
                        routeSingle.Add(key);
                    }
                    else
                    {
                        _slots.Remove(key);
                    }
                }
            }

            foreach (var key in routeBatch) Route(key, true);
            foreach (var key in routeSingle) Route(key, false);
        }

        private static string GetKey(UploadItem item)
        {
            return (item.AccountId ?? string.Empty) + "|"
                   + (item.RelativePath ?? string.Empty).Replace('\\', '/');
        }

        private static string GetCheckpointKey(string accountId, string relativePath)
        {
            return accountId + "/" + (relativePath ?? string.Empty).Replace('\\', '/');
        }

        private static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var bytes = sha.ComputeHash(stream);
                var builder = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes)
                {
                    builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                }
                return builder.ToString();
            }
        }

        public void Dispose()
        {
            try
            {
                _cancellation.Cancel();
                _singleQueue.CompleteAdding();
                _batchQueue.CompleteAdding();
                Task.WaitAll(_singleWorkers.ToArray(), TimeSpan.FromSeconds(3));
                if (_batchWorker != null) _batchWorker.Wait(TimeSpan.FromSeconds(3));
            }
            catch
            {
            }
            try { _singleQueue.Dispose(); } catch { }
            try { _batchQueue.Dispose(); } catch { }
            try { _checkpoint.Dispose(); } catch { }
            _cancellation.Dispose();
        }
    }
}
