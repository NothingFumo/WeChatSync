using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace WeChatSync.KeyChain
{
    /// <summary>
    /// 微信账号密钥组，与 ReadWeixinKey-rev 输出字段一一对应。
    /// </summary>
    public sealed class WeChatKeyResult
    {
        public string WxId { get; set; }
        public string Number { get; set; }
        public string Name { get; set; }
        public string Phone { get; set; }

        /// <summary>32 字节原始二进制 XOR 恢复后的 dbKey，小写 hex。</summary>
        public string DbKey { get; set; }

        /// <summary>sprintf("0x%x", (uint8)cfgDword)。</summary>
        public string ImageXorKey { get; set; }

        /// <summary>MD5(to_string(cfgDword) + wxId)。</summary>
        public string ImageAesKey { get; set; }

        /// <summary>cfg+0x338 三级指针链 +0x18 宽字符串（UTF-8）。</summary>
        public string DataPath { get; set; }

        public long ProcessId { get; set; }
        public DateTime ExtractedAtUtc { get; set; }
    }

    /// <summary>
    /// C# 移植 ReadWeixinKey-rev 的纯外部内存读取密钥链（verify_full.py 全链路）：
    /// 枚举 Weixin.exe 进程 → weixin.dll 模块 → 8MB 分块读取模块映像 → 反向扫描
    /// global_config（size==13、cap==15、名称前缀）→ pos-0x138 指针链取 cfg →
    /// 读取 cfg 字段与 32B 密文 → 磁盘 DLL movabs 立即数提取 32B XOR 材料 → 恢复 dbKey。
    /// 不注入、不 Hook、不写目标进程；无需管理员；要求 Weixin.exe 已登录运行。
    /// </summary>
    public static class WeChatKeyExtractor
    {
        private const uint ProcessQueryInformation = 0x0400;
        private const uint ProcessVmRead = 0x0010;
        private const uint Th32csSnapprocess = 0x00000002;
        private const uint Th32csSnapmodule = 0x00000008;
        private const uint Th32csSnapmodule32 = 0x00000010;
        private const int MaxRemoteString = 0x100000;
        private const int ModuleChunkSize = 8 * 1024 * 1024;

        private static readonly byte[] Signature = HexToBytes(
            "83ec404889d64889cb0f57c00f1142100f11024c8bb1c8020000"
            + "4883b9d0020000107209488b9bb8020000eb074881c3"
            + "b80200004d85f60f880a0200004983fe10736d4c8976"
            + "1048c746180f0000000f10030f110648b8");

        private static readonly byte[][] VerifyPatterns =
        {
            HexToBytes("488944242048b8"),
            HexToBytes("488944242848b8"),
            HexToBytes("488944243048b8")
        };

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32W
        {
            public uint DwSize;
            public uint CntUsage;
            public uint Th32ProcessId;
            public IntPtr Th32DefaultHeapId;
            public uint Th32ModuleId;
            public uint CntThreads;
            public uint Th32ParentProcessId;
            public int PcPriClassBase;
            public uint DwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string SzExeFile;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ModuleEntry32W
        {
            public uint DwSize;
            public uint Th32ModuleId;
            public uint Th32ProcessId;
            public uint GlblcntUsage;
            public uint ProccntUsage;
            public IntPtr ModBaseAddr;
            public uint ModBaseSize;
            public IntPtr HModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string SzModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string SzExePath;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Module32FirstW(IntPtr hSnapshot, ref ModuleEntry32W lpme);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool Module32NextW(IntPtr hSnapshot, ref ModuleEntry32W lpme);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(
            IntPtr hProcess,
            IntPtr lpBaseAddress,
            byte[] lpBuffer,
            UIntPtr nSize,
            out UIntPtr lpNumberOfBytesRead);

        /// <summary>
        /// 轻量进程检测：仅枚举进程表判断 Weixin.exe 是否运行（几 ms，零内存读取）。
        /// 用于密钥链轮询前置——进程不在不做完整提取，微信启动后 ≤60s 内恢复。
        /// </summary>
        public static bool IsWeixinRunning()
        {
            var snapshot = CreateToolhelp32Snapshot(Th32csSnapprocess, 0);
            if (snapshot == IntPtr.Zero)
            {
                return false;
            }
            try
            {
                var processEntry = new ProcessEntry32W { DwSize = (uint)Marshal.SizeOf(typeof(ProcessEntry32W)) };
                for (var ok = Process32FirstW(snapshot, ref processEntry); ok; ok = Process32NextW(snapshot, ref processEntry))
                {
                    if (string.Equals(processEntry.SzExeFile, "Weixin.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }

        /// <summary>
        /// 执行一次完整提取；Weixin 未运行或版本不支持时返回 null。
        /// </summary>
        public static WeChatKeyResult Extract()
        {
            var all = ExtractAll();
            return all.Count > 0 ? all[0] : null;
        }

        /// <summary>枚举全部微信进程并逐个提取（多开多账号）。</summary>
        public static List<WeChatKeyResult> ExtractAll()
        {
            var results = new List<WeChatKeyResult>();
            foreach (var process in FindWeixinProcesses())
            {
                var key = ExtractFromProcess(process);
                if (key != null && !string.IsNullOrWhiteSpace(key.WxId))
                {
                    results.Add(key);
                }
            }
            return results;
        }

        private static WeChatKeyResult ExtractFromProcess(WeixinProcessInfo process)
        {
            var pid = process.Pid;
            var moduleBase = process.ModuleBase;
            var moduleSize = process.ModuleSize;
            var dllPath = process.DllPath;

            var processHandle = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, pid);
            if (processHandle == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var keyMaterial = ExtractXorKeyFromDll(dllPath);
                if (keyMaterial == null)
                {
                    return null;
                }

                var image = ReadModuleImage(processHandle, moduleBase, moduleSize);
                if (image == null)
                {
                    return null;
                }

                var pos = FindGlobalConfig(image);
                if (pos < 0)
                {
                    return null;
                }

                // 指针链：v18 = *(modBase + pos - off)；cfg = *(v18 + 0x68)。
                // 链偏移随版本漂移（0x130/0x138），依次尝试，取首个有效结果。
                long cfg = 0;
                foreach (var chainOffset in ChainOffsets)
                {
                    var v18 = BitConverter.ToUInt64(image, (int)(pos - chainOffset));
                    if (v18 == 0)
                    {
                        continue;
                    }
                    var candidateCfg = checked((long)ReadUInt64(processHandle, checked((long)v18 + 0x68)));
                    if (candidateCfg != 0)
                    {
                        cfg = candidateCfg;
                        break;
                    }
                }
                if (cfg == 0)
                {
                    return null;
                }

                var cfgDword = ReadUInt32(processHandle, cfg + 0x40);
                var wxId = ReadSsoString(processHandle, cfg + 0x48);
                var number = ReadSsoString(processHandle, cfg + 0x68);
                var name = ReadSsoString(processHandle, cfg + 0x88);
                var phone = ReadSsoString(processHandle, cfg + 0xA8);

                if (string.IsNullOrEmpty(wxId))
                {
                    return null;
                }

                // dbKey：密文槽随版本漂移（0x2B8→0x2F8），多候选逐个验证。
                // 判据：XOR 结果若恰为 64 位 hex ASCII 文本（派生值文本形式）则跳过。
                var dbKeyBytes = RecoverDbKey(processHandle, cfg, keyMaterial);
                if (dbKeyBytes == null)
                {
                    return null;
                }

                var result = new WeChatKeyResult
                {
                    WxId = wxId,
                    Number = number,
                    Name = name,
                    Phone = phone,
                    DbKey = ToHexLower(dbKeyBytes),
                    ImageXorKey = "0x" + (cfgDword & 0xFF).ToString("x", CultureInfo.InvariantCulture),
                    ImageAesKey = Md5Hex(cfgDword.ToString(CultureInfo.InvariantCulture) + wxId),
                    DataPath = ReadDataPath(processHandle, cfg),
                    ProcessId = pid,
                    ExtractedAtUtc = DateTime.UtcNow
                };
                return result;
            }
            finally
            {
                CloseHandle(processHandle);
            }
        }

        private static readonly int[] ChainOffsets = { 0x130, 0x138 };
        private static readonly int[] CipherSlotOffsets = { 0x2B8, 0x2F8 };

        /// <summary>按密文槽候选恢复 dbKey；全部候选无效时返回 null。</summary>
        private static byte[] RecoverDbKey(IntPtr processHandle, long cfg, byte[] keyMaterial)
        {
            if (keyMaterial == null || keyMaterial.Length != 32)
            {
                return null;
            }
            foreach (var cipherOffset in CipherSlotOffsets)
            {
                var cipher = ReadSsoBytes(processHandle, cfg + cipherOffset);
                if (cipher == null || cipher.Length != 32)
                {
                    continue;
                }
                var plain = new byte[32];
                var isHexText = true;
                for (var i = 0; i < 32; i++)
                {
                    var value = (byte)(cipher[i] ^ keyMaterial[i]);
                    plain[i] = value;
                    if (!((value >= '0' && value <= '9') || (value >= 'a' && value <= 'f')))
                    {
                        isHexText = false;
                    }
                }
                if (isHexText)
                {
                    continue;
                }
                return plain;
            }
            return null;
        }

        private sealed class WeixinProcessInfo
        {
            public uint Pid;
            public IntPtr ModuleBase;
            public uint ModuleSize;
            public string DllPath;
        }

        /// <summary>枚举全部 Weixin.exe 进程（多开时每个登录账号一个进程）。</summary>
        private static List<WeixinProcessInfo> FindWeixinProcesses()
        {
            var results = new List<WeixinProcessInfo>();
            var snapshot = CreateToolhelp32Snapshot(Th32csSnapprocess, 0);
            if (snapshot == IntPtr.Zero)
            {
                return results;
            }

            try
            {
                var processEntry = new ProcessEntry32W { DwSize = (uint)Marshal.SizeOf(typeof(ProcessEntry32W)) };
                for (var ok = Process32FirstW(snapshot, ref processEntry); ok; ok = Process32NextW(snapshot, ref processEntry))
                {
                    if (!string.Equals(processEntry.SzExeFile, "Weixin.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var moduleSnapshot = CreateToolhelp32Snapshot(Th32csSnapmodule | Th32csSnapmodule32, processEntry.Th32ProcessId);
                    if (moduleSnapshot == IntPtr.Zero)
                    {
                        continue;
                    }

                    try
                    {
                        var moduleEntry = new ModuleEntry32W { DwSize = (uint)Marshal.SizeOf(typeof(ModuleEntry32W)) };
                        for (var mok = Module32FirstW(moduleSnapshot, ref moduleEntry); mok; mok = Module32NextW(moduleSnapshot, ref moduleEntry))
                        {
                            if (!string.Equals(moduleEntry.SzModule, "weixin.dll", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            results.Add(new WeixinProcessInfo
                            {
                                Pid = processEntry.Th32ProcessId,
                                ModuleBase = moduleEntry.ModBaseAddr,
                                ModuleSize = moduleEntry.ModBaseSize,
                                DllPath = moduleEntry.SzExePath
                            });
                            break;
                        }
                    }
                    finally
                    {
                        CloseHandle(moduleSnapshot);
                    }
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }
            return results;
        }

        /// <summary>
        /// 从磁盘 weixin.dll 提取 32 字节 XOR 密钥材料（特征码 + 3 段 movabs 立即数）。
        /// </summary>
        private static byte[] ExtractXorKeyFromDll(string dllPath)
        {
            if (string.IsNullOrEmpty(dllPath) || !File.Exists(dllPath))
            {
                return null;
            }

            var data = File.ReadAllBytes(dllPath);
            var pos = IndexOf(data, Signature);
            if (pos < 0)
            {
                return null;
            }

            var key = new byte[32];
            var offset = pos + Signature.Length;
            for (var i = 0; i < 3; i++)
            {
                if (offset + 15 > data.Length)
                {
                    return null;
                }
                Buffer.BlockCopy(data, offset, key, i * 8, 8);
                offset += 8;
                if (!BytesEqual(data, offset, VerifyPatterns[i]))
                {
                    return null;
                }
                offset += 7;
            }

            if (offset + 8 > data.Length)
            {
                return null;
            }
            Buffer.BlockCopy(data, offset, key, 24, 8);
            return key;
        }

        /// <summary>分块读取远程模块映像（最大约 512MB，防畸形模块耗尽内存）。</summary>
        private static byte[] ReadModuleImage(IntPtr processHandle, IntPtr moduleBase, uint moduleSize)
        {
            if (moduleSize == 0 || moduleSize > 512 * 1024 * 1024)
            {
                return null;
            }

            var image = new byte[moduleSize];
            var baseAddress = moduleBase.ToInt64();
            for (var offset = 0L; offset < moduleSize; )
            {
                var chunkLength = (int)Math.Min(ModuleChunkSize, moduleSize - offset);
                var chunk = new byte[chunkLength];
                UIntPtr read;
                if (!ReadProcessMemory(processHandle, new IntPtr(baseAddress + offset), chunk, (UIntPtr)chunkLength, out read))
                {
                    return null;
                }
                Buffer.BlockCopy(chunk, 0, image, (int)offset, chunkLength);
                offset += chunkLength;
            }

            return image;
        }

        /// <summary>
        /// 反向扫描 global_config：size==13、cap==15、前 13 字节名称前缀。
        /// 返回 size 字段位置；对象基址 = pos - 16。
        /// </summary>
        private static long FindGlobalConfig(byte[] data)
        {
            for (var i = data.Length - 16; i >= 15; i -= 8)
            {
                if (BitConverter.ToUInt32(data, i) != 13)
                {
                    continue;
                }
                var cap = BitConverter.ToUInt32(data, i + 8);
                if (cap == 0 || (cap | 0xF) != 0xF)
                {
                    continue;
                }
                if (data[i - 16] == (byte)'g'
                    && data[i - 16 + 12] == (byte)'g'
                    && BytesEqualAscii(data, i - 16, "global_config"))
                {
                    return i;
                }
            }

            return -1;
        }

        private static byte[] ReadRemote(IntPtr processHandle, long address, int size)
        {
            var buffer = new byte[size];
            UIntPtr read;
            if (!ReadProcessMemory(processHandle, new IntPtr(address), buffer, (UIntPtr)size, out read))
            {
                return null;
            }
            return buffer;
        }

        private static ulong ReadUInt64(IntPtr processHandle, long address)
        {
            var raw = ReadRemote(processHandle, address, 8);
            return raw == null ? 0UL : BitConverter.ToUInt64(raw, 0);
        }

        private static uint ReadUInt32(IntPtr processHandle, long address)
        {
            var raw = ReadRemote(processHandle, address, 4);
            return raw == null ? 0U : BitConverter.ToUInt32(raw, 0);
        }

        /// <summary>读远程 std::string（SSO-aware，UTF-8）。</summary>
        private static string ReadSsoString(IntPtr processHandle, long address)
        {
            var sizeRaw = ReadRemote(processHandle, address + 16, 4);
            if (sizeRaw == null)
            {
                return null;
            }
            var size = BitConverter.ToUInt32(sizeRaw, 0);
            if (size > MaxRemoteString)
            {
                return null;
            }
            if (size <= 15)
            {
                var inline = ReadRemote(processHandle, address, 16);
                return inline == null ? null : Encoding.UTF8.GetString(inline, 0, (int)size);
            }
            var ptr = ReadUInt64(processHandle, address);
            if (ptr == 0)
            {
                return null;
            }
            var bytes = ReadRemote(processHandle, checked((long)ptr), (int)Math.Min(size, MaxRemoteString));
            return bytes == null ? null : Encoding.UTF8.GetString(bytes, 0, (int)Math.Min(size, MaxRemoteString));
        }

        /// <summary>读远程 std::string 原始字节（SSO-aware）。</summary>
        private static byte[] ReadSsoBytes(IntPtr processHandle, long address)
        {
            var sizeRaw = ReadRemote(processHandle, address + 16, 8);
            if (sizeRaw == null)
            {
                return null;
            }
            var size = BitConverter.ToUInt64(sizeRaw, 0);
            if (size == 0 || size > MaxRemoteString)
            {
                return null;
            }
            if (size <= 15)
            {
                var inline = ReadRemote(processHandle, address, 16);
                if (inline == null)
                {
                    return null;
                }
                var result = new byte[(int)size];
                Buffer.BlockCopy(inline, 0, result, 0, (int)size);
                return result;
            }
            var ptr = ReadUInt64(processHandle, address);
            if (ptr == 0)
            {
                return null;
            }
            return ReadRemote(processHandle, checked((long)ptr), (int)Math.Min(size, MaxRemoteString));
        }

        /// <summary>cfg+0x338 三级指针链 +0x18 处远程宽字符串（UTF-16 → UTF-8）。</summary>
        private static string ReadDataPath(IntPtr processHandle, long cfg)
        {
            var p1 = ReadUInt64(processHandle, cfg + 0x338);
            if (p1 == 0)
            {
                return null;
            }
            var p2 = ReadUInt64(processHandle, checked((long)p1));
            if (p2 == 0)
            {
                return null;
            }
            var p3 = ReadUInt64(processHandle, checked((long)p2));
            if (p3 == 0)
            {
                return null;
            }
            return ReadWideString(processHandle, checked((long)p3 + 0x18));
        }

        private static string ReadWideString(IntPtr processHandle, long address)
        {
            var sizeRaw = ReadRemote(processHandle, address + 16, 4);
            if (sizeRaw == null)
            {
                return null;
            }
            var charCount = BitConverter.ToUInt32(sizeRaw, 0);
            if (charCount == 0 || charCount > MaxRemoteString)
            {
                return null;
            }
            byte[] raw;
            if (charCount <= 15)
            {
                raw = ReadRemote(processHandle, address, 32);
                if (raw == null)
                {
                    return null;
                }
            }
            else
            {
                var ptr = ReadUInt64(processHandle, address);
                if (ptr == 0)
                {
                    return null;
                }
                raw = ReadRemote(processHandle, checked((long)ptr), (int)Math.Min(charCount * 2, MaxRemoteString));
                if (raw == null)
                {
                    return null;
                }
            }

            var text = Encoding.Unicode.GetString(raw);
            var nullIndex = text.IndexOf('\0');
            return nullIndex >= 0 ? text.Substring(0, nullIndex) : text;
        }

        private static byte[] HexToBytes(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return bytes;
        }

        private static int IndexOf(byte[] haystack, byte[] needle)
        {
            if (needle.Length == 0 || haystack.Length < needle.Length)
            {
                return -1;
            }
            for (var i = 0; i <= haystack.Length - needle.Length; i++)
            {
                if (BytesEqual(haystack, i, needle))
                {
                    return i;
                }
            }
            return -1;
        }

        private static bool BytesEqual(byte[] data, int offset, byte[] pattern)
        {
            if (offset < 0 || offset + pattern.Length > data.Length)
            {
                return false;
            }
            for (var i = 0; i < pattern.Length; i++)
            {
                if (data[offset + i] != pattern[i])
                {
                    return false;
                }
            }
            return true;
        }

        private static bool BytesEqualAscii(byte[] data, int offset, string ascii)
        {
            if (offset < 0 || offset + ascii.Length > data.Length)
            {
                return false;
            }
            for (var i = 0; i < ascii.Length; i++)
            {
                if (data[offset + i] != (byte)ascii[i])
                {
                    return false;
                }
            }
            return true;
        }

        private static string ToHexLower(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
            {
                builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }
            return builder.ToString();
        }

        private static string Md5Hex(string input)
        {
            using (var md5 = MD5.Create())
            {
                var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(input ?? string.Empty));
                return ToHexLower(hash);
            }
        }
    }
}
