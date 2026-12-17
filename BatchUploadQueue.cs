using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync
{
    /// <summary>
    /// 小文件批包上传队列（大量小文件场景的核心优化）。
    ///
    /// 设计：把小文件累积成 tar 包（≤BatchMaxBytes 或 ≤BatchMaxFiles 或空闲 BatchMaxDelay 即打包），
    /// 单包一次 HTTP 上传，服务端解包落盘——把十万级小文件的请求数降到包数量级。
    /// 大文件不进入本队列（走 UploadQueue 单请求/分片）。
    ///
    /// 静默无痕：临时 tar 落在系统 temp 目录，上传成功即删除；失败重打包重试（上限后放弃）；
    /// 全程无日志输出、无 UI、无子进程。节流由 AdaptiveThrottle 控制（微信活跃时让位）。
    /// </summary>
    public sealed class BatchUploadQueue : IDisposable
    {
        private readonly IBatchUploadClient _client;
        private readonly SyncCheckpointStore _checkpoint;
        private readonly SyncConfig _config;
        private readonly AdaptiveThrottle _throttle;
        private readonly BlockingCollection<UploadItem> _pending = new BlockingCollection<UploadItem>();
        private readonly List<UploadItem> _current = new List<UploadItem>();
        private long _currentBytes;
        private DateTime _currentSinceUtc = DateTime.UtcNow;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly SyncGate _gate;
        private readonly UploadQueue _singleQueue;
        private Task _worker;

        public BatchUploadQueue(IBatchUploadClient client, SyncCheckpointStore checkpoint, SyncConfig config,
            AdaptiveThrottle throttle, SyncGate gate, UploadQueue singleQueue = null)
        {
            _client = client;
            _checkpoint = checkpoint;
            _config = config;
            _throttle = throttle;
            _gate = gate;
            _singleQueue = singleQueue;
        }

        public void Enqueue(UploadItem item)
        {
            if (item == null) return;
            try
            {
                _pending.Add(item);
            }
            catch (InvalidOperationException)
            {
                // 队列已关闭
            }
        }

        public void Start()
        {
            _worker = Task.Run(() => WorkerLoop());
        }

        private async Task WorkerLoop()
        {
            var token = _cancellation.Token;
            while (!token.IsCancellationRequested)
            {
                _gate.Wait(token);
                UploadItem item;
                var took = false;
                try
                {
                    took = _pending.TryTake(out item, 1000, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (took && item != null)
                {
                    if (_current.Count > 0 && !string.Equals(_current[0].AccountId, item.AccountId, StringComparison.OrdinalIgnoreCase))
                    {
                        await Flush(token).ConfigureAwait(false); // 账号隔离：换账号先出包
                    }
                    if (_current.Count == 0)
                    {
                        _currentSinceUtc = DateTime.UtcNow;
                    }
                    _current.Add(item);
                    _currentBytes += GetLength(item);

                    if (_current.Count >= _config.BatchMaxFiles || _currentBytes >= _config.BatchMaxBytes)
                    {
                        await Flush(token).ConfigureAwait(false);
                    }
                    continue;
                }

                // 空闲：超时未满即出包（避免小包长期悬挂）
                if (_current.Count > 0 && (DateTime.UtcNow - _currentSinceUtc) >= _config.BatchMaxDelay)
                {
                    await Flush(token).ConfigureAwait(false);
                }
            }
        }

        private async Task Flush(CancellationToken token)
        {
            if (_current.Count == 0) return;
            var pack = new List<UploadItem>(_current);
            _current.Clear();
            _currentBytes = 0;

            var accountId = pack[0].AccountId;
            var tarPath = Path.Combine(Path.GetTempPath(), "wcs-" + Guid.NewGuid().ToString("N") + ".tar");
            var skipped = new List<string>();
            try
            {
                for (var attempt = 0; attempt < 10 && !token.IsCancellationRequested; attempt++)
                {
                    // 重打包：源文件可能已被删除/修改，逐次重建清单
                    var files = new List<KeyValuePair<string, string>>();
                    foreach (var item in pack)
                    {
                        if (File.Exists(item.SourcePath))
                        {
                            files.Add(new KeyValuePair<string, string>(item.SourcePath, item.RelativePath));
                        }
                    }
                    if (files.Count == 0)
                    {
                        break; // 全部源文件已消失：放弃
                    }

                    List<string> writtenNames;
                    try
                    {
                        writtenNames = TarPackWriter.Write(tarPath, files, out skipped);
                    }
                    catch
                    {
                        writtenNames = new List<string>();
                    }
                    if (writtenNames.Count == 0)
                    {
                        break;
                    }

                    var sha = ComputeSha256(tarPath);
                    bool ok;
                    try
                    {
                        ok = await _client.UploadBatchAsync(accountId, tarPath, sha, writtenNames.Count, token).ConfigureAwait(false);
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

                    _throttle.Pace(token);
                }
            }
            finally
            {
                try { if (File.Exists(tarPath)) File.Delete(tarPath); } catch { }
                ProcessMemoryTrimmer.MaybeTrim();
                _throttle.Pace(token);
            }

            // ustar 无法表示的超长单段文件名：改走单文件通道，避免被 checkpoint 误记为已上传
            RouteUnpacked(pack, skipped);
        }

        private void MarkPackUploaded(List<UploadItem> pack, List<string> writtenNames)
        {
            if (_checkpoint == null) return;
            var written = new HashSet<string>(writtenNames, StringComparer.Ordinal);
            foreach (var item in pack)
            {
                if (!written.Contains(item.RelativePath ?? string.Empty)) continue;
                try
                {
                    var info = new FileInfo(item.SourcePath);
                    if (!info.Exists) continue;
                    _checkpoint.MarkUploaded(
                        FileSyncPlanner.GetCheckpointKey(item.AccountId, item.RelativePath),
                        info.Length,
                        info.LastWriteTimeUtc);
                }
                catch
                {
                    // 忽略：checkpoint 失败只影响去重，不影响正确性
                }
            }
        }

        private void RouteUnpacked(List<UploadItem> pack, List<string> skipped)
        {
            if (_singleQueue == null || skipped.Count == 0) return;
            var set = new HashSet<string>(skipped, StringComparer.Ordinal);
            foreach (var item in pack)
            {
                if (!set.Contains(item.RelativePath ?? string.Empty)) continue;
                try
                {
                    if (File.Exists(item.SourcePath)) _singleQueue.Enqueue(item);
                }
                catch
                {
                }
            }
        }

        private static long GetLength(UploadItem item)
        {
            try
            {
                var info = new FileInfo(item.SourcePath);
                return info.Exists ? info.Length : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var bytes = sha.ComputeHash(stream);
                var builder = new System.Text.StringBuilder(bytes.Length * 2);
                foreach (var b in bytes)
                {
                    builder.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
                }
                return builder.ToString();
            }
        }

        public int PendingCount
        {
            get { return _pending.Count + _current.Count; }
        }

        public void Dispose()
        {
            try
            {
                _cancellation.Cancel();
                _pending.CompleteAdding();
                if (_worker != null) _worker.Wait(TimeSpan.FromSeconds(3));
            }
            catch
            {
                // 忽略关闭异常
            }
            _cancellation.Dispose();
            _pending.Dispose();
        }
    }
}
