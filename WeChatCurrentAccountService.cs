using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace WeChatSync
{
    /// <summary>
    /// 从微信全局配置中解析出的当前账号上下文。DirectoryPath 是后续扫描和 WCDB 打开的落点。
    /// </summary>
    public sealed class WeChatCurrentAccountInfo
    {
        public string Wxid { get; set; }
        public string Nickname { get; set; }
        public string AvatarUrl { get; set; }
        public string DataRootPath { get; set; }
        public string DirectoryPath { get; set; }
    }

    /// <summary>
    /// 读取新版微信 all_users/config/global_config，推断启动界面当前账号。
    /// </summary>
    public sealed class WeChatCurrentAccountService
    {
        private const string GlobalConfigRelativePath = "all_users\\config\\global_config";
        private const int AesBlockSize = 16;
        private static readonly byte[] GlobalConfigKey = Encoding.ASCII.GetBytes("xwechat_crypt_ke");

        /// <summary>
        /// 按配置路径和微信默认路径查找 global_config，解析当前 wxid 后再定位对应账号目录。
        /// </summary>
        public bool TryGetCurrentAccount(SyncConfig config, out WeChatCurrentAccountInfo account, out string error)
        {
            account = null;
            error = null;

            var errors = new List<string>();
            foreach (var root in GetCandidateDataRoots(config == null ? null : config.RootSearchPath))
            {
                WeChatCurrentAccountInfo parsed;
                string parseError;
                if (!TryParseGlobalConfig(root, out parsed, out parseError))
                {
                    if (!string.IsNullOrWhiteSpace(parseError)) errors.Add(parseError);
                    continue;
                }

                parsed.DataRootPath = Path.GetFullPath(root);
                var directoryPath = ResolveAccountDirectory(parsed.DataRootPath, parsed.Wxid);
                if (string.IsNullOrWhiteSpace(directoryPath))
                {
                    errors.Add("Current account directory was not found for " + parsed.Wxid + " under " + parsed.DataRootPath + ".");
                    continue;
                }

                parsed.DirectoryPath = directoryPath;
                account = parsed;
                return true;
            }

            // 多个候选根目录都失败时保留合并错误，方便日志里看出是路径不存在、配置损坏还是目录未匹配。
            error = errors.Count == 0
                ? "No WeChat data root with global_config was found."
                : string.Join(" ", errors.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            return false;
        }

        /// <summary>
        /// 解密新版微信 all_users/config/global_config，并从 MMKV 明文片段中提取当前账号字段。
        /// </summary>
        public static bool TryParseGlobalConfig(string dataRootPath, out WeChatCurrentAccountInfo account, out string error)
        {
            account = null;
            error = null;

            if (string.IsNullOrWhiteSpace(dataRootPath))
            {
                error = "WeChat data root is empty.";
                return false;
            }

            var configPath = Path.Combine(dataRootPath, GlobalConfigRelativePath);
            if (!File.Exists(configPath))
            {
                error = "global_config was not found: " + configPath;
                return false;
            }

            byte[] fullData;
            try
            {
                fullData = File.ReadAllBytes(configPath);
            }
            catch (Exception ex)
            {
                error = "global_config could not be read: " + ex.Message;
                return false;
            }

            if (fullData.Length <= 4)
            {
                error = "global_config is too small.";
                return false;
            }

            // Rust 参考实现会跳过文件头 4 字节；后续内容才是 AES-128-CFB 密文。
            var encrypted = new byte[fullData.Length - 4];
            Buffer.BlockCopy(fullData, 4, encrypted, 0, encrypted.Length);

            byte[] decrypted;
            try
            {
                decrypted = DecryptAes128Cfb(encrypted, GlobalConfigKey, new byte[AesBlockSize]);
            }
            catch (Exception ex)
            {
                error = "global_config decrypt failed: " + ex.Message;
                return false;
            }

            // global_config 不是标准可反序列化结构；这里按 MMKV key 附近的可打印字符串提取。
            var wxid = ExtractMmkvString(decrypted, "mmkv_key_user_name");
            var nickname = ExtractMmkvString(decrypted, "mmkv_key_nick_name");
            var avatarUrl = ExtractMmkvString(decrypted, "mmkv_key_head_img_url");
            if (string.IsNullOrWhiteSpace(avatarUrl))
            {
                avatarUrl = ExtractHttpAvatarUrl(decrypted);
            }

            if (string.IsNullOrWhiteSpace(wxid))
            {
                error = "global_config decrypted, but current wxid was not found.";
                return false;
            }

            account = new WeChatCurrentAccountInfo
            {
                Wxid = wxid,
                Nickname = nickname ?? string.Empty,
                AvatarUrl = avatarUrl ?? string.Empty,
                DataRootPath = Path.GetFullPath(dataRootPath)
            };
            return true;
        }

        /// <summary>
        /// 根据 wxid 定位账号目录，兼容新版微信给目录名追加机器相关后缀的情况。
        /// </summary>
        public static string ResolveAccountDirectory(string dataRootPath, string wxid)
        {
            if (string.IsNullOrWhiteSpace(dataRootPath) || string.IsNullOrWhiteSpace(wxid) || !Directory.Exists(dataRootPath))
            {
                return null;
            }

            var exactPath = Path.Combine(dataRootPath, wxid);
            if (Directory.Exists(exactPath)) return Path.GetFullPath(exactPath);

            try
            {
                return Directory.GetDirectories(dataRootPath)
                    .Where(path => IsMatchingAccountDirectory(path, wxid))
                    .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                    .Select(Path.GetFullPath)
                    .FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }

        private static bool IsMatchingAccountDirectory(string directoryPath, string wxid)
        {
            var name = Path.GetFileName(directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (string.Equals(name, wxid, StringComparison.OrdinalIgnoreCase)) return true;
            if (name.StartsWith(wxid + "_", StringComparison.OrdinalIgnoreCase)) return true;
            return string.Equals(AccountDiscoveryService.ExtractWxid(name), wxid, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 候选路径优先尊重显式配置，再回退到新版微信常见默认目录。
        /// </summary>
        private static IEnumerable<string> GetCandidateDataRoots(string configuredRoot)
        {
            var candidates = new List<string>();
            AddCandidate(candidates, configuredRoot);

            var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
            if (string.IsNullOrWhiteSpace(userProfile))
            {
                userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            AddCandidate(candidates, Path.Combine(userProfile, "Documents", "xwechat_files"));
            AddCandidate(candidates, Path.Combine(userProfile, "xwechat_files"));

            return candidates
                .Where(path => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static void AddCandidate(IList<string> candidates, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            candidates.Add(path);
        }

        private static byte[] DecryptAes128Cfb(byte[] encrypted, byte[] key, byte[] iv)
        {
            if (encrypted == null) return new byte[0];
            if (key == null || key.Length != AesBlockSize) throw new ArgumentException("AES-128 key must be 16 bytes.", "key");
            if (iv == null || iv.Length != AesBlockSize) throw new ArgumentException("AES CFB IV must be 16 bytes.", "iv");

            var result = new byte[encrypted.Length];
            var feedback = new byte[AesBlockSize];
            Buffer.BlockCopy(iv, 0, feedback, 0, feedback.Length);

            using (var aes = Aes.Create())
            {
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                aes.Key = key;

                using (var encryptor = aes.CreateEncryptor())
                {
                    var keystream = new byte[AesBlockSize];
                    for (var offset = 0; offset < encrypted.Length; offset += AesBlockSize)
                    {
                        // CFB 解密使用 AES 加密反馈块生成密钥流，再与密文字节异或；不需要 PKCS padding。
                        encryptor.TransformBlock(feedback, 0, AesBlockSize, keystream, 0);
                        var count = Math.Min(AesBlockSize, encrypted.Length - offset);
                        for (var i = 0; i < count; i++)
                        {
                            result[offset + i] = (byte)(encrypted[offset + i] ^ keystream[i]);
                        }

                        if (count == AesBlockSize)
                        {
                            // CFB 的下一轮反馈来自上一轮密文，不能用解密后的明文替代。
                            Buffer.BlockCopy(encrypted, offset, feedback, 0, AesBlockSize);
                        }
                    }
                }
            }

            return result;
        }

        private static string ExtractMmkvString(byte[] data, string key)
        {
            if (data == null || string.IsNullOrEmpty(key)) return string.Empty;
            var keyBytes = Encoding.ASCII.GetBytes(key);
            var pos = IndexOf(data, keyBytes, 0);
            if (pos < 0) return string.Empty;

            var offset = pos + keyBytes.Length;
            while (offset < data.Length && (data[offset] < 0x20 || data[offset] > 0x7E))
            {
                // MMKV 字段和值之间可能夹杂长度/类型字节；跳到第一个可打印字符再读值。
                offset++;
            }

            var start = offset;
            var end = start;
            while (end < data.Length)
            {
                var b = data[end];
                if (b < 0x20 || b > 0x7E) break;
                end++;
                // 头像 URL 等字段常以 "/0" 作为可观察终止片段，保留它能与 Rust 参考行为一致。
                if (end >= start + 2 && data[end - 2] == (byte)'/' && data[end - 1] == (byte)'0') break;
            }

            return end > start ? Encoding.UTF8.GetString(data, start, end - start) : string.Empty;
        }

        private static string ExtractHttpAvatarUrl(byte[] data)
        {
            var http = Encoding.ASCII.GetBytes("http");
            var start = IndexOf(data, http, 0);
            if (start < 0) return string.Empty;

            for (var i = start + 2; i < data.Length; i++)
            {
                if (data[i - 1] == (byte)'/' && data[i] == (byte)'0')
                {
                    return Encoding.UTF8.GetString(data, start, i - start + 1);
                }
            }

            return string.Empty;
        }

        private static int IndexOf(byte[] haystack, byte[] needle, int start)
        {
            if (haystack == null || needle == null || needle.Length == 0 || haystack.Length < needle.Length) return -1;

            for (var i = Math.Max(0, start); i <= haystack.Length - needle.Length; i++)
            {
                var matched = true;
                for (var j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] == needle[j]) continue;
                    matched = false;
                    break;
                }

                if (matched) return i;
            }

            return -1;
        }
    }
}
