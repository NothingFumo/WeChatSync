using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace WeChatSync
{
    /// <summary>发现的微信账号。Wxid 为去掉 _hex 机器后缀的稳定标识。</summary>
    public sealed class WeChatAccount
    {
        public string Wxid { get; set; }
        public string DirectoryPath { get; set; }
    }

    /// <summary>
    /// 定位 xwechat_files 根目录并发现账号目录。
    /// 目录名形如 wxid_xxx 或 wxid_xxx_203d（4.x 机器后缀），统一规整为 wxid_xxx。
    /// </summary>
    public static class AccountDiscovery
    {
        private static readonly Regex AccountDirPattern = new Regex(
            "^wxid_[a-z0-9_]+(?:_[a-f0-9]+)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 微信 4.x 机器后缀为 _ 加恰好 4 位 hex（如 _203d）；限制长度避免误剥真实 wxid 后缀
        private static readonly Regex MachineSuffixPattern = new Regex(
            "_[a-f0-9]{4}$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>定位 xwechat_files 根目录：配置路径优先，否则全盘受限 BFS 兜底。</summary>
        public static string FindRoot(string configuredRoot)
        {
            if (!string.IsNullOrWhiteSpace(configuredRoot) && Directory.Exists(configuredRoot))
            {
                return Path.GetFullPath(configuredRoot);
            }

            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (!drive.IsReady) continue;
                    var found = FindDirectoryBfs(drive.RootDirectory.FullName, "xwechat_files", 4);
                    if (found != null)
                    {
                        return found;
                    }
                }
            }
            catch
            {
                // 个别盘不可访问不影响其他盘
            }
            return null;
        }

        /// <summary>扫描根目录下所有账号目录。</summary>
        public static List<WeChatAccount> DiscoverAccounts(string root)
        {
            var accounts = new List<WeChatAccount>();
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                return accounts;
            }

            foreach (var directory in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(directory);
                if (!AccountDirPattern.IsMatch(name))
                {
                    continue;
                }
                accounts.Add(new WeChatAccount
                {
                    Wxid = NormalizeWxid(name),
                    DirectoryPath = directory
                });
            }

            accounts.Sort((a, b) => string.CompareOrdinal(a.Wxid, b.Wxid));
            return accounts;
        }

        /// <summary>wxid_xxx_203d → wxid_xxx（仅当后缀为 hex 机器标识时剥离）。</summary>
        public static string NormalizeWxid(string directoryName)
        {
            var name = directoryName ?? string.Empty;
            if (AccountDirPattern.IsMatch(name))
            {
                return MachineSuffixPattern.Replace(name, string.Empty);
            }
            return name;
        }

        private static string FindDirectoryBfs(string root, string targetName, int maxDepth)
        {
            var pending = new Queue<string>();
            pending.Enqueue(root);

            for (var depth = 0; depth <= maxDepth && pending.Count > 0; depth++)
            {
                var levelCount = pending.Count;
                for (var i = 0; i < levelCount; i++)
                {
                    var current = pending.Dequeue();
                    string[] directories;
                    try
                    {
                        directories = Directory.GetDirectories(current);
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (var directory in directories)
                    {
                                                var name = Path.GetFileName(directory);
                        if (name.Length == 0) continue;

                        // 跳过系统与重解析目录，避免死循环与权限风暴
                        if (IsSkippableDirectory(directory))
                        {
                            continue;
                        }
                        if (string.Equals(name, targetName, StringComparison.OrdinalIgnoreCase))
                        {
                            return directory;
                        }
                        if (depth < maxDepth)
                        {
                            pending.Enqueue(directory);
                        }
                    }
                }
            }
            return null;
        }

                private static bool IsSkippableDirectory(string path)
                {
            var name = Path.GetFileName(path);
            switch (name.ToUpperInvariant())
            {
                case "$RECYCLE.BIN":
                case "SYSTEM VOLUME INFORMATION":
                case "WINDOWS":
                case "PROGRAM FILES":
                case "PROGRAM FILES (X86)":
                case "PROGRAMDATA":
                case "RECOVERY":
                case "PERFLOGS":
                case "MSOCACHE":
                    return true;
            }
                        try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return true;
            }
        }
    }
}
