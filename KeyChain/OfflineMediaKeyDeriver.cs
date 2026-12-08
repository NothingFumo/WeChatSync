using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WeChatSync.KeyChain
{
    /// <summary>
    /// 媒体密钥的**离线派生通道**：不依赖 Weixin.exe 进程，仅从磁盘上的 MMKV 统计文件名
    /// 取 code，按 `aesKey = MD5(code + cleanWxid)[:16]`、`xorKey = code & 0xFF` 派生，
    /// 再用账号目录里任一 V2 `.dat` 的加密头自验证。
    ///
    /// 与 <see cref="WeChatKeyExtractor"/> 的关系：
    /// - dbKey 只能从进程内存取（该值不在磁盘明文里），此通道给不了；
    /// - imageXorKey / imageAesKey 走内存时依赖 `cfg` 槽位偏移，微信改版会算错，
    ///   而这里的派生是纯算术 + 可用真实密文验证，因此**以本通道为准**校验/覆盖。
    ///
    /// code 来源：`%APPDATA%\Tencent\xwechat\{net,ilink,...}\kvcomm\key_&lt;code&gt;_*.statistic`，
    /// 文件名第一个数字段即 code（例如 `key_311080687_4065597983_1_1796590370_20532_3600_input.statistic`）。
    /// </summary>
    public static class OfflineMediaKeyDeriver
    {
        private static readonly Regex CodePattern = new Regex(@"^key_(\d+)_", RegexOptions.Compiled);
        private static readonly Regex WxidSuffix = new Regex(@"^(wxid_[0-9a-zA-Z]+?)_[0-9a-zA-Z]{4}$", RegexOptions.Compiled);

        /// <summary>派生结果是否已通过真实 .dat 验证。</summary>
        public sealed class DerivedMediaKey
        {
            public int XorKey { get; set; }
            public string AesKeyHex { get; set; }
            public string Code { get; set; }
            public bool Verified { get; set; }
        }

        /// <summary>
        /// 尝试离线派生某账号的媒体密钥。
        /// </summary>
        /// <param name="wxid">账号目录名（可带 `_203d` 之类后缀，内部会清洗）。</param>
        /// <param name="accountDataPath">账号数据目录，用于取样本 .dat 验证。</param>
        /// <returns>派生失败返回 null；成功时 <see cref="DerivedMediaKey.Verified"/> 表示已用真实密文确认。</returns>
        public static DerivedMediaKey TryDerive(string wxid, string accountDataPath)
        {
            var cleanWxid = CleanWxid(wxid);
            if (string.IsNullOrEmpty(cleanWxid)) return null;

            var codes = EnumerateCodes();
            if (codes.Count == 0) return null;

            var sample = accountDataPath == null ? null : FindSampleV2Header(accountDataPath);

            // 多账号时名字里的 code 不标明归属：以"能否解开本账号真实 .dat"作为判据。
            foreach (var code in codes)
            {
                var aesKeyHex = Md5Hex(code + cleanWxid);
                var xorKey = int.Parse(code, CultureInfo.InvariantCulture) & 0xFF;
                var candidate = new DerivedMediaKey
                {
                    XorKey = xorKey,
                    AesKeyHex = aesKeyHex,
                    Code = code,
                };
                if (sample == null)
                {
                    // 无样本可验：只有单账号唯一 code 时才敢用（避免多账号张冠李戴）
                    if (codes.Count == 1) return candidate;
                    continue;
                }
                if (MatchesImageMagic(sample, aesKeyHex.Substring(0, 16)))
                {
                    candidate.Verified = true;
                    return candidate;
                }
            }
            return null;
        }

        private static List<string> EnumerateCodes()
        {
            var result = new List<string>();
            try
            {
                var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                foreach (var baseName in new[] { "xwechat", "WeChat" })
                {
                    var basePath = Path.Combine(root, "Tencent", baseName);
                    if (!Directory.Exists(basePath)) continue;
                    foreach (var dir in Directory.GetDirectories(basePath))
                    {
                        var kvcomm = Path.Combine(dir, "kvcomm");
                        if (!Directory.Exists(kvcomm)) continue;
                        foreach (var file in Directory.GetFiles(kvcomm, "key_*.statistic"))
                        {
                            var match = CodePattern.Match(Path.GetFileName(file));
                            if (!match.Success) continue;
                            var code = match.Groups[1].Value;
                            // "0" 是微信的通用空 code，不携带账号密钥
                            if (code == "0") continue;
                            if (!result.Contains(code)) result.Add(code);
                        }
                    }
                }
            }
            catch
            {
            }
            return result;
        }

        /// <summary>取账号目录下任一 V2 `.dat` 的文件头（足够覆盖 15 字节头 + 16 字节 AES 密文块）。</summary>
        private static byte[] FindSampleV2Header(string accountDataPath)
        {
            var scanned = 0;
            try
            {
                foreach (var dir in new[] { "msg/attach", "cache" })
                {
                    var candidate = Path.Combine(accountDataPath, dir);
                    if (!Directory.Exists(candidate)) continue;
                    foreach (var file in EnumerateDatFiles(candidate, 0))
                    {
                        if (++scanned > 300) return null; // 只做抽样验证，不保证命中
                        var header = ReadHeader(file, 64);
                        if (header == null || header.Length < 0x20) continue;
                        if (header[0] == 0x07 && header[1] == 0x08 && header[2] == 0x56 &&
                            header[3] == 0x32 && header[4] == 0x08 && header[5] == 0x07)
                        {
                            return header;
                        }
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static IEnumerable<string> EnumerateDatFiles(string root, int depth)
        {
            if (depth > 4) yield break;
            string[] files;
            try { files = Directory.GetFiles(root, "*.dat", SearchOption.TopDirectoryOnly); }
            catch { yield break; }
            foreach (var file in files) yield return file;

            string[] dirs;
            try { dirs = Directory.GetDirectories(root); }
            catch { yield break; }
            foreach (var dir in dirs)
            {
                foreach (var nested in EnumerateDatFiles(dir, depth + 1)) yield return nested;
            }
        }

        private static byte[] ReadHeader(string path, int length)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var buffer = new byte[length];
                    var read = stream.Read(buffer, 0, length);
                    if (read < length) Array.Resize(ref buffer, read);
                    return buffer;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>用候选 AES key 解 V2 头部密文块，看是否命中已知图像魔数。</summary>
        private static bool MatchesImageMagic(byte[] header, string aesKeyText)
        {
            try
            {
                var aesSize = BitConverter.ToInt32(header, 6);
                if (aesSize < 16 || header.Length < 15 + 16) return false;
                var keyBytes = Encoding.UTF8.GetBytes(aesKeyText);
                using (var aes = Aes.Create())
                {
                    aes.Mode = CipherMode.ECB;
                    aes.Padding = PaddingMode.None;
                    aes.Key = keyBytes;
                    var block = new byte[16];
                    Array.Copy(header, 15, block, 0, 16);
                    var plain = aes.CreateDecryptor().TransformFinalBlock(block, 0, 16);
                    return IsImageMagic(plain);
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsImageMagic(byte[] data)
        {
            if (data == null || data.Length < 4) return false;
            if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return true;          // JPEG
            if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return true; // PNG
            if (data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x38) return true; // GIF
            if (data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46) return true; // RIFF/WebP
            if (data[0] == 0x77 && data[1] == 0x78 && data[2] == 0x67 && data[3] == 0x66) return true; // wxgf
            return false;
        }

        /// <summary>账号目录名去掉机器后缀（见 docs：派生时必须清洗后缀）。</summary>
        private static string CleanWxid(string wxid)
        {
            if (string.IsNullOrEmpty(wxid)) return null;
            var match = WxidSuffix.Match(wxid);
            return match.Success ? match.Groups[1].Value : wxid;
        }

        private static string Md5Hex(string text)
        {
            using (var md5 = MD5.Create())
            {
                var bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(text));
                var builder = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes) builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return builder.ToString();
            }
        }
    }
}
