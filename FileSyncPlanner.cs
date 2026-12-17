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
        private struct BacklogEntry
        {
            public string SourcePath;
            public string RelativePath;
            public string ContentKind;
            public long Length;
            public DateTime LastWriteUtc;
        }

        /// <summary>规划单个账号目录的全部文件；跳过 checkpoint 已确认的文件；当日优先、历史惰性产出。</summary>
        public static IEnumerable<UploadItem> PlanAccountFiles(
            WeChatAccount account,
            SyncCheckpointStore checkpoint)
        {
            var backlog = new List<BacklogEntry>();
            var todayStartUtc = DateTime.Today.ToUniversalTime();
            if (account == null || string.IsNullOrEmpty(account.DirectoryPath) || !Directory.Exists(account.DirectoryPath))
            {
                yield break;
            }

            foreach (var file in EnumerateFiles(account.DirectoryPath))
            {
                var relativePath = ToForwardSlashes(GetRelativePath(account.DirectoryPath, file));
                if (string.IsNullOrEmpty(relativePath))
                {
                    continue;
                }
                if (IsMirrorExcluded(relativePath))
                {
                    continue;
                }

                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                    if (!info.Exists)
                    {
                        continue; // 枚举期间被删除
                    }
                }
                catch
                {
                    continue;
                }

                // checkpoint 命中（长度与最后修改时间一致）说明已同步，跳过
                if (checkpoint != null
                    && checkpoint.IsUpToDate(GetCheckpointKey(account.Wxid, relativePath), info.Length, info.LastWriteTimeUtc))
                {
                    continue;
                }

                var contentKind = InferContentKind(relativePath);
                if (info.LastWriteTimeUtc >= todayStartUtc)
                {
                    // 当日修改的文件立即产出，尽快进入上传通道
                    yield return new UploadItem
                    {
                        AccountId = account.Wxid,
                        SourcePath = file,
                        RelativePath = relativePath,
                        ContentKind = contentKind,
                        LastWriteUtc = info.LastWriteTimeUtc,
                    };
                }
                else
                {
                    // 仅保留轻量元数据，UploadItem 到消费时再构造，降低全量扫描峰值内存
                    backlog.Add(new BacklogEntry
                    {
                        SourcePath = file,
                        RelativePath = relativePath,
                        ContentKind = contentKind,
                        Length = info.Length,
                        LastWriteUtc = info.LastWriteTimeUtc,
                    });
                }
            }

            foreach (var entry in backlog)
            {
                yield return new UploadItem
                {
                    AccountId = account.Wxid,
                    SourcePath = entry.SourcePath,
                    RelativePath = entry.RelativePath,
                    ContentKind = entry.ContentKind,
                    LastWriteUtc = entry.LastWriteUtc,
                };
            }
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
                foreach (var subdirectory in subdirectories)
                {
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
