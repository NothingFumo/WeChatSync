using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace WeChatSync
{
    /// <summary>
    /// 表示一个可同步的微信账号目录。同步链路后续会用 Wxid 作为服务端归档维度，
    /// DirectoryPath 则保留本机真实目录，方便扫描文件与建立实时监听。
    /// </summary>
    public sealed class WeChatAccount
    {
        public string Wxid { get; set; }
        public string DirectoryPath { get; set; }
    }

    /// <summary>
    /// 账号发现接口用于隔离文件系统枚举，测试可以替换为固定账号集合。
    /// </summary>
    public interface IAccountDiscoveryService
    {
        IList<WeChatAccount> DiscoverAccounts(string rootPath);
    }

    /// <summary>
    /// 从微信数据根目录中识别账号目录，只接受 wxid_* 形态，避免把公共缓存、
    /// 小程序目录或备份目录误当作用户账号同步。
    /// </summary>
    public sealed class AccountDiscoveryService : IAccountDiscoveryService
    {
        // 部分微信目录会在 wxid 后追加一段十六进制后缀；识别时接受后缀，归档时再裁掉。
        private static readonly Regex AccountDirectoryPattern =
            new Regex(@"^wxid_[a-z0-9_]+(?:_[a-f0-9]+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private const string NewWeChatRootDirectoryName = "xwechat_files";

        public IList<WeChatAccount> DiscoverAccounts(string rootPath)
        {
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                return new List<WeChatAccount>();
            }

            if (Directory.Exists(rootPath))
            {
                return DiscoverAccountsInRoot(rootPath);
            }

            // 默认新版目录不存在时，按盘符搜索 xwechat_files\wxid_* 形态的账号目录。
            return DiscoverAccountsFromAllDrives();
        }

        private static IList<WeChatAccount> DiscoverAccountsInRoot(string rootPath)
        {
            return Directory.GetDirectories(rootPath)
                .Where(IsAccountDirectory)
                .Select(path => new WeChatAccount
                {
                    Wxid = ExtractWxid(Path.GetFileName(path)),
                    DirectoryPath = Path.GetFullPath(path)
                })
                .OrderBy(item => item.Wxid, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static IList<WeChatAccount> DiscoverAccountsFromAllDrives()
        {
            var accounts = new Dictionary<string, WeChatAccount>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in GetDriveRoots())
            {
                // 只有配置路径不存在时才做盘符搜索；正常路径下避免扫描整盘带来的启动延迟。
                foreach (var xwechatRoot in FindXWeChatRoots(root))
                {
                    foreach (var account in DiscoverAccountsInRoot(xwechatRoot))
                    {
                        var key = account.DirectoryPath;
                        if (!accounts.ContainsKey(key))
                        {
                            accounts[key] = account;
                        }
                    }
                }
            }

            return accounts.Values
                .OrderBy(item => item.Wxid, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.DirectoryPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static IEnumerable<string> GetDriveRoots()
        {
            try
            {
                return DriveInfo.GetDrives()
                    .Where(drive => drive.IsReady)
                    .Select(drive => drive.RootDirectory.FullName)
                    .ToList();
            }
            catch
            {
                return new List<string>();
            }
        }

        private static IEnumerable<string> FindXWeChatRoots(string startDirectory)
        {
            var results = new List<string>();
            if (string.IsNullOrWhiteSpace(startDirectory) || !Directory.Exists(startDirectory))
            {
                return results;
            }

            var pending = new Stack<string>();
            pending.Push(startDirectory);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                DirectoryInfo currentInfo;
                try
                {
                    currentInfo = new DirectoryInfo(current);
                }
                catch
                {
                    continue;
                }

                if (string.Equals(currentInfo.Name, NewWeChatRootDirectoryName, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(currentInfo.FullName);
                    continue;
                }

                DirectoryInfo[] children;
                try
                {
                    children = currentInfo.GetDirectories();
                }
                catch
                {
                    continue;
                }

                foreach (var child in children)
                {
                    // 跳过重解析点和系统目录，防止递归进入符号链接循环或巨大系统路径。
                    if ((child.Attributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint) continue;
                    if (IsSkippedSearchDirectory(child.Name)) continue;
                    pending.Push(child.FullName);
                }
            }

            return results;
        }

        private static bool IsSkippedSearchDirectory(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            var lower = name.ToLowerInvariant();
            return lower == "$recycle.bin"
                   || lower == "system volume information"
                   || lower == "windows"
                   || lower == "program files"
                   || lower == "program files (x86)";
        }

        public static bool IsAccountDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath)) return false;
            var name = Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(name)) return false;
            return AccountDirectoryPattern.IsMatch(name);
        }

        public static string ExtractWxid(string directoryName)
        {
            if (string.IsNullOrWhiteSpace(directoryName)) return string.Empty;

            // 上传侧只需要稳定的 wxid 主体；去掉尾部机器相关后缀可减少同一账号的重复归档。
            var match = Regex.Match(directoryName, @"^(wxid_[a-z0-9_]+?)(?:_[a-f0-9]+)?$", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : directoryName;
        }
    }
}
