using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync
{
    /// <summary>
    /// 并发上传队列：同路径去重合并（同目录突发只保留最新），
    /// 上传成功后回调推进 checkpoint，失败按重试间隔无限重试。
    /// 大量小文件场景：并发上限由配置控制，突发文件按路径去重后由
    /// 固定数量 worker 消化，避免连接数与磁盘压力失控。
    /// </summary>
    public sealed class UploadQueue : IDisposable
    {
        private readonly IUploadClient _client;
        private readonly SyncCheckpointStore _checkpoint;
        private readonly int _concurrency;
        private readonly TimeSpan _retryDelay;
        private readonly BlockingCollection<UploadItem> _pending = new BlockingCollection<UploadItem>();
        private readonly object _syncRoot = new object();
        private readonly Dictionary<string, UploadItem> _known = new Dictionary<string, UploadItem>(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly List<Task> _workers = new List<Task>();
        private readonly ManualResetEventSlim _pause = new ManualResetEventSlim(true);

        public void SetPaused(bool paused)
        {
            if (paused) _pause.Reset(); else _pause.Set();
        }

        public UploadQueue(IUploadClient client, SyncCheckpointStore checkpoint, int concurrency, TimeSpan retryDelay)
        {
            _client = client;
            _checkpoint = checkpoint;
            _concurrency = Math.Max(1, concurrency);
            _retryDelay = retryDelay;
        }

        /// <summary>入队；同账号同相对路径的待处理项被替换为最新状态。</summary>
        public void Enqueue(UploadItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.SourcePath) || string.IsNullOrEmpty(item.RelativePath))
            {
                return;
            }

            var key = GetKey(item);
            lock (_syncRoot)
            {
                UploadItem existing;
                if (_known.TryGetValue(key, out existing))
                {
                    _known[key] = item; // 突发合并：以最新文件状态为准
                }
                else
                {
                    _known[key] = item;
                    _pending.Add(item);
                }
            }
        }

        public void Start()
        {
            for (var i = 0; i < _concurrency; i++)
            {
                _workers.Add(Task.Run(() => WorkerLoop()));
            }

        }

        private async Task WorkerLoop()
        {
            var token = _cancellation.Token;
            foreach (var item in _pending.GetConsumingEnumerable(token))
            {
                _pause.Wait(token);
                var consecutiveFailures = 0;
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        if (await _client.UploadAsync(item, token).ConfigureAwait(false))
                        {
                            // 仅服务端确认（2xx）后推进 checkpoint
                            if (_checkpoint != null && item.UploadedLength >= 0)
                            {
                                _checkpoint.MarkUploaded(
                                    FileSyncPlanner.GetCheckpointKey(item.AccountId, item.RelativePath),
                                    item.UploadedLength,
                                    item.UploadedLastWriteUtc);
                            }
                            RemoveKnown(item);
                            break;
                        }
                    }
                    catch (Exception)
                    {
                        // 网络/超时类异常：可重试
                    }

                    // 不可重试：源文件已删除（微信清理/撤回附件）→ 放弃该项，避免僵尸重试占死 worker
                    if (!File.Exists(item.SourcePath))
                    {
                        RemoveKnown(item);
                        break;
                    }

                    // 连续失败上限：超过 10 次放弃（避免服务端永久 4xx/5xx 占死 worker）
                    consecutiveFailures++;
                    if (consecutiveFailures >= 10)
                    {
                        RemoveKnown(item);
                        break;
                    }

                    try
                    {
                        await Task.Delay(_retryDelay, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }

        private void RemoveKnown(UploadItem item)
        {
            lock (_syncRoot)
            {
                var key = GetKey(item);
                UploadItem current;
                // 在途替换竞态：Enqueue 已用新实例替换 _known 时，先前上传完成不得移除新引用
                if (_known.TryGetValue(key, out current) && ReferenceEquals(current, item))
                {
                    _known.Remove(key);
                }
            }
        }

        private static string GetKey(UploadItem item)
        {
            return item.AccountId + "|" + (item.RelativePath ?? string.Empty).Replace('\\', '/');
        }

        public int PendingCount
        {
            get { return _pending.Count; }
        }

        public void Dispose()
        {
            _cancellation.Cancel();
            try
            {
                Task.WaitAll(_workers.ToArray(), TimeSpan.FromSeconds(5));
            }
            catch
            {
                // 取消时 worker 可能抛出
            }
            _pending.Dispose();
            _cancellation.Dispose();
        }
    }
}
