using System;
using System.Diagnostics;
using System.IO;

namespace WeChatSync
{
    /// <summary>
    /// Ghosting 启动尝试：调用同目录的 GhostStager.exe，以 delete-pending 映像段创建
    /// 「带 --ghosted 标记」的新进程。stager 成功时新进程在观测窗口内仍在运行，由调用方退出；
    /// 失败（exe 不存在 / stager 非零退出 / 超时）返回 false，调用方继续走正常母本启动。
    /// </summary>
    internal static class GhostLaunch
    {
        public const string GhostedFlag = "--ghosted";
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(8);

        public static bool TryLaunch(string hostExe, string extraArgs)
        {
            if (string.IsNullOrWhiteSpace(hostExe)) return false;
            try
            {
                var directory = Path.GetDirectoryName(hostExe);
                if (string.IsNullOrEmpty(directory)) return false;
                var stager = Path.Combine(directory, "GhostStager.exe");
                if (!File.Exists(stager)) return false;

                var args = "--target \"" + hostExe + "\" --args \"" + GhostedFlag
                           + (string.IsNullOrWhiteSpace(extraArgs) ? string.Empty : " " + extraArgs.Trim())
                           + "\"";
                using (var process = Process.Start(new ProcessStartInfo
                {
                    FileName = stager,
                    Arguments = args,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                }))
                {
                    if (process == null) return false;
                    if (!process.WaitForExit((int)WaitTimeout.TotalMilliseconds))
                    {
                        try { process.Kill(); } catch { }
                        return false;
                    }
                    return process.ExitCode == 0;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
