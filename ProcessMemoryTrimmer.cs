using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace WeChatSync
{
    /// <summary>
    /// 空闲时压缩工作集：任务管理器“内存”列下降。
    /// 只做常规内存管理。
    /// </summary>
    internal static class ProcessMemoryTrimmer
    {
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);

        private const long SoftLimitBytes = 75L * 1024 * 1024;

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

        /// <summary>工作集超过软上限时强制回收并压缩工作集；用于把任务管理器内存压到 ~100MB。</summary>
        public static void MaybeTrim(long thresholdBytes = SoftLimitBytes)
        {
            try
            {
                var process = Process.GetCurrentProcess();
                process.Refresh();
                if (process.WorkingSet64 <= thresholdBytes) return;
                GC.Collect(2, GCCollectionMode.Forced, true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, true);
                Trim();
            }
            catch
            {
            }
        }

    }
}
