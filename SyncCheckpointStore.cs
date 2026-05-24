using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace WeChatSync
{
    /// <summary>
    /// 记录一次成功上传时文件的可比较状态。只使用长度和 UTC 修改时间，
    /// 避免读取大文件计算哈希带来的 I/O 成本。
    /// </summary>
    public sealed class FileSyncState
    {
        public long Length { get; set; }
        public DateTime LastWriteUtc { get; set; }
    }

    /// <summary>
    /// checkpoint 存储抽象用于判断文件版本是否已经上传，并在上传成功后持久化状态。
    /// </summary>
    public interface ISyncCheckpointStore
    {
        IDictionary<string, FileSyncState> Load();
        void Save(IDictionary<string, FileSyncState> states);
        bool IsUpToDate(string key, FileInfo file);
        void MarkUploaded(string key, FileInfo file);
        void MarkUploaded(string key, FileSyncState state);
    }

    /// <summary>
    /// 简单文本 checkpoint 实现，适合后台程序无外部数据库依赖地恢复上传进度。
    /// </summary>
    public sealed class SyncCheckpointStore : ISyncCheckpointStore
    {
        private readonly string _path;
        private readonly object _lockObj = new object();
        private readonly Dictionary<string, FileSyncState> _states;

        public SyncCheckpointStore(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Checkpoint path is required.", "path");
            }

            _path = path;
            _states = new Dictionary<string, FileSyncState>(Load(), StringComparer.OrdinalIgnoreCase);
        }

        public IDictionary<string, FileSyncState> Load()
        {
            var result = new Dictionary<string, FileSyncState>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(_path)) return result;

            // 文本格式：Length<TAB>LastWriteUtcTicks<TAB>CheckpointKey。坏行直接跳过，避免单行损坏拖垮同步。
            foreach (var line in File.ReadAllLines(_path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split(new[] { '\t' }, 3);
                if (parts.Length != 3) continue;

                long length;
                long ticks;
                if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out length)) continue;
                if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks)) continue;

                result[parts[2]] = new FileSyncState
                {
                    Length = length,
                    LastWriteUtc = new DateTime(ticks, DateTimeKind.Utc)
                };
            }

            return result;
        }

        public void Save(IDictionary<string, FileSyncState> states)
        {
            lock (_lockObj)
            {
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // 固定排序让 checkpoint 文件稳定，便于人工排查和差异比较。
                var lines = states
                    .OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(item => string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}\t{1}\t{2}",
                        item.Value.Length,
                        item.Value.LastWriteUtc.Ticks,
                        item.Key));
                File.WriteAllLines(_path, lines);
            }
        }

        public bool IsUpToDate(string key, FileInfo file)
        {
            if (file == null || !file.Exists) return false;
            lock (_lockObj)
            {
                FileSyncState state;

                // 只有长度和修改时间都一致才视为已同步，覆盖文件内容变化和追加写入两类常见场景。
                return _states.TryGetValue(key, out state)
                       && state.Length == file.Length
                       && state.LastWriteUtc == file.LastWriteTimeUtc;
            }
        }

        public void MarkUploaded(string key, FileInfo file)
        {
            if (file == null || !file.Exists) return;
            MarkUploaded(key, new FileSyncState
            {
                Length = file.Length,
                LastWriteUtc = file.LastWriteTimeUtc
            });
        }

        public void MarkUploaded(string key, FileSyncState state)
        {
            if (state == null) return;
            lock (_lockObj)
            {
                // 每次成功上传后立即落盘，宁可多写一次文件，也不冒程序退出丢进度的风险。
                _states[key] = state;
                Save(_states);
            }
        }
    }
}
