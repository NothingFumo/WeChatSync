using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace WeChatSync
{
    /// <summary>
    /// 文件同步 checkpoint：Length + LastWriteTimeUtc 双因子，仅在上传成功（2xx）后推进。
    /// 持久化格式：Length\tLastWriteUtcTicks\tCheckpointKey（每行一个文件）。
    ///
    /// 落盘策略：变更累积 100 次立即写，或每 10s 定时刷一次，Dispose 时再刷一次。
    /// 原实现只有"满 100 次"一条路径——同步节奏慢（历史 backlog 每 20 个文件停 200ms）
    /// 时可能几十分钟不落盘，进程被杀就丢掉整段进度，下次启动全量重扫重传。
    /// </summary>
    internal sealed class SyncCheckpointStore : IDisposable
    {
        private readonly object _syncRoot = new object();
        private readonly string _path;
        private Dictionary<string, CheckpointEntry> _entries;
        private int _dirtyCount;
        private readonly System.Threading.Timer _flushTimer;
        private bool _disposed;

        private sealed class CheckpointEntry
        {
            public long Length;
            public long LastWriteUtcTicks;
        }

        public SyncCheckpointStore(string path)
        {
            _path = path;
            Load();
            // 每 10s 兜底刷盘；仅在有待写变更时真正落盘
            _flushTimer = new System.Threading.Timer(_ => FlushIfDirty(), null,
                TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        }

        private void FlushIfDirty()
        {
            lock (_syncRoot)
            {
                if (_disposed || _dirtyCount == 0) return;
                _dirtyCount = 0;
                Persist();
            }
        }

        public void Dispose()
        {
            lock (_syncRoot)
            {
                if (_disposed) return;
                _disposed = true;
                try { _flushTimer.Dispose(); } catch { }
                if (_dirtyCount > 0)
                {
                    _dirtyCount = 0;
                    Persist();
                }
            }
        }

        public bool IsUpToDate(string key, long length, DateTime lastWriteUtc)
        {
            lock (_syncRoot)
            {
                CheckpointEntry entry;
                return _entries.TryGetValue(key, out entry)
                       && entry.Length == length
                       && entry.LastWriteUtcTicks == lastWriteUtc.Ticks;
            }
        }

        /// <summary>服务端确认成功后推进 checkpoint。</summary>
        public void MarkUploaded(string key, long length, DateTime lastWriteUtc)
        {
            lock (_syncRoot)
            {
                _entries[key] = new CheckpointEntry
                {
                    Length = length,
                    LastWriteUtcTicks = lastWriteUtc.Ticks
                };
                // 批量落盘：变更累积 100 次或 10s 定时（避免每文件全量重写）
                _dirtyCount++;
                if (_dirtyCount >= 500)
                {
                    _dirtyCount = 0;
                    Persist();
                }
            }
        }

        private void Load()
        {
            var entries = new Dictionary<string, CheckpointEntry>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(_path))
                {
                    _entries = entries;
                    return;
                }
                using (var reader = new StreamReader(_path, Encoding.UTF8, true, 8192))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                    if (string.IsNullOrEmpty(line)) continue;
                    var parts = line.Split('\t');
                    if (parts.Length != 3) continue;
                    long length;
                    long ticks;
                    if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out length)
                        || !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks))
                    {
                        continue;
                    }
                        entries[parts[2]] = new CheckpointEntry { Length = length, LastWriteUtcTicks = ticks };
                    }
                }
            }
            catch
            {
                // checkpoint 损坏时从空开始，全量重扫兜底
            }
            _entries = entries;
        }

        private void Persist()
        {
            try
            {
                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // 流式写入：不再把 143k 行 checkpoint 拼成 ~20MB 字符串与 UTF-8 副本，消除刷新时的内存尖峰
                var tempPath = _path + ".tmp";
                using (var writer = new StreamWriter(tempPath, false, new UTF8Encoding(false), 8192))
                {
                    foreach (var pair in _entries)
                    {
                        writer.Write(pair.Value.Length.ToString(CultureInfo.InvariantCulture));
                        writer.Write('\t');
                        writer.Write(pair.Value.LastWriteUtcTicks.ToString(CultureInfo.InvariantCulture));
                        writer.Write('\t');
                        writer.Write(pair.Key);
                        writer.Write('\n');
                    }
                }
                if (File.Exists(_path))
                {
                    File.Replace(tempPath, _path, null);
                }
                else
                {
                    File.Move(tempPath, _path);
                }
            }
            catch (Exception)
            {

            }
        }
    }
}
