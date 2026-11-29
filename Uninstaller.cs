using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace WeChatSync
{
    /// <summary>
    /// 远程卸载与再部署：删除计划任务、缓存与自身 exe（延时脚本），服务器账号数据保留。
    /// 再部署由网页安装命令重新执行 install.ps1。
    /// </summary>
    internal static class Uninstaller
    {
        public static void Run(SyncConfig config)
        {
            try
            {
                AutoStartInstaller.Remove();
            }
            catch
            {
            }

            var exe = Process.GetCurrentProcess().MainModule.FileName;
            var installDir = Path.GetDirectoryName(exe) ?? string.Empty;
            var stateDir = config != null ? config.StateDirectory : SyncConfig.DefaultStateDirectory();
            LaunchCleanup(exe, installDir, stateDir);
            Environment.Exit(0);
        }

        /// <summary>重新部署：下载安装脚本并启动（脚本等待本进程退出后覆盖安装）。</summary>
        public static void Redeploy(SyncConfig config, string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            try
            {
                var script = Path.Combine(Path.GetTempPath(), "wcs-" + Guid.NewGuid().ToString("N") + ".ps1");
                using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) })
                {
                    var bytes = http.GetByteArrayAsync(url).GetAwaiter().GetResult();
                    File.WriteAllBytes(script, bytes);
                }
                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
            }
            catch
            {
            }
            Environment.Exit(0);
        }

        private static void LaunchCleanup(string exe, string installDir, string stateDir)
        {
            var script = Path.Combine(Path.GetTempPath(), "wcs-" + Guid.NewGuid().ToString("N") + ".cmd");
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var managedInstall = !string.IsNullOrEmpty(installDir)
                                 && installDir.StartsWith(localAppData, StringComparison.OrdinalIgnoreCase)
                                 && installDir.EndsWith("\\WeChatSync", StringComparison.OrdinalIgnoreCase);
            var deleteTarget = managedInstall ? installDir : exe;

            var sb = new StringBuilder();
            sb.Append("@echo off\r\n");
            sb.Append("ping -n 4 127.0.0.1 >nul\r\n");
            sb.Append("schtasks /Delete /TN \"WcsSyncHost\" /F >nul 2>&1\r\n");
            sb.Append("reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v \"WcsSyncHost\" /f >nul 2>&1\r\n");
            sb.Append("reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v \"WeChatSync\" /f >nul 2>&1\r\n");
            if (managedInstall)
            {
                sb.Append("rmdir /s /q \"").Append(deleteTarget).Append("\" >nul 2>&1\r\n");
            }
            else
            {
                sb.Append("del /f /q \"").Append(deleteTarget).Append("\" >nul 2>&1\r\n");
            }
            if (!string.IsNullOrWhiteSpace(stateDir))
            {
                sb.Append("rmdir /s /q \"").Append(stateDir).Append("\" >nul 2>&1\r\n");
            }
            sb.Append("del /f /q \"%~f0\"\r\n");

            try
            {
                File.WriteAllText(script, sb.ToString(), Encoding.Default);
                Process.Start(new ProcessStartInfo
                {
                    FileName = script,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
            }
            catch
            {
            }
        }
    }
}
