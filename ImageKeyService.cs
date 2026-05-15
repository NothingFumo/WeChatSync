using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace WeChatSync
{
    /// <summary>
    /// 记录某个微信缓存目录推断出的 XOR 密钥，以及后续 AES 内存扫描需要验证的加密样本。
    /// </summary>
    public class XorKeyInfo
    {
        public int XorKey { get; set; }
        public byte[] Ciphertext { get; set; }
        public string CacheDir { get; set; }
        public string AccountId { get; set; }
    }

    /// <summary>
    /// 图片密钥服务分两步工作：先从缓存模板文件推断图片 XOR key，
    /// 再用模板中的密文片段去微信进程内存里验证候选 AES key。
    /// </summary>
    public class ImageKeyService
    {
        #region Win32 API
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, [Out] byte[] lpBuffer, int nSize, out IntPtr lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, uint dwLength);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORY_BASIC_INFORMATION
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public IntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        private const uint PROCESS_ALL_ACCESS = 0x1F0FFF;
        private const uint MEM_COMMIT = 0x1000;
        private const uint PAGE_NOACCESS = 0x01;
        private const uint PAGE_READWRITE = 0x04;
        private const uint PAGE_WRITECOPY = 0x08;
        private const uint PAGE_EXECUTE_READWRITE = 0x40;
        private const uint PAGE_GUARD = 0x100;
        private const uint MEM_PRIVATE = 0x20000;
        private const uint MEM_MAPPED = 0x40000;
        private const uint MEM_IMAGE = 0x1000000;
        #endregion

        public delegate void ProgressCallback(string message);

        /// <summary>
        /// 获取缓存路径下可验证的 XOR 信息。传入 manualDirectory 时只扫描该账号目录，
        /// 自动模式只作为兜底，避免无边界递归用户文档目录。
        /// </summary>
        public async Task<List<XorKeyInfo>> GetAllXorInfosAsync(string manualDirectory = null)
        {
            var results = new List<XorKeyInfo>();
            try
            {
                List<string> searchPaths = new List<string>();
                if (!string.IsNullOrEmpty(manualDirectory))
                {
                    searchPaths.Add(manualDirectory);
                }
                else
                {
                    // 自动模式会枚举多个微信历史目录，兼容 xwechat_files 和 WeChat Files 两类布局。
                    searchPaths = await FindWeChatCacheDirectories();
                }

                foreach (var cacheDir in searchPaths)
                {
                    if (string.IsNullOrEmpty(cacheDir) || !Directory.Exists(cacheDir)) continue;

                    var templateFiles = await FindTemplateDatFiles(cacheDir);
                    if (templateFiles.Count == 0) continue;

                    int? xorKey = await GetXorKeyAsync(templateFiles);
                    if (xorKey == null) continue;

                    // AES 扫描需要一段能验证 JPEG 头的密文；没有样本时即使有 XOR key 也无法确认 AES key。
                    byte[] ciphertext = await GetCiphertextFromTemplateAsync(templateFiles);
                    if (ciphertext == null) continue;

                    results.Add(new XorKeyInfo 
                    { 
                        XorKey = xorKey.Value, 
                        Ciphertext = ciphertext, 
                        CacheDir = cacheDir,
                        AccountId = ResolveAccountId(cacheDir)
                    });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[GetAllXorInfosAsync Error] {ex.Message}");
            }
            return results;
        }


        /// <summary>
        /// 用模板密文在微信进程内存中验证候选 AES key。返回 null 表示当前进程内未找到可确认 key。
        /// </summary>
        public async Task<string> GetAesKeyAsync(byte[] ciphertext, ProgressCallback onProgress = null)
        {
            // 同时兼容微信国际版进程名 WeChat 和新版中文客户端进程名 Weixin。
            var processes = Process.GetProcessesByName("WeChat")
                .Concat(Process.GetProcessesByName("Weixin"))
                .GroupBy(p => p.Id)
                .Select(g => g.First())
                .ToList();

            if (processes.Count == 0) return null;

            foreach (var process in processes)
            {
                try
                {
                    string key = await GetAesKeyFromMemory((uint)process.Id, ciphertext, onProgress);
                    if (!string.IsNullOrEmpty(key)) return key;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[GetAesKeyAsync Error] PID {process.Id}: {ex.Message}");
                }
            }

            return null;
        }

        private async Task<List<string>> FindWeChatCacheDirectories()
        {
            return await Task.Run(() =>
            {
                var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
                if (string.IsNullOrEmpty(userProfile)) return new List<string>();

                var wechatFilesPath = Path.Combine(userProfile, "Documents", "xwechat_files");
                var wechatFilePath = Path.Combine(userProfile, "xwechat_files");
                var wechatPath = Path.Combine(userProfile, "Documents", "WeChat Files");
                
                var highConfidence = new List<string>();

                // 这里只返回高置信账号目录，避免递归扫描整个 Documents 带来长时间 I/O。
                if (Directory.Exists(wechatFilesPath))
                {
                    foreach (var dir in Directory.GetDirectories(wechatFilesPath))
                    {
                        var dirName = Path.GetFileName(dir);
                        if (!IsPotentialAccountDirectory(dirName)) continue;
                        highConfidence.Add(Path.GetFullPath(dir));
                    }
                }

                if (Directory.Exists(wechatPath))
                {
                    foreach (var dir in Directory.GetDirectories(wechatPath))
                    {
                        var dirName = Path.GetFileName(dir);
                        if (!IsPotentialAccountDirectory(dirName)) continue;
                        highConfidence.Add(Path.GetFullPath(dir));
                    }
                }
                if (Directory.Exists(wechatFilePath))
                {
                    foreach (var dir in Directory.GetDirectories(wechatFilePath))
                    {
                        var dirName = Path.GetFileName(dir);
                        if (!IsPotentialAccountDirectory(dirName)) continue;
                        highConfidence.Add(Path.GetFullPath(dir));
                    }
                }

                return highConfidence.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            });
        }

        private bool IsPotentialAccountDirectory(string dirName)
        {
            // 图片缓存历史路径并不总是标准 wxid_*，因此这里比同步账号发现更宽松，同时排除常见公共目录。
            var lower = dirName.ToLower();
            if (lower.StartsWith("all") || lower.StartsWith("applet") || lower.StartsWith("backup") ||
                lower.StartsWith("wmpf"))
                return false;
            return dirName.StartsWith("wxid_") || dirName.Length > 5;
        }

        public static string ResolveAccountId(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;

            try
            {
                // 图片缓存可能位于账号目录深处，从当前路径向上找最近的 wxid_* 目录。
                var current = new DirectoryInfo(Path.GetFullPath(path));
                while (current != null)
                {
                    if (AccountDiscoveryService.IsAccountDirectory(current.FullName))
                    {
                        return AccountDiscoveryService.ExtractWxid(current.Name);
                    }

                    current = current.Parent;
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        private async Task<List<string>> FindTemplateDatFiles(string userDir)
        {
            return await Task.Run(() =>
            {
                var files = new List<string>();
                try
                {
                    var dirInfo = new DirectoryInfo(userDir);
                    var allFiles = dirInfo.GetFiles("*_t.dat", SearchOption.AllDirectories);

                    // 优先取最近月份目录中的缩略图模板，样本越新越可能对应当前正在运行的微信进程。
                    var regExp = new Regex(@"(\d{4}-\d{2})");
                    var sortedFiles = allFiles
                        .Select(f => new { File = f, Match = regExp.Match(f.FullName) })
                        .OrderByDescending(x => x.Match.Success ? x.Match.Groups[1].Value : "")
                        .Take(16)
                        .Select(x => x.File.FullName)
                        .ToList();

                    return sortedFiles;
                }
                catch
                {
                    return new List<string>();
                }
            });
        }

        private async Task<int?> GetXorKeyAsync(List<string> templateFiles)
        {
            // 微信图片模板尾部通常可由固定 JPEG 尾字节反推出 XOR key，多文件投票可降低误判。
            var lastBytesMap = new Dictionary<string, int>();

            foreach (var file in templateFiles)
            {
                try
                {
                    using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        if (fs.Length >= 2)
                        {
                            fs.Seek(-2, SeekOrigin.End);
                            int b1 = fs.ReadByte();
                            int b2 = fs.ReadByte();
                            if (b1 != -1 && b2 != -1)
                            {
                                var key = $"{b1}_{b2}";
                                if (lastBytesMap.ContainsKey(key)) lastBytesMap[key]++;
                                else lastBytesMap[key] = 1;
                            }
                        }
                    }

                    // 引入小延迟，降低 CPU 占用
                    await Task.Delay(50);
                }
                catch
                {
                    continue;
                }
            }

            if (lastBytesMap.Count == 0) return null;

            var mostCommon = lastBytesMap.OrderByDescending(kvp => kvp.Value).First().Key;
            var parts = mostCommon.Split('_');
            int val1 = int.Parse(parts[0]);
            int val2 = int.Parse(parts[1]);

            int xorKey = val1 ^ 0xFF;
            int check = val2 ^ 0xD9;

            // 同时校验 0xFF 和 0xD9 两个尾字节，只有两者推出同一 key 才认为可信。
            return xorKey == check ? (int?)xorKey : null;
        }

        private async Task<byte[]> GetCiphertextFromTemplateAsync(List<string> templateFiles)
        {
            foreach (var file in templateFiles)
            {
                try
                {
                    using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        if (fs.Length < 0x1F) continue;

                        byte[] header = new byte[6];
                        if (fs.Read(header, 0, 6) != 6) continue;

                        if (header[0] == 0x07 && header[1] == 0x08 && header[2] == 0x56 &&
                            header[3] == 0x32 && header[4] == 0x08 && header[5] == 0x07)
                        {
                            // 取固定偏移处的 16 字节密文，用候选 AES key 解密后验证 JPEG 文件头。
                            byte[] ciphertext = new byte[16];
                            fs.Seek(0xF, SeekOrigin.Begin);
                            if (fs.Read(ciphertext, 0, 16) == 16)
                            {
                                return ciphertext;
                            }
                        }
                    }

                    // 引入小延迟
                    await Task.Delay(50);
                }
                catch
                {
                    continue;
                }
            }

            return null;
        }

        private async Task<string> GetAesKeyFromMemory(uint pid, byte[] ciphertext, ProgressCallback onProgress)
        {
            // 读取目标进程内存需要管理员权限；失败时返回 null，让后台任务按重试策略继续。
            IntPtr hProcess = OpenProcess(PROCESS_ALL_ACCESS, false, pid);
            if (hProcess == IntPtr.Zero) return null;

            try
            {
                var regions = GetMemoryRegions(hProcess);
                int totalRegions = regions.Count;
                int scannedCount = 0;

                // 减小块大小以降低瞬时内存占用
                const int chunkSize = 1024 * 1024; // 1MB
                const int overlap = 65;

                // 复用缓冲区以减少 GC 压力
                byte[] chunk = new byte[chunkSize];
                byte[] dataToScan = new byte[chunkSize + overlap];
                byte[] trailing = new byte[overlap];
                int trailingLength = 0;

                foreach (var region in regions)
                {
                    scannedCount++;
                    if (scannedCount % 50 == 0)
                    {
                        onProgress?.Invoke($"正在扫描微信内存... ({scannedCount}/{totalRegions})");
                        // 扫描过程中引入小延迟，降低 CPU 占用
                        await Task.Delay(100);
                    }

                    if (region.Size > 100 * 1024 * 1024) continue;

                    long offset = 0;
                    trailingLength = 0;

                    // 大内存区分块扫描；overlap 保证候选 key 跨越两个 chunk 边界时不会被漏掉。
                    while (offset < region.Size)
                    {
                        int currentChunkSize = (int)Math.Min(chunkSize, region.Size - offset);

                        if (!ReadProcessMemory(hProcess, (IntPtr)((long)region.BaseAddress + offset), chunk,
                                currentChunkSize, out _))
                        {
                            offset += currentChunkSize;
                            trailingLength = 0;
                            continue;
                        }

                        // 合并上一次遗留的数据和当前块
                        int currentScanLength;
                        if (trailingLength > 0)
                        {
                            Buffer.BlockCopy(trailing, 0, dataToScan, 0, trailingLength);
                            Buffer.BlockCopy(chunk, 0, dataToScan, trailingLength, currentChunkSize);
                            currentScanLength = trailingLength + currentChunkSize;
                        }
                        else
                        {
                            Buffer.BlockCopy(chunk, 0, dataToScan, 0, currentChunkSize);
                            currentScanLength = currentChunkSize;
                        }

                        // ASCII Search：候选 key 是 32 位字母数字串，前后都要求非字母数字以减少误命中。
                        for (int i = 0; i <= currentScanLength - 34; i++)
                        {
                            if (IsAlphaNumAscii(dataToScan[i])) continue;

                            bool isValid = true;
                            for (int j = 1; j <= 32; j++)
                            {
                                if (!IsAlphaNumAscii(dataToScan[i + j]))
                                {
                                    isValid = false;
                                    break;
                                }
                            }

                            if (isValid && (i + 33 >= currentScanLength || !IsAlphaNumAscii(dataToScan[i + 33])))
                            {
                                byte[] keyBytes = new byte[32];
                                Buffer.BlockCopy(dataToScan, i + 1, keyBytes, 0, 32);
                                if (VerifyKey(ciphertext, keyBytes))
                                {
                                    return Encoding.ASCII.GetString(keyBytes);
                                }
                            }
                        }

                        // UTF-16 Search：部分字符串以内存中的 UTF-16LE 形式存在，需要按隔字节方式提取。
                        for (int i = 0; i <= currentScanLength - 65; i++)
                        {
                            if (IsUtf16AsciiKey(dataToScan, i))
                            {
                                byte[] keyBytes = new byte[32];
                                for (int j = 0; j < 32; j++) keyBytes[j] = dataToScan[i + (j * 2)];

                                if (VerifyKey(ciphertext, keyBytes))
                                {
                                    return Encoding.ASCII.GetString(keyBytes);
                                }
                            }
                        }

                        // 保存末尾重叠部分
                        trailingLength = Math.Min(currentScanLength, overlap);
                        Buffer.BlockCopy(dataToScan, currentScanLength - trailingLength, trailing, 0,
                            trailingLength);

                        offset += currentChunkSize;

                        // 每一兆字节扫描后让出 CPU，防止界面卡顿或 CPU 飙升
                        if (offset % (2 * chunkSize) == 0)
                        {
                            await Task.Delay(1);
                        }
                    }
                }
            }
            finally
            {
                CloseHandle(hProcess);
            }

            return null;
        }

        private bool IsAlphaNumAscii(byte b)
        {
            return (b >= 0x61 && b <= 0x7A) || (b >= 0x41 && b <= 0x5A) || (b >= 0x30 && b <= 0x39);
        }

        private bool IsUtf16AsciiKey(byte[] data, int start)
        {
            // UTF-16LE 的 ASCII 字符在内存里表现为 字节,0x00 交替排列。
            if (start + 64 > data.Length) return false;
            for (int j = 0; j < 32; j++)
            {
                if (data[start + (j * 2) + 1] != 0x00 || !IsAlphaNumAscii(data[start + (j * 2)])) return false;
            }

            return true;
        }

        private bool VerifyKey(byte[] encrypted, byte[] aesKey)
        {
            try
            {
                // 只用前 16 字节作为 AES-128 key；解出 JPEG 头即可证明候选 key 与样本匹配。
                using (var aes = Aes.Create())
                {
                    aes.Mode = CipherMode.ECB;
                    aes.Padding = PaddingMode.None;
                    byte[] key = new byte[16];
                    Buffer.BlockCopy(aesKey, 0, key, 0, 16);
                    aes.Key = key;

                    using (var decryptor = aes.CreateDecryptor())
                    {
                        byte[] decrypted = decryptor.TransformFinalBlock(encrypted, 0, 16);
                        return decrypted.Length >= 3 && decrypted[0] == 0xFF && decrypted[1] == 0xD8 &&
                               decrypted[2] == 0xFF;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        private struct MemoryRegion
        {
            public IntPtr BaseAddress;
            public long Size;
        }

        private List<MemoryRegion> GetMemoryRegions(IntPtr hProcess)
        {
            var regions = new List<MemoryRegion>();
            IntPtr address = IntPtr.Zero;
            while (VirtualQueryEx(hProcess, address, out var mbi,
                       (uint)Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION))) != 0)
            {
                // 仅扫描已提交、非保护、且具有读写权限的内存区域
                // 对应 Rust 逻辑: (x.protect & (PAGE_READWRITE | PAGE_WRITECOPY)).0 > 0
                bool isReadable = (mbi.Protect & (PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE)) != 0;
                
                if (mbi.State == MEM_COMMIT && isReadable && (mbi.Protect & PAGE_GUARD) == 0)
                {
                    regions.Add(new MemoryRegion { BaseAddress = mbi.BaseAddress, Size = (long)mbi.RegionSize });
                }

                long nextAddr = (long)mbi.BaseAddress + (long)mbi.RegionSize;
                // 防止异常 RegionSize 导致地址不前进，从而卡死在 VirtualQueryEx 循环里。
                if (nextAddr <= (long)address) break;
                address = (IntPtr)nextAddr;
            }

            return regions;
        }
    }
}
