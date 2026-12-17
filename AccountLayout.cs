using System;
using System.Collections.Generic;
using System.IO;

namespace WeChatSync
{
    /// <summary>账号目录中的数据库文件（主库相对路径、绝对路径、是否消息主库）。</summary>
    internal sealed class AccountDatabaseFile
    {
        public string RelativePath { get; private set; }
        public string SourcePath { get; private set; }
        public bool IsMessageDatabase { get; private set; }

        internal AccountDatabaseFile(string relativePath, string sourcePath, bool isMessageDatabase)
        {
            RelativePath = relativePath;
            SourcePath = sourcePath;
            IsMessageDatabase = isMessageDatabase;
        }
    }

    /// <summary>
    /// 账号目录布局 module：唯一拥有“账号目录下什么路径是镜像、数据库、cache、message 库”
    /// 以及 WAL/SHM/JOURNAL 边车归并到主库的规则。FileSyncPlanner、FileMirrorService、
    /// DatabaseSyncService、TriggerDeployer 与 AppServices 共用这一份实现。
    /// </summary>
    internal static class AccountLayout
    {
        public const string ContactDatabaseRelativePath = "db_storage/contact/contact.db";
        public const string SessionDatabaseRelativePath = "db_storage/session/session.db";
        public const string SnsDatabaseRelativePath = "db_storage/sns/sns.db";

        private const string DbStoragePrefix = "db_storage/";
        private const string CachePrefix = "cache/";
        private const string MessagePrefix = "db_storage/message/";

        private static readonly string[] SidecarSuffixes = { "-wal", "-shm", "-journal" };

        public static string NormalizeRelative(string relativePath)
        {
            return (relativePath ?? string.Empty).Replace('\\', '/');
        }

        /// <summary>镜像排除：db_storage（数据库内容由行级同步承担）与 cache（可再生）。</summary>
        public static bool IsMirrorExcluded(string relativePath)
        {
            var normalized = NormalizeRelative(relativePath).ToLowerInvariant();
            return normalized.StartsWith(DbStoragePrefix, StringComparison.Ordinal)
                   || normalized.StartsWith(CachePrefix, StringComparison.Ordinal);
        }

        /// <summary>file | media | key 内容类型推断。</summary>
        public static string InferContentKind(string relativePath)
        {
            var normalized = NormalizeRelative(relativePath).ToLowerInvariant();
            if (normalized.StartsWith("keys/", StringComparison.Ordinal))
            {
                return "key";
            }
            if (normalized.EndsWith(".dat", StringComparison.Ordinal)
                || normalized.Contains("/image/")
                || normalized.Contains("/msgimg/"))
            {
                return "media";
            }
            return "file";
        }

        /// <summary>db_storage 下的数据库文件（.db/.kvdb 及其 WAL/SHM/JOURNAL 边车）。</summary>
        public static bool IsDatabaseSyncCandidate(string relativePath)
        {
            var normalized = NormalizeRelative(relativePath).ToLowerInvariant();
            if (!normalized.StartsWith(DbStoragePrefix, StringComparison.Ordinal))
            {
                return false;
            }
            return IsDatabaseFileName(normalized);
        }

        /// <summary>WAL/SHM/JOURNAL 边车归并到主库相对路径。</summary>
        public static string PrimaryPath(string relativePath)
        {
            var normalized = NormalizeRelative(relativePath);
            foreach (var suffix in SidecarSuffixes)
            {
                if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return normalized.Substring(0, normalized.Length - suffix.Length);
                }
            }
            return normalized;
        }

