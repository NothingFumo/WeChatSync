using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WeChatSync
{
    /// <summary>
    /// 根据账号目录生成待上传文件清单，并用 checkpoint 跳过服务端已确认过的版本。
    /// </summary>
    public sealed class FileSyncPlanner
    {
        public IList<UploadItem> PlanAccountFiles(WeChatAccount account, ISyncCheckpointStore checkpointStore)
        {
            if (account == null) throw new ArgumentNullException("account");
            if (checkpointStore == null) throw new ArgumentNullException("checkpointStore");
            if (string.IsNullOrWhiteSpace(account.DirectoryPath) || !Directory.Exists(account.DirectoryPath))
            {
                return new List<UploadItem>();
            }

            // 全量扫描只负责发现候选文件；是否上传由 checkpoint 的长度和修改时间共同决定。
            return Directory.GetFiles(account.DirectoryPath, "*", SearchOption.AllDirectories)
                .Select(path => CreateUploadItem(account, path))
                .Where(item => item != null)
                .Where(item => !checkpointStore.IsUpToDate(GetCheckpointKey(item), new FileInfo(item.SourcePath)))
                .ToList();
        }

        public UploadItem CreateUploadItem(WeChatAccount account, string filePath)
        {
            if (account == null || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;

            // 服务端不应看到本机绝对路径，因此只上传账号目录内的相对路径。
            var relativePath = GetRelativePath(account.DirectoryPath, filePath);
            if (IsDatabaseOriginalUploadExcluded(relativePath))
            {
                return null;
            }

            return new UploadItem
            {
                AccountId = account.Wxid,
                SourcePath = filePath,
                RelativePath = relativePath,
                ContentKind = InferContentKind(relativePath)
            };
        }

        public static string GetCheckpointKey(UploadItem item)
        {
            // checkpoint key 使用统一的正斜杠，保证 Windows 路径分隔符不会影响跨端比较。
            return (item.AccountId ?? string.Empty) + "/" + (item.RelativePath ?? string.Empty).Replace('\\', '/');
        }

        public static string InferContentKind(string relativePath)
        {
            var lower = (relativePath ?? string.Empty).ToLowerInvariant();

            // 内容类型是服务端归档和后续处理的提示，不阻止未知扩展继续作为普通文件上传。
            if (lower.EndsWith(".dat") || lower.Contains("\\image") || lower.Contains("/image") || lower.Contains("\\msgimg") || lower.Contains("/msgimg"))
            {
                return "media";
            }
            return "file";
        }

        public static bool IsDatabaseOriginalUploadExcluded(string relativePath)
        {
            var normalized = (relativePath ?? string.Empty).Replace('\\', '/').ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(normalized)) return false;

            // 数据库原始文件不再走 /api/sync/files。db_storage 下的 DB/WAL/JOURNAL/SHM
            // 只作为行级同步触发源，避免服务端保存未解析的数据库二进制副本。
            return normalized.EndsWith(".db")
                   || normalized.EndsWith(".sqlite")
                   || normalized.EndsWith(".db-wal")
                   || normalized.EndsWith(".sqlite-wal")
                   || normalized.EndsWith(".db-journal")
                   || normalized.EndsWith(".sqlite-journal")
                   || normalized.EndsWith(".db-shm")
                   || normalized.EndsWith(".sqlite-shm");
        }

        public static bool IsUnderDbStorage(string relativePath)
        {
            var normalized = (relativePath ?? string.Empty).Replace('\\', '/');
            return normalized.StartsWith("db_storage/", StringComparison.OrdinalIgnoreCase)
                   || normalized.IndexOf("/db_storage/", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsDatabaseSyncCandidate(string relativePath)
        {
            if (!IsUnderDbStorage(relativePath)) return false;

            // WAL/JOURNAL 变化代表主数据库有未合并写入，也要触发行级同步。
            var lower = (relativePath ?? string.Empty).Replace('\\', '/').ToLowerInvariant();
            return lower.EndsWith(".db")
                   || lower.EndsWith(".sqlite")
                   || lower.EndsWith(".db-wal")
                   || lower.EndsWith(".sqlite-wal")
                   || lower.EndsWith(".db-journal")
                   || lower.EndsWith(".sqlite-journal")
                   || lower.EndsWith(".db-shm")
                   || lower.EndsWith(".sqlite-shm");
        }

        public static string GetPrimaryDatabaseRelativePath(string relativePath)
        {
            var normalized = (relativePath ?? string.Empty).Replace('\\', '/');
            var lower = normalized.ToLowerInvariant();

            // 同步协议以主数据库路径为维度，附属日志文件只作为变化触发源。
            if (lower.EndsWith(".db-wal") || lower.EndsWith(".db-shm"))
            {
                return normalized.Substring(0, normalized.Length - 4);
            }
            if (lower.EndsWith(".sqlite-wal") || lower.EndsWith(".sqlite-shm"))
            {
                return normalized.Substring(0, normalized.Length - 4);
            }
            if (lower.EndsWith(".db-journal"))
            {
                return normalized.Substring(0, normalized.Length - 8);
            }
            if (lower.EndsWith(".sqlite-journal"))
            {
                return normalized.Substring(0, normalized.Length - 8);
            }

            return normalized;
        }

        public static string GetRelativePath(string rootPath, string fullPath)
        {
            var root = Path.GetFullPath(rootPath);
            if (!root.EndsWith(Path.DirectorySeparatorChar.ToString()))
            {
                root += Path.DirectorySeparatorChar;
            }

            var full = Path.GetFullPath(fullPath);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetFileName(fullPath);
            }

            return full.Substring(root.Length);
        }
    }
}
