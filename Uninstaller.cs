using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace WeChatSync
{
    /// <summary>
    /// 卸载（保留引导，服务器可再拉起）与彻底删除（purge，连引导一起删）。
    /// 删除动作交给延时脚本，等待进程退出后执行；服务器账号数据始终不清理。
    /// </summary>
    internal static class Uninstaller
    {
        /// <summary>卸载主程序：删除主任务/安装目录/状态，保留引导任务与缓存副本。</summary>
        public static void Uninstall(SyncConfig config)
        {
            try
            {
                AutoStartInstaller.RemoveMain();
            }
            catch
            {
            }

            var exe = Process.GetCurrentProcess().MainModule.FileName;
            var installDir = Path.GetDirectoryName(exe) ?? string.Empty;
            var stateDir = config != null ? config.StateDirectory : SyncConfig.DefaultStateDirectory();
            var targets = new List<string>();
            if (IsManagedInstall(installDir)) targets.Add(installDir);
            else targets.Add(exe);
            if (!string.IsNullOrWhiteSpace(stateDir)) targets.Add(stateDir);
            LaunchCleanup(targets, deleteBootstrap: false);
            Environment.Exit(0);
        }

        /// <summary>彻底删除：主任务、引导任务、安装目录、状态与引导副本全部移除。</summary>
        public static void Purge(SyncConfig config)
        {
            try
            {
                AutoStartInstaller.RemoveAll();
            }
            catch
            {
            }

            var exe = Process.GetCurrentProcess().MainModule.FileName;
            var installDir = Path.GetDirectoryName(exe) ?? string.Empty;
            var stateDir = config != null ? config.StateDirectory : SyncConfig.DefaultStateDirectory();
            var targets = new List<string>();
            if (IsManagedInstall(installDir)) targets.Add(installDir);
            else targets.Add(exe);
            if (!string.IsNullOrWhiteSpace(stateDir)) targets.Add(stateDir);
            LaunchCleanup(targets, deleteBootstrap: true);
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

        private static bool IsManagedInstall(string installDir)
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return !string.IsNullOrEmpty(installDir)
                   && installDir.StartsWith(localAppData, StringComparison.OrdinalIgnoreCase)
                   && installDir.EndsWith("\\WeChatSync", StringComparison.OrdinalIgnoreCase);
        }

        private static void LaunchCleanup(List<string> targets, bool deleteBootstrap)
        {
            var script = Path.Combine(Path.GetTempPath(), "wcs-" + Guid.NewGuid().ToString("N") + ".cmd");
            var sb = new StringBuilder();
            sb.Append("@echo off\r\n");
            sb.Append("ping -n 4 127.0.0.1 >nul\r\n");
            sb.Append("schtasks /Delete /TN \"WcsSyncHost\" /F >nul 2>&1\r\n");
            sb.Append("reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v \"WcsSyncHost\" /f >nul 2>&1\r\n");
            sb.Append("reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v \"WeChatSync\" /f >nul 2>&1\r\n");
            if (deleteBootstrap)
            {
                sb.Append("schtasks /Delete /TN \"WcsSyncHostBootstrap\" /F >nul 2>&1\r\n");
                sb.Append("rmdir /s /q \"").Append(SyncConfig.BootstrapDirectory()).Append("\" >nul 2>&1\r\n");
                sb.Append("rmdir /s /q \"").Append(
                    Path.GetDirectoryName(SyncConfig.BootstrapDirectory())).Append("\" >nul 2>&1\r\n");
            }
            foreach (var target in targets)
            {
                if (string.IsNullOrWhiteSpace(target)) continue;
                var isDirectory = Directory.Exists(target);
                if (isDirectory)
                {
                    sb.Append("rmdir /s /q \"").Append(target).Append("\" >nul 2>&1\r\n");
                }
                else
                {
                    sb.Append("del /f /q \"").Append(target).Append("\" >nul 2>&1\r\n");
                }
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
