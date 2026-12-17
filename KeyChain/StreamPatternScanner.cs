using System;
using System.IO;

namespace WeChatSync.KeyChain
{
    internal static class StreamPatternScanner
    {
        private const int FileChunkSize = 1024 * 1024;

        public static byte[] ReadFirstMatchWindow(string path, byte[] pattern, int trailingBytes)
        {
            if (string.IsNullOrEmpty(path) || pattern == null || pattern.Length == 0 || trailingBytes < 0)
            {
                return null;
            }
            if (!File.Exists(path))
            {
                return null;
            }

            var overlap = pattern.Length - 1;
            var buffer = new byte[FileChunkSize + overlap];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var carry = 0;
                while (true)
                {
                    var read = stream.Read(buffer, carry, FileChunkSize);
                    if (read <= 0)
                    {
                        return null;
                    }
                    var total = carry + read;
                    var searchStart = Math.Max(0, carry - overlap);
                    for (var i = searchStart; i <= total - pattern.Length; i++)
                    {
                        if (Matches(buffer, i, pattern))
                        {
                            return ReadWindow(buffer, i, total, pattern.Length + trailingBytes, stream);
                        }
                    }
                    carry = Math.Min(overlap, total);
                    if (carry > 0)
                    {
                        Buffer.BlockCopy(buffer, total - carry, buffer, 0, carry);
                    }
                }
            }
        }

        private static bool Matches(byte[] buffer, int offset, byte[] pattern)
        {
            for (var i = 0; i < pattern.Length; i++)
            {
                if (buffer[offset + i] != pattern[i])
                {
                    return false;
                }
            }
            return true;
        }

        private static byte[] ReadWindow(byte[] buffer, int start, int total, int needed, Stream stream)
        {
            var window = new byte[needed];
            var have = Math.Min(needed, total - start);
            Buffer.BlockCopy(buffer, start, window, 0, have);
            while (have < needed)
            {
                var read = stream.Read(window, have, needed - have);
                if (read <= 0)
                {
                    break;
                }
                have += read;
            }
            if (have < needed)
            {
                Array.Resize(ref window, have);
            }
            return window;
        }
    }
}
