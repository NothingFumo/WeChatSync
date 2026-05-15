using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync
{
    /// <summary>
    /// 单线程消费的上传队列。生产侧来自全量扫描和 FileSystemWatcher，
    /// _knownItems 用于合并短时间内的重复事件，失败项会重新入队等待重试。
    /// </summary>
    public sealed class UploadQueue
    {
        private readonly Queue<UploadItem> _queue = new Queue<UploadItem>();
        private readonly HashSet<string> _knownItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _lockObj = new object();
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly IUploadClient _uploadClient;
        private readonly TimeSpan _retryDelay;

        public UploadQueue(IUploadClient uploadClient, TimeSpan retryDelay)
        {
            if (uploadClient == null) throw new ArgumentNullException("uploadClient");
            _uploadClient = uploadClient;
            _retryDelay = retryDelay;
        }

        public int Count
        {
            get
            {
                // Count 仅用于测试和状态观察，仍通过锁读取避免看到队列修改中的瞬时状态。
                lock (_lockObj) return _queue.Count;
            }
        }

        public bool Enqueue(UploadItem item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.SourcePath)) return false;
            var key = BuildKey(item);
            lock (_lockObj)
            {
                // 文件系统事件可能对同一文件连续触发 Created/Changed/Renamed；队列内只保留一份。
                if (_knownItems.Contains(key)) return false;
                _knownItems.Add(key);
                _queue.Enqueue(item);
            }

            _signal.Set();
            return true;
        }

        public Task StartAsync(Action<UploadItem> onUploaded, CancellationToken cancellationToken)
        {
            return Task.Run(async () =>
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    UploadItem item = null;
                    lock (_lockObj)
                    {
                        if (_queue.Count > 0)
                        {
                            item = _queue.Dequeue();
                        }
                    }

                    if (item == null)
                    {
                        // AutoResetEvent 避免空队列时忙等，超时兜底让取消信号能被周期性检查。
                        _signal.WaitOne(TimeSpan.FromSeconds(1));
                        continue;
                    }

                    var key = BuildKey(item);
                    try
                    {
                        if (await _uploadClient.UploadAsync(item, cancellationToken).ConfigureAwait(false))
                        {

                            // 成功后移除去重标记；同一文件后续如果再次变化，可以重新进入队列。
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

        private void Requeue(UploadItem item, string key)
        {
            lock (_lockObj)
            {
                // 失败项保持 known 状态并放回队尾，防止重试等待期间被重复事件刷爆队列。
                _knownItems.Add(key);
                _queue.Enqueue(item);
            }
            _signal.Set();
        }

        private static string BuildKey(UploadItem item)
        {
            return string.Join("|", item.AccountId ?? string.Empty, item.RelativePath ?? string.Empty, item.SourcePath ?? string.Empty);
        }
    }
}
