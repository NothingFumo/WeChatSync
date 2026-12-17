using System;
using System.Collections.Generic;
using System.IO;

namespace WeChatSync
{
    /// <summary>
    /// 全量镜像规划：账号目录内文件转成相对路径上传项。
    /// 排除 db_storage（数据库仅走行级同步）与 cache（可再生缓存），
    /// 其余原样镜像——服务器目录结构与源一致。
    /// </summary>
    public static class FileSyncPlanner
    {
        /// <summary>规划单个账号目录的全部文件；跳过 checkpoint 已确认的文件；当日优先、历史惰性产出。</summary>
        public static IEnumerable<UploadItem> PlanAccountFiles(
            WeChatAccount account,
            SyncCheckpointStore checkpoint)
        {
            var todayStartUtc = DateTime.Today.ToUniversalTime();
            if (account == null || string.IsNullOrEmpty(account.DirectoryPath) || !Directory.Exists(account.DirectoryPath))
            {
                yield break;
            }

            // 第一遍只产出当日修改文件，避免把历史 backlog 元数据常驻内存。
            foreach (var file in EnumerateFiles(account.DirectoryPath))
            {
                var item = TryCreateUploadItem(account, checkpoint, todayStartUtc, file, true);
                if (item != null) yield return item;
            }

            // 第二遍重新枚举历史文件，按队列水位惰性产出；不保存 14 万条 backlog 路径/对象。
            foreach (var file in EnumerateFiles(account.DirectoryPath))
            {
                var item = TryCreateUploadItem(account, checkpoint, todayStartUtc, file, false);
                if (item != null) yield return item;
            }
        }

        private static UploadItem TryCreateUploadItem(
            WeChatAccount account,
            SyncCheckpointStore checkpoint,
            DateTime todayStartUtc,
            string file,
            bool todayOnly)
        {
            var relativePath = ToForwardSlashes(GetRelativePath(account.DirectoryPath, file));
            if (string.IsNullOrEmpty(relativePath)) return null;
            if (IsMirrorExcluded(relativePath)) return null;

            FileInfo info;
            try
            {
                info = new FileInfo(file);
                if (!info.Exists) return null; // 枚举期间被删除
            }
            catch
            {
                return null;
            }

            // checkpoint 命中（长度与最后修改时间一致）说明已同步，跳过
            if (checkpoint != null
                && checkpoint.IsUpToDate(GetCheckpointKey(account.Wxid, relativePath), info.Length, info.LastWriteTimeUtc))
            {
                return null;
            }

            var isToday = info.LastWriteTimeUtc >= todayStartUtc;
            if (todayOnly != isToday) return null;

            return new UploadItem
            {
                AccountId = account.Wxid,
                SourcePath = file,
                RelativePath = relativePath,
                ContentKind = InferContentKind(relativePath),
                LastWriteUtc = info.LastWriteTimeUtc,
            };
        }

        /// <summary>上传通道分类:小文件批包 / 中等单体 / 大文件分片。</summary>
        public enum UploadClass
        {
            Batch,
            Single,
            Chunked
        }

        /// <summary>按文件大小选择上传通道。</summary>
        public static UploadClass ClassifyUpload(long size, long smallThreshold, long chunkThreshold)
        {
            if (smallThreshold > 0 && size < smallThreshold) return UploadClass.Batch;
            if (chunkThreshold > 0 && size > chunkThreshold) return UploadClass.Chunked;
            return UploadClass.Single;
        }

        /// <summary>file | media | key 内容类型推断。</summary>
        public static string InferContentKind(string relativePath)
        {
            var normalized = (relativePath ?? string.Empty).Replace('\\', '/').ToLowerInvariant();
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

        /// <summary>checkpoint 键：账号 + 正斜杠相对路径。</summary>
        public static string GetCheckpointKey(string accountId, string relativePath)
        {
            return accountId + "/" + (relativePath ?? string.Empty).Replace('\\', '/');
        }

        /// <summary>
        /// 镜像排除：db_storage（数据库内容由行级同步承担）、cache（可再生）。
        /// db-shm/db-wal 不镜像不处理；文件事件仍用于触发数据库行级同步。
        /// </summary>
        public static bool IsMirrorExcluded(string relativePath)
        {
            var normalized = (relativePath ?? string.Empty).Replace('\\', '/').ToLowerInvariant();
            return normalized.StartsWith("db_storage/", StringComparison.Ordinal)
                   || normalized.StartsWith("cache/", StringComparison.Ordinal);
        }

        /// <summary>db_storage 下的数据库文件（.db 及其 WAL/SHM/JOURNAL 旁车）。</summary>
        public static bool IsDatabaseSyncCandidate(string relativePath)
        {
            var normalized = (relativePath ?? string.Empty).Replace('\\', '/').ToLowerInvariant();
            if (!normalized.StartsWith("db_storage/", StringComparison.Ordinal))
            {
                return false;
            }
            return IsDatabaseFileName(normalized);
        }

        /// <summary>WAL/SHM/JOURNAL 归并到主库相对路径。</summary>
        public static string GetPrimaryDatabaseRelativePath(string relativePath)
        {
            var normalized = (relativePath ?? string.Empty).Replace('\\', '/');
            foreach (var suffix in DatabaseFileSuffixes)
            {
                if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return normalized.Substring(0, normalized.Length - suffix.Length);
                }
            }
            return normalized;
        }

        private static readonly string[] DatabaseFileSuffixes =
        {
            "-wal", "-shm", "-journal"
        };

        private static bool IsDatabaseFileName(string normalizedPath)
        {
            var fileName = Path.GetFileName(normalizedPath).ToLowerInvariant();
            if (fileName.EndsWith(".db", StringComparison.Ordinal)
                || fileName.EndsWith(".kvdb", StringComparison.Ordinal))
            {
                return true;
            }
            foreach (var suffix in DatabaseFileSuffixes)
            {
                // WAL/SHM/JOURNAL 边车实际命名：message_0.db-wal（-wal 在 .db 之后）
                if (fileName.EndsWith(".db" + suffix, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static IEnumerable<string> EnumerateFiles(string root)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var directory = stack.Pop();
                string[] files;
                try
                {
                    files = Directory.GetFiles(directory);
                }
                catch
                {
                    continue;
                }
                foreach (var file in files)
                {
                    yield return file;
                }

                string[] subdirectories;
                try
                {
                    subdirectories = Directory.GetDirectories(directory);
                }
                catch
                {
                    continue;
                }
                var rootFull = Path.GetFullPath(root).TrimEnd('\\', '/');
                foreach (var subdirectory in subdirectories)
                {
                    // 仅排除账号根下的 db_storage/cache；不误伤媒体目录里同名的子目录
                    var parent = Path.GetDirectoryName(Path.GetFullPath(subdirectory));
                    if (parent != null
                        && string.Equals(parent.TrimEnd('\\', '/'), rootFull, StringComparison.OrdinalIgnoreCase))
                    {
                        var leaf = Path.GetFileName(subdirectory);
                        if (string.Equals(leaf, "db_storage", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(leaf, "cache", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }
                    stack.Push(subdirectory);
                }
            }
        }

        private static string GetRelativePath(string root, string path)
        {
            var fullRoot = root.TrimEnd('\\', '/') + "\\";
            var fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                return fullPath.Substring(fullRoot.Length);
            }
            return null;
        }

        private static string ToForwardSlashes(string path)
        {
            return path == null ? null : path.Replace('\\', '/');
        }
    }
}
