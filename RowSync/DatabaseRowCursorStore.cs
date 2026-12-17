using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// 每表独立持久化的 rowid 游标，重启后继续读新增行。
    /// 格式：rowId\tbase64(accountId/dbRelPath/table)
    /// 已知盲区：SQLite rowid 在删除最大行后可能被重用（rowid 游标跳过重用的行）。
    /// 撤回场景由防撤回触发器归档表兜底（归档表只插入不删，rowid 单调）；
    /// 微信正常不删普通消息行，风险可接受。
    /// </summary>
    internal sealed class DatabaseRowCursorStore
    {
        private readonly object _syncRoot = new object();
        private readonly string _path;
        private Dictionary<string, long> _cursors;

        public DatabaseRowCursorStore(string path)
        {
            _path = path;
            Load();
        }

        public long GetLastRowId(string accountId, string databaseRelativePath, string tableName)
        {
            lock (_syncRoot)
            {
                long value;
                return _cursors.TryGetValue(GetKey(accountId, databaseRelativePath, tableName), out value)
                    ? value
                    : 0;
            }
        }

        /// <summary>上传成功后推进游标（仅服务端确认后调用）。</summary>
        public void Advance(string accountId, string databaseRelativePath, string tableName, long rowId)
        {
            lock (_syncRoot)
            {
                var key = GetKey(accountId, databaseRelativePath, tableName);
                long current;
                if (!_cursors.TryGetValue(key, out current) || rowId > current)
                {
                    _cursors[key] = rowId;
                    Persist();
                }
            }
        }

        /// <summary>库文件创建时间指纹：变化说明客户端删库/重建，需重置该库全部游标。</summary>
        public long GetFingerprint(string accountId, string databaseRelativePath)
        {
            lock (_syncRoot)
            {
                long value;
                return _cursors.TryGetValue(GetKey(accountId, databaseRelativePath, FingerprintTable), out value)
                    ? value
                    : 0;
            }
        }

        public void SetFingerprint(string accountId, string databaseRelativePath, long ticks)
        {
            lock (_syncRoot)
            {
                var key = GetKey(accountId, databaseRelativePath, FingerprintTable);
                long current;
                if (!_cursors.TryGetValue(key, out current) || current != ticks)
                {
                    _cursors[key] = ticks;
                    Persist();
                }
            }
        }

        /// <summary>重置单表游标（水位缩水：客户端删除/清空该表）。</summary>
        public void ResetTable(string accountId, string databaseRelativePath, string tableName)
        {
            lock (_syncRoot)
            {
                if (_cursors.Remove(GetKey(accountId, databaseRelativePath, tableName)))
                {
                    Persist();
                }
            }
        }

        /// <summary>重置整库游标（文件指纹变化：客户端删库重建）。</summary>
        public void ResetDatabase(string accountId, string databaseRelativePath)
        {
            lock (_syncRoot)
            {
                var prefix = (accountId ?? string.Empty) + "/" + (databaseRelativePath ?? string.Empty) + "/";
                var remove = new List<string>();
                foreach (var key in _cursors.Keys)
                {
                    string identity;
                    try
                    {
                        identity = Encoding.UTF8.GetString(Convert.FromBase64String(key));
                    }
                    catch
                    {
                        continue;
                    }
                    if (identity.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        remove.Add(key);
                    }
                }
                if (remove.Count == 0) return;
                foreach (var key in remove)
                {
                    _cursors.Remove(key);
                }
                Persist();
            }
        }

        private const string FingerprintTable = "#fingerprint";

        private static string GetKey(string accountId, string databaseRelativePath, string tableName)
        {
            var identity = (accountId ?? string.Empty) + "/" + (databaseRelativePath ?? string.Empty) + "/" + (tableName ?? string.Empty);
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(identity));
        }

        private void Load()
        {
            var cursors = new Dictionary<string, long>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(_path))
                {
                    _cursors = cursors;
                    return;
                }
                foreach (var line in File.ReadAllLines(_path))
                {
                    if (string.IsNullOrEmpty(line)) continue;
                    var separator = line.IndexOf('\t');
                    if (separator <= 0) continue;
                    long rowId;
                    if (long.TryParse(line.Substring(0, separator), NumberStyles.Integer, CultureInfo.InvariantCulture, out rowId))
                    {
                        cursors[line.Substring(separator + 1)] = rowId;
                    }
                }
            }
            catch
            {
                // 游标损坏时从头开始，行级同步按 rowid 幂等可重放
            }
            _cursors = cursors;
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

                var builder = new StringBuilder(_cursors.Count * 48);
                foreach (var pair in _cursors)
                {
                    builder.Append(pair.Value.ToString(CultureInfo.InvariantCulture));
                    builder.Append('\t');
                    builder.Append(pair.Key);
                    builder.Append('\n');
                }

                // 原子替换：避免 Delete+Move 非原子窗口丢游标
                var tempPath = _path + ".tmp";
                File.WriteAllText(tempPath, builder.ToString());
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
