using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace WeChatSync
{
    /// <summary>
    /// 空闲时压缩工作集：任务管理器“内存”列下降。
    /// 不隐藏进程、不改优先级、不伪造身份——只做常规内存管理。
    /// </summary>
    internal static class ProcessMemoryTrimmer
    {
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);

        public static void Trim()
        {
            try
            {
                SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
            }
            catch
            {
            }
        }

        /// <summary>每 5 分钟检查一次；仅在队列空闲时压缩工作集。</summary>
        public static void Start(Func<int> pendingCount, CancellationToken token)
        {
            var thread = new Thread(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    if (token.WaitHandle.WaitOne(TimeSpan.FromMinutes(5)))
                    {
                        return;
                    }
                    try
                    {
                        if (pendingCount() == 0)
                        {
                            Trim();
                        }
                    }
                    catch
                    {
                    }
                }
            })
            {
                IsBackground = true,
                Name = "MemoryTrim",
            };
            thread.Start();
        }
    }
}
