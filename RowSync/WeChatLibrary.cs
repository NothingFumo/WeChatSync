using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// 微信库定位与 SQL 标识符引用的共享 module：账号目录、session.db 查找、标识符转义。
    /// TriggerDeployer / DatabaseSyncService / DatabaseRowReader 共用这一份实现。
    /// </summary>
    internal static class WeChatLibrary
    {
        /// <summary>在 root 下找到账号目录（root 可为空）。</summary>
        public static string FindAccountDirectory(string root, string wxid)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                return null;
            }
            foreach (var account in AccountDiscovery.DiscoverAccounts(root))
            {
                if (string.Equals(account.Wxid, wxid, StringComparison.OrdinalIgnoreCase))
                {
                    return account.DirectoryPath;
                }
            }
            return null;
        }

        /// <summary>在 db_storage 里递归找 session.db（深度上限 5）。</summary>
        public static string FindSessionDb(string dbStoragePath)
        {
            if (string.IsNullOrWhiteSpace(dbStoragePath) || !Directory.Exists(dbStoragePath))
            {
                return null;
            }
            return FindSessionDb(dbStoragePath, 0);
        }

        private static string FindSessionDb(string directory, int depth)
        {
            if (depth > 5) return null;
            try
            {
                foreach (var file in Directory.GetFiles(directory, "session.db", SearchOption.TopDirectoryOnly))
                {
                    return file;
                }
                              foreach (var childDirectory in Directory.GetDirectories(directory))
                {
                    var found = FindSessionDb(childDirectory, depth + 1);
                    if (!string.IsNullOrWhiteSpace(found)) return found;
                }
            }
            catch
            {
            }
            return null;
        }

        /// <summary>SQL 标识符引用（双引号转义）。</summary>
        public static string QuoteIdentifier(string identifier)
        {
            return "\"" + (identifier ?? string.Empty).Replace("\"", "\"\"") + "\"";
        }
    }
}