        /// <summary>
        /// message 主库判定：db_storage/message/ 下的主库文件；FTS 库（文件名含 fts）与边车不算。
        /// </summary>
        public static bool IsMessageDatabase(string relativePath)
        {
            var normalized = NormalizeRelative(relativePath);
            if (!string.Equals(PrimaryPath(normalized), normalized, StringComparison.Ordinal))
            {
                return false;
            }
            if (!normalized.StartsWith(MessagePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            var rest = normalized.Substring(MessagePrefix.Length);
            if (rest.IndexOf('/') >= 0 || !IsDatabaseFileName(rest))
            {
                return false;
            }
            return rest.IndexOf("fts", StringComparison.OrdinalIgnoreCase) < 0;
        }

        /// <summary>把一次文件事件（可能是边车）归并成主库记录。</summary>
        public static AccountDatabaseFile ResolveDatabaseFile(string relativePath, string sourcePath)
        {
            var primaryRelative = PrimaryPath(relativePath);
            var primarySource = PrimarySourcePath(sourcePath, primaryRelative);
            return new AccountDatabaseFile(primaryRelative, primarySource, IsMessageDatabase(primaryRelative));
        }

        public static string PrimarySourcePath(string sourcePath, string primaryRelativePath)
        {
            var directory = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(directory))
            {
                return sourcePath;
            }
            return Path.Combine(directory, Path.GetFileName(primaryRelativePath));
        }

        public static string ResolveDatabasePath(string accountDirectory, string relativePath)
        {
            return Path.Combine(accountDirectory, NormalizeRelative(relativePath).Replace('/', '\\'));
        }

        public static string MessageDatabaseDirectory(string accountDirectory)
        {
            return Path.Combine(accountDirectory, "db_storage", "message");
        }

        public static bool HasMessageDatabaseDirectory(string accountDirectory)
        {
            return Directory.Exists(MessageDatabaseDirectory(accountDirectory));
        }

        public static string SnsDatabasePath(string accountDirectory)
        {
            return ResolveDatabasePath(accountDirectory, SnsDatabaseRelativePath);
        }

        /// <summary>db_storage 下全部主库文件（边车跳过），按相对路径排序。</summary>
        public static IEnumerable<AccountDatabaseFile> Databases(string accountDirectory)
        {
            var dbStorage = Path.Combine(accountDirectory, "db_storage");
            if (!Directory.Exists(dbStorage))
            {
                yield break;
            }
            string[] files;
            try
            {
                files = Directory.GetFiles(dbStorage, "*", SearchOption.AllDirectories);
            }
            catch
            {
                yield break;
            }
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            var prefix = Path.GetFullPath(dbStorage).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            foreach (var file in files)
            {
                string full;
                try
                {
                    full = Path.GetFullPath(file);
                }
                catch
                {
                    continue;
                }
                if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var relative = DbStoragePrefix + full.Substring(prefix.Length).Replace('\\', '/');
                if (!string.Equals(PrimaryPath(relative), relative, StringComparison.Ordinal))
                {
                    continue; // 边车不单独通知
                }
                if (!IsDatabaseSyncCandidate(relative))
                {
                    continue;
                }
                yield return new AccountDatabaseFile(relative, full, IsMessageDatabase(relative));
            }
        }

        /// <summary>
        /// db_storage/message 下的消息主库（顶层 .db；排除 FTS 库与边车），按相对路径排序。
        /// </summary>
        public static IEnumerable<AccountDatabaseFile> MessageDatabases(string accountDirectory)
        {
            var messageDir = MessageDatabaseDirectory(accountDirectory);
            if (!Directory.Exists(messageDir))
            {
                yield break;
            }
            string[] files;
            try
            {
                files = Directory.GetFiles(messageDir, "*.db", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                yield break;
            }
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                var relative = MessagePrefix + Path.GetFileName(file);
                if (!IsMessageDatabase(relative))
                {
                    continue;
                }
                yield return new AccountDatabaseFile(relative, file, true);
            }
        }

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

        /// <summary>在账号目录的 db_storage 里递归找 session.db（深度上限 5）。</summary>
        public static string FindSessionDb(string accountDirectory)
        {
            if (string.IsNullOrWhiteSpace(accountDirectory))
            {
                return null;
            }
            var dbStoragePath = Path.Combine(accountDirectory, "db_storage");
            if (!Directory.Exists(dbStoragePath))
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

        private static bool IsDatabaseFileName(string normalizedPath)
        {
            var fileName = Path.GetFileName(normalizedPath).ToLowerInvariant();
            if (fileName.EndsWith(".db", StringComparison.Ordinal)
                || fileName.EndsWith(".kvdb", StringComparison.Ordinal))
            {
                return true;
            }
            foreach (var suffix in SidecarSuffixes)
            {
                // WAL/SHM/JOURNAL 边车实际命名：message_0.db-wal（-wal 在 .db 之后）
                if (fileName.EndsWith(".db" + suffix, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
