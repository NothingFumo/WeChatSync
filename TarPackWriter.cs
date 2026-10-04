using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WeChatSync
{
    /// <summary>
    /// 极简 ustar tar 打包器：把多个小文件写成一个 tar 包（服务器端解包落盘）。
    /// 只写普通文件条目（typeflag '0'），与服务器 TarExtractor 对应。
    /// 包内路径为账号相对路径（正斜杠），流式写入，内存占用与单文件大小成正比。
    /// </summary>
    public static class TarPackWriter
    {
        private const int BlockSize = 512;

        /// <summary>
        /// 把 files 打包写入 targetTarPath。
        /// </summary>
        /// <param name="files">(绝对源路径, 账号相对路径) 列表</param>
        /// <returns>写入的条目数</returns>
        public static int Write(string targetTarPath, IList<KeyValuePair<string, string>> files)
        {
            if (files == null || files.Count == 0)
            {
                return 0;
            }

            var written = 0;
            using (var output = new FileStream(targetTarPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                foreach (var pair in files)
                {
                    var source = pair.Key;
                    var name = (pair.Value ?? string.Empty).Replace('\\', '/').TrimStart('/');
                    if (name.Length == 0 || name.Length > 100)
                    {
                        continue; // 名称超长或不合法：跳过（服务器也会拒绝）
                    }

                    FileInfo info;
                    try
                    {
                        info = new FileInfo(source);
                        if (!info.Exists)
                        {
                            continue;
                        }
                    }
                    catch
                    {
                        continue;
                    }

                    var header = new byte[BlockSize];
                    var nameBytes = Encoding.UTF8.GetBytes(name);
                    Buffer.BlockCopy(nameBytes, 0, header, 0, nameBytes.Length);
                    WriteOctal(header, 100, 8, Convert.ToInt64("644", 8));   // mode
                    WriteOctal(header, 108, 8, 0);                            // uid
                    WriteOctal(header, 116, 8, 0);                            // gid
                    WriteOctal(header, 124, 12, info.Length);                 // size
                    WriteOctal(header, 136, 12, ToUnixSeconds(info.LastWriteTimeUtc));
                    header[156] = (byte)'0';                                  // typeflag 普通文件
                    Buffer.BlockCopy(Encoding.ASCII.GetBytes("ustar"), 0, header, 257, 5);

                    // checksum：chksum 字段先置空格，求和后写入
                    for (var i = 148; i < 156; i++) header[i] = (byte)' ';
                    var sum = 0;
                    for (var i = 0; i < BlockSize; i++) sum += header[i] & 0xFF;
                    WriteOctal(header, 148, 6, sum);
                    header[154] = 0;
                    header[155] = (byte)' ';

                    output.Write(header, 0, BlockSize);

                    // 数据 + 512 对齐填充
                    var remaining = info.Length;
                    var buffer = new byte[64 * 1024];
                    using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        while (remaining > 0)
                        {
                            var want = (int)Math.Min(buffer.Length, remaining);
                            var read = input.Read(buffer, 0, want);
                            if (read <= 0) break;
                            output.Write(buffer, 0, read);
                            remaining -= read;
                        }
                    }
                    var pad = (int)((BlockSize - (info.Length % BlockSize)) % BlockSize);
                    if (pad > 0)
                    {
                        output.Write(new byte[pad], 0, pad);
                    }
                    written++;
                }

                output.Write(new byte[BlockSize * 2], 0, BlockSize * 2); // 结束块
            }

            return written;
        }

        private static void WriteOctal(byte[] buffer, int offset, int length, long value)
        {
            var text = Convert.ToString(value, 8);
            if (text.Length > length - 1)
            {
                text = text.Substring(text.Length - (length - 1));
            }
            text = text.PadLeft(length - 1, '0');
            var bytes = Encoding.ASCII.GetBytes(text);
            Buffer.BlockCopy(bytes, 0, buffer, offset, bytes.Length);
            buffer[offset + length - 1] = 0;
        }

        private static long ToUnixSeconds(DateTime utc)
        {
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var seconds = (long)(utc - epoch).TotalSeconds;
            return seconds < 0 ? 0 : seconds;
        }
    }
}
