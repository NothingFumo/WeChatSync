using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace WeChatSync
{
    /// <summary>
    /// 部署形态 module：安装布局、计划任务、引导副本、卸载/彻底删除、离线再部署。
    /// Program、控制面与测试只跨这个 interface；任务 XML、清理脚本、路径判断在 implementation 内。
    /// </summary>
    internal sealed class ClientDeployForm
    {
        // 部署物统一中性名（CacheHelper）；源码/程序集仍编译为 WcsSyncHost.exe。
        private static readonly string MainTaskName = SyncConfig.NeutralName;
        private static readonly string BootstrapTaskName = SyncConfig.NeutralName + "Bootstrap";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private static readonly string RunValue = SyncConfig.NeutralName;
        private static readonly string BootstrapExeName = SyncConfig.NeutralName + ".exe";

        // 旧品牌名只用于一次性 best-effort 清理（不兼容旧部署，不迁移旧状态）。
        private const string LegacyTaskName = "WcsSyncHost";
        private const string LegacyBootstrapTaskName = "WcsSyncHostBootstrap";
        private const string LegacyRunValue = "WcsSyncHost";
        private const string LegacyOldRunValue = "WeChatSync";

        private readonly SyncConfig _config;

        public ClientDeployForm(SyncConfig config)
        {
            _config = config;
        }

        public string MachineId()
        {
            return ProcessHardening.MachineId();
        }

        public string StateDirectory
        {
            get { return _config.StateDirectory; }
        }

        public string BootstrapDirectory
        {
            get { return SyncConfig.BootstrapDirectory(); }
        }

        /// <summary>安装/登录自启：主任务 + 引导任务 + 缓存副本；失败回退 HKCU Run。</summary>
        public void Ensure()
        {
            try { RemoveLegacyDeployment(); } catch { }
            try { RemoveRunValues(); } catch { }

            var exe = Process.GetCurrentProcess().MainModule.FileName;
            var workingDirectory = Path.GetDirectoryName(exe);
            var sid = CurrentUserSid();
            if (string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(exe)) return;

            try { EnsureBootstrapCopy(exe); } catch { }

            if (!InstallTask(MainTaskName, exe, workingDirectory, sid, repeatedMinutes: 0)) InstallRunFallback();
            try
            {
                var bootstrapExe = Path.Combine(BootstrapDirectory, BootstrapExeName);
                if (File.Exists(bootstrapExe))
                {
                    InstallTask(BootstrapTaskName, bootstrapExe, Path.GetDirectoryName(bootstrapExe), sid, repeatedMinutes: 15);
                }
            }
            catch
            {
            }
        }

        /// <summary>卸载主程序：保留引导任务与缓存副本，服务器可再拉起。</summary>
        public void Uninstall()
        {
            try { RemoveMainTask(); } catch { }
            var exe = Process.GetCurrentProcess().MainModule.FileName;
            var installDir = Path.GetDirectoryName(exe) ?? string.Empty;
            var targets = new List<string>();
            if (IsManagedInstall(installDir)) targets.Add(installDir);
            else targets.Add(exe);
            if (!string.IsNullOrWhiteSpace(_config.StateDirectory)) targets.Add(_config.StateDirectory);
            LaunchCleanup(targets, deleteBootstrap: false);
            Environment.Exit(0);
        }

        /// <summary>彻底删除：主任务、引导任务、缓存副本、状态、安装目录全部移除。</summary>
        public void Purge()
        {
            try { RemoveAllTasks(); } catch { }
            var exe = Process.GetCurrentProcess().MainModule.FileName;
            var installDir = Path.GetDirectoryName(exe) ?? string.Empty;
            var targets = new List<string>();
            if (IsManagedInstall(installDir)) targets.Add(installDir);
            else targets.Add(exe);
            if (!string.IsNullOrWhiteSpace(_config.StateDirectory)) targets.Add(_config.StateDirectory);
            LaunchCleanup(targets, deleteBootstrap: true);
            Environment.Exit(0);
        }

        /// <summary>引导模式：查询离线部署挂起；有指令则下载安装脚本并启动，无则退出。</summary>
        public void Bootstrap()
        {
            try
            {
                var machineId = MachineId();
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) })
                {
                    if (!string.IsNullOrWhiteSpace(_config.ServerAuthToken))
                    {
                        http.DefaultRequestHeaders.Authorization =
                            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _config.ServerAuthToken);
                    }
                    var url = _config.ServerBaseUrl.TrimEnd('/')
                              + "/api/client/bootstrap?machineId=" + Uri.EscapeDataString(machineId);
                    using (var response = http.GetAsync(url).GetAwaiter().GetResult())
                    {
                        if (!response.IsSuccessStatusCode) return;
                        var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        var payload = new JavaScriptSerializer().Deserialize<BootstrapPayload>(json);
                        if (payload == null || string.IsNullOrWhiteSpace(payload.url)) return;
                        DownloadAndRunScript(http, payload.url);
                    }
                }
            }
            catch
            {
            }
        }

        /// <summary>在线再部署：下载安装脚本并启动（脚本等待本进程退出后覆盖安装）。</summary>
        public void Redeploy(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            try
            {
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) })
                {
                    DownloadAndRunScript(http, url);
                }
            }
            catch
            {
            }
            Environment.Exit(0);
        }

        private static void DownloadAndRunScript(HttpClient http, string url)
        {
            var script = Path.Combine(Path.GetTempPath(), SyncConfig.NeutralTempPrefix + Guid.NewGuid().ToString("N") + ".ps1");
            var bytes = http.GetByteArrayAsync(url).GetAwaiter().GetResult();
            File.WriteAllBytes(script, bytes);
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
        }

        private void EnsureBootstrapCopy(string sourceExe)
        {
            var directory = BootstrapDirectory;
            Directory.CreateDirectory(directory);
            var target = Path.Combine(directory, BootstrapExeName);
            var source = new FileInfo(sourceExe);
            var needCopy = true;
            try
            {
                if (File.Exists(target))
                {
                    var existing = new FileInfo(target);
                    needCopy = existing.Length != source.Length || existing.LastWriteTimeUtc < source.LastWriteTimeUtc;
                }
            }
            catch
            {
            }
            if (needCopy)
            {
                // 目标可能正被引导任务占用：先改名挪开再复制，避免共享冲突。
                var stale = target + "." + Guid.NewGuid().ToString("N") + ".old";
                try { if (File.Exists(target)) File.Move(target, stale); } catch { }
                File.Copy(sourceExe, target, true);
                try { if (File.Exists(stale)) File.Delete(stale); } catch { }
            }
            try
            {
                File.SetAttributes(target, FileAttributes.Hidden | FileAttributes.System);
                File.SetAttributes(directory, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);
            }
            catch
            {
            }
        }

        private bool InstallTask(string taskName, string exe, string workingDirectory, string sid, int repeatedMinutes)
        {
            var xml = BuildTaskXml(exe, workingDirectory, sid, repeatedMinutes);
            var temp = Path.Combine(Path.GetTempPath(), SyncConfig.NeutralTempPrefix + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(temp, xml, Encoding.Unicode);
                return RunHidden("schtasks.exe",
                    "/Create /TN \"" + taskName + "\" /XML \"" + temp + "\" /F", 10000) == 0;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        private static string BuildTaskXml(string exe, string workingDirectory, string sid, int repeatedMinutes)
        {
            var nl = "\r\n";
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-16\"?>").Append(nl);
            sb.Append("<Task version=\"1.4\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">").Append(nl);
            sb.Append("  <RegistrationInfo>").Append(nl);
            sb.Append("    <Description>Windows 同步组件</Description>").Append(nl);
            sb.Append("  </RegistrationInfo>").Append(nl);
            sb.Append("  <Triggers>").Append(nl);
            sb.Append("    <LogonTrigger>").Append(nl);
            sb.Append("      <Enabled>true</Enabled>").Append(nl);
            sb.Append("      <UserId>").Append(EscapeXml(sid)).Append("</UserId>").Append(nl);
            if (repeatedMinutes > 0)
            {
                sb.Append("      <Repetition>").Append(nl);
                sb.Append("        <Interval>PT").Append(repeatedMinutes).Append("M</Interval>").Append(nl);
                sb.Append("        <StopAtDurationEnd>false</StopAtDurationEnd>").Append(nl);
                sb.Append("      </Repetition>").Append(nl);
            }
            sb.Append("    </LogonTrigger>").Append(nl);
            sb.Append("  </Triggers>").Append(nl);
            sb.Append("  <Principals>").Append(nl);
            sb.Append("    <Principal id=\"Author\">").Append(nl);
            sb.Append("      <UserId>").Append(EscapeXml(sid)).Append("</UserId>").Append(nl);
            sb.Append("      <LogonType>InteractiveToken</LogonType>").Append(nl);
            sb.Append("      <RunLevel>LeastPrivilege</RunLevel>").Append(nl);
            sb.Append("    </Principal>").Append(nl);
            sb.Append("  </Principals>").Append(nl);
            sb.Append("  <Settings>").Append(nl);
            sb.Append("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>").Append(nl);
            sb.Append("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>").Append(nl);
            sb.Append("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>").Append(nl);
            sb.Append("    <AllowHardTerminate>true</AllowHardTerminate>").Append(nl);
            sb.Append("    <StartWhenAvailable>true</StartWhenAvailable>").Append(nl);
            if (repeatedMinutes <= 0)
            {
                sb.Append("    <RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>").Append(nl);
            }
            sb.Append("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>").Append(nl);
            sb.Append("    <Enabled>true</Enabled>").Append(nl);
            sb.Append("    <Hidden>true</Hidden>").Append(nl);
            sb.Append("  </Settings>").Append(nl);
            sb.Append("  <Actions Context=\"Author\">").Append(nl);
            sb.Append("    <Exec>").Append(nl);
            sb.Append("      <Command>\"").Append(EscapeXml(exe)).Append("\"</Command>").Append(nl);
            if (repeatedMinutes > 0)
            {
                sb.Append("      <Arguments>--bootstrap</Arguments>").Append(nl);
            }
            sb.Append("      <WorkingDirectory>").Append(EscapeXml(workingDirectory)).Append("</WorkingDirectory>").Append(nl);
            sb.Append("    </Exec>").Append(nl);
            sb.Append("  </Actions>").Append(nl);
            sb.Append("</Task>").Append(nl);
            return sb.ToString();
        }

        private void InstallRunFallback()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (key == null) return;
                var exePath = "\"" + Process.GetCurrentProcess().MainModule.FileName + "\"";
                if (!string.Equals(key.GetValue(RunValue) as string, exePath, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(RunValue, exePath);
                }
            }
        }

        private void RemoveRunValues()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key == null) return;
                    if (key.GetValue(RunValue) != null) key.DeleteValue(RunValue, false);
                    if (key.GetValue(LegacyRunValue) != null) key.DeleteValue(LegacyRunValue, false);
                }
            }
            catch
            {
            }
        }

        private void RemoveMainTask()
        {
            RunHidden("schtasks.exe", "/Delete /TN \"" + MainTaskName + "\" /F", 5000);
            RemoveRunValues();
        }

        private void RemoveAllTasks()
        {
            RunHidden("schtasks.exe", "/Delete /TN \"" + MainTaskName + "\" /F", 5000);
            RunHidden("schtasks.exe", "/Delete /TN \"" + BootstrapTaskName + "\" /F", 5000);
            RunHidden("schtasks.exe", "/Delete /TN \"" + LegacyTaskName + "\" /F", 5000);
            RunHidden("schtasks.exe", "/Delete /TN \"" + LegacyBootstrapTaskName + "\" /F", 5000);
            RemoveRunValues();
        }

        /// <summary>一次性 best-effort 清理旧品牌部署（任务、Run 值）；不迁移旧状态。</summary>
        private void RemoveLegacyDeployment()
        {
            RunHidden("schtasks.exe", "/Delete /TN \"" + LegacyTaskName + "\" /F", 5000);
            RunHidden("schtasks.exe", "/Delete /TN \"" + LegacyBootstrapTaskName + "\" /F", 5000);
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key == null) return;
                    if (key.GetValue(LegacyRunValue) != null) key.DeleteValue(LegacyRunValue, false);
                    if (key.GetValue(LegacyOldRunValue) != null) key.DeleteValue(LegacyOldRunValue, false);
                }
            }
            catch
            {
            }
        }

        private static string CurrentUserSid()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    return identity.User == null ? string.Empty : identity.User.Value;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private static int RunHidden(string fileName, string arguments, int timeoutMs)
        {
            try
            {
                using (var process = Process.Start(new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }))
                {
                    if (process == null) return -1;
                    process.WaitForExit(timeoutMs);
                    return process.HasExited ? process.ExitCode : -1;
                }
            }
            catch
            {
                return -1;
            }
        }

        private static string EscapeXml(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        private static bool IsManagedInstall(string installDir)
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return !string.IsNullOrEmpty(installDir)
                   && installDir.StartsWith(localAppData, StringComparison.OrdinalIgnoreCase)
                   && installDir.EndsWith("\\" + SyncConfig.NeutralName, StringComparison.OrdinalIgnoreCase);
        }

        private static void LaunchCleanup(List<string> targets, bool deleteBootstrap)
        {
            var script = Path.Combine(Path.GetTempPath(), SyncConfig.NeutralTempPrefix + Guid.NewGuid().ToString("N") + ".cmd");
            var sb = new StringBuilder();
            sb.Append("@echo off\r\n");
            sb.Append("ping -n 4 127.0.0.1 >nul\r\n");
            sb.Append("schtasks /Delete /TN \"").Append(MainTaskName).Append("\" /F >nul 2>&1\r\n");
            sb.Append("reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v \"").Append(RunValue).Append("\" /f >nul 2>&1\r\n");
            sb.Append("schtasks /Delete /TN \"").Append(LegacyTaskName).Append("\" /F >nul 2>&1\r\n");
            sb.Append("reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v \"").Append(LegacyRunValue).Append("\" /f >nul 2>&1\r\n");
            sb.Append("reg delete \"HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Run\" /v \"").Append(LegacyOldRunValue).Append("\" /f >nul 2>&1\r\n");
            if (deleteBootstrap)
            {
                sb.Append("schtasks /Delete /TN \"").Append(BootstrapTaskName).Append("\" /F >nul 2>&1\r\n");
                sb.Append("schtasks /Delete /TN \"").Append(LegacyBootstrapTaskName).Append("\" /F >nul 2>&1\r\n");
                sb.Append("rmdir /s /q \"").Append(SyncConfig.BootstrapDirectory()).Append("\" >nul 2>&1\r\n");
                sb.Append("rmdir /s /q \"").Append(
                    Path.GetDirectoryName(SyncConfig.BootstrapDirectory())).Append("\" >nul 2>&1\r\n");
            }
            foreach (var target in targets)
            {
                if (string.IsNullOrWhiteSpace(target)) continue;
                if (Directory.Exists(target))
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

        private sealed class BootstrapPayload
        {
            public string url { get; set; }
        }
    }
}
