using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace WeChatSync
{
    /// <summary>
    /// 自启与自愈：HKCU 计划任务（登录触发 + 失败重启），无需管理员。
    /// 失败时回退 HKCU Run，保证至少登录自启。
    /// </summary>
    internal static class AutoStartInstaller
    {
        private const string TaskName = "WcsSyncHost";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "WcsSyncHost";
        private const string LegacyRunValue = "WeChatSync";

        public static void Ensure()
        {
            try
            {
                RemoveLegacyRunValues();
            }
            catch
            {
            }
            try
            {
                if (InstallScheduledTask()) return;
            }
            catch
            {
            }
            try
            {
                InstallRunFallback();
            }
            catch
            {
            }
        }

        private static bool InstallScheduledTask()
        {
            var exe = Process.GetCurrentProcess().MainModule.FileName;
            var workingDirectory = Path.GetDirectoryName(exe);
            var sid = CurrentUserSid();
            if (string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(exe)) return false;

            var xml = BuildTaskXml(exe, workingDirectory, sid);
            var temp = Path.Combine(Path.GetTempPath(), "wcs-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(temp, xml, Encoding.Unicode);
                var exitCode = RunHidden("schtasks.exe",
                    "/Create /TN \"" + TaskName + "\" /XML \"" + temp + "\" /F", 10000);
                return exitCode == 0;
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }
        }

        private static string BuildTaskXml(string exe, string workingDirectory, string sid)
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
            sb.Append("    <RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>").Append(nl);
            sb.Append("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>").Append(nl);
            sb.Append("    <Enabled>true</Enabled>").Append(nl);
            sb.Append("    <Hidden>true</Hidden>").Append(nl);
            sb.Append("  </Settings>").Append(nl);
            sb.Append("  <Actions Context=\"Author\">").Append(nl);
            sb.Append("    <Exec>").Append(nl);
            sb.Append("      <Command>\"").Append(EscapeXml(exe)).Append("\"</Command>").Append(nl);
            sb.Append("      <WorkingDirectory>").Append(EscapeXml(workingDirectory)).Append("</WorkingDirectory>").Append(nl);
            sb.Append("    </Exec>").Append(nl);
            sb.Append("  </Actions>").Append(nl);
            sb.Append("</Task>").Append(nl);
            return sb.ToString();
        }

        private static void InstallRunFallback()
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

        private static void RemoveLegacyRunValues()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (key == null) return;
                if (key.GetValue(LegacyRunValue) != null) key.DeleteValue(LegacyRunValue, false);
                if (key.GetValue(RunValue) != null && !TaskExists()) key.DeleteValue(RunValue, false);
            }
        }

        private static bool TaskExists()
        {
            return RunHidden("schtasks.exe", "/Query /TN \"" + TaskName + "\"", 5000) == 0;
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

        /// <summary>卸载时删除计划任务与 Run 回退项。</summary>
        public static void Remove()
        {
            RunHidden("schtasks.exe", "/Delete /TN \"" + TaskName + "\" /F", 5000);
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key != null)
                    {
                        if (key.GetValue(RunValue) != null) key.DeleteValue(RunValue, false);
                        if (key.GetValue(LegacyRunValue) != null) key.DeleteValue(LegacyRunValue, false);
                    }
                }
            }
            catch
            {
            }
        }
    }
}
