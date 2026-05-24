using System;
using System.Collections.Generic;

namespace WeChatSync
{
    /// <summary>
    /// 只保存本次运行内的账号 key 完成状态，避免把原始密钥写入磁盘。
    /// </summary>
    public sealed class AccountKeyStatusStore
    {
        // 多条后台链路会同时回调 key 发现、图片扫描和数据库上传，状态集合必须串行访问。
        private readonly object _lockObj = new object();
        private readonly HashSet<string> _databaseKeyAccounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _invalidDatabaseKeyAccounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _imageKeyAccounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 判断账号是否已经在本次运行中具备可用数据库 key。
        /// </summary>
        public bool HasDatabaseKey(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return false;
            lock (_lockObj)
            {
                return _databaseKeyAccounts.Contains(accountId);
            }
        }

        /// <summary>
        /// 标记账号数据库 key 已完成；返回值用于区分首次完成和重复通知。
        /// </summary>
        public bool MarkDatabaseKey(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return false;
            lock (_lockObj)
            {
                _invalidDatabaseKeyAccounts.Remove(accountId.Trim());
                return _databaseKeyAccounts.Add(accountId.Trim());
            }
        }

        /// <summary>
        /// 判断账号是否存在“已保存但验证失败”的数据库 key。该状态需要用户确认后再重新获取，
        /// 防止后台 Hook 在密码失效时静默重复执行敏感获取流程。
        /// </summary>
        public bool HasInvalidDatabaseKey(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return false;
            lock (_lockObj)
            {
                return _invalidDatabaseKeyAccounts.Contains(accountId);
            }
        }

        /// <summary>
        /// 标记账号本地保存的数据库 key 已失效。这里不保存原始 key，只记录账号状态。
        /// </summary>
        public bool MarkDatabaseKeyInvalid(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return false;
            lock (_lockObj)
            {
                var normalized = accountId.Trim();
                _databaseKeyAccounts.Remove(normalized);
                return _invalidDatabaseKeyAccounts.Add(normalized);
            }
        }

        /// <summary>
        /// 判断账号是否已经完成图片 key 处理。
        /// </summary>
        public bool HasImageKey(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return false;
            lock (_lockObj)
            {
                return _imageKeyAccounts.Contains(accountId);
            }
        }

        /// <summary>
        /// 标记账号图片 key 已完成；只记录账号，不保留原始 AES/XOR key。
        /// </summary>
        public bool MarkImageKey(string accountId)
        {
            if (string.IsNullOrWhiteSpace(accountId)) return false;
            lock (_lockObj)
            {
                return _imageKeyAccounts.Add(accountId.Trim());
            }
        }
    }
}
