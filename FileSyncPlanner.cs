using System;
using System.Collections.Generic;
using System.IO;

namespace WeChatSync
{
    /// <summary>
    /// 镜像规划：账号目录内文件转成相对路径上传项（当日优先、历史惰性产出）。
    /// 通道归属与内容分类规则在 AccountLayout；镜像排除/内容类型委托给它。
    /// </summary>

    public static class FileSyncPlanner
    {
        /// <summary>规划单个账号目录的全部镜像文件；当日优先、历史惰性产出，checkpoint 过滤由 upload module 负责。</summary>
        public static IEnumerable<UploadItem> PlanAccountFiles(WeChatAccount account)
        {
            var todayStartUtc = DateTime.Today.ToUniversalTime();
            if (account == null || string.IsNullOrEmpty(account.DirectoryPath) || !Directory.Exists(account.DirectoryPath))
            {
                yield break;
            }

            // 第一遍只产出当日修改文件，避免把历史 backlog 元数据常驻内存。
            foreach (var file in EnumerateFiles(account.DirectoryPath))
            {
                var item = TryCreateUploadItem(account, todayStartUtc, file, true);
                if (item != null) yield return item;
            }

            // 第二遍重新枚举历史文件，按队列水位惰性产出；不保存 14 万条 backlog 路径/对象。
            foreach (var file in EnumerateFiles(account.DirectoryPath))
            {
                var item = TryCreateUploadItem(account, todayStartUtc, file, false);
                if (item != null) yield return item;
            }
        }

        private static UploadItem TryCreateUploadItem(
            WeChatAccount account,
            DateTime todayStartUtc,
            string file,
            bool todayOnly)
        {
            var relativePath = ToForwardSlashes(GetRelativePath(account.DirectoryPath, file));
            if (string.IsNullOrEmpty(relativePath)) return null;
            if (AccountLayout.IsMirrorExcluded(relativePath)) return null;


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

            var isToday = info.LastWriteTimeUtc >= todayStartUtc;
            if (todayOnly != isToday) return null;

            return new UploadItem
            {
                AccountId = account.Wxid,
                SourcePath = file,
                RelativePath = relativePath,
                ContentKind = AccountLayout.InferContentKind(relativePath),
                Length = info.Length,

                LastWriteUtc = info.LastWriteTimeUtc,
            };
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
                        if (AccountLayout.IsMirrorExcluded(leaf + "/"))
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
