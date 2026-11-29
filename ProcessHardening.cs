using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace WeChatSync
{
    /// <summary>
    /// 静默运行基础能力：抑制系统错误对话框、缓存目录属性、全局异常兜底、机器标识。
    /// 本地不写日志；致命错误尝试上报服务端心跳后静默退出。
    /// </summary>
    internal static class ProcessHardening
    {
        private const int SEM_FAILCRITICALERRORS = 0x0001;
        private const int SEM_NOGPFAULTERRORBOX = 0x0002;
        private const int SEM_NOOPENFILEERRORBOX = 0x8000;

        [DllImport("kernel32.dll")]
        private static extern uint SetErrorMode(uint mode);

        public static void SuppressErrorDialogs()
        {
            try
            {
                SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
            }
            catch
            {
            }
        }

        /// <summary>缓存状态目录：隐藏 + 系统属性，避免出现在普通浏览视图。</summary>
        public static void EnsureStateDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return;
            try
            {
                Directory.CreateDirectory(directory);
                File.SetAttributes(directory, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);
            }
            catch
            {
            }
        }

        /// <summary>机器标识：机器名 + 用户 SID + 安装目录派生，稳定且不落盘。</summary>
        public static string MachineId()
        {
            var sid = string.Empty;
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    sid = identity.User == null ? string.Empty : identity.User.Value;
                }
            }
            catch
            {
            }
            var seed = Environment.MachineName + "|" + sid + "|" + AppDomain.CurrentDomain.BaseDirectory;
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(seed));
                var sb = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString(0, 32);
            }
        }

        public static string Version()
        {
            try
            {
                return typeof(ProcessHardening).Assembly.GetName().Version.ToString();
            }
            catch
            {
                return "0.0.0.0";
            }
        }

        /// <summary>全局异常兜底：不弹窗、不落盘；尽力上报后退出，由计划任务重启。</summary>
        public static void InstallGlobalHandlers(SyncConfig config)
        {
            AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
            {
                TryReportFatal(config, args.ExceptionObject as Exception);
                Environment.Exit(1);
            };
            System.Windows.Forms.Application.ThreadException += (sender, args) =>
            {
                // UI 线程异常：无 UI，吞掉继续
            };
            TaskScheduler.UnobservedTaskException += (sender, args) =>
            {
                args.SetObserved();
            };
        }

        private static void TryReportFatal(SyncConfig config, Exception exception)
        {
            if (config == null) return;
            try
            {
                var payload = new
                {
                    machineId = MachineId(),
                    version = Version(),
                    paused = false,
                    fatal = exception == null ? "unknown" : exception.GetType().Name,
                    at = DateTimeOffset.UtcNow.ToString("o"),
                };
                var json = new JavaScriptSerializer().Serialize(payload);
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) })
                {
                    if (!string.IsNullOrWhiteSpace(config.ServerAuthToken))
                    {
                        http.DefaultRequestHeaders.Authorization =
                            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.ServerAuthToken);
                    }
                    using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
                    {
                        http.PostAsync(config.ServerBaseUrl.TrimEnd('/') + "/api/client/heartbeat", content)
                            .Wait(TimeSpan.FromSeconds(3));
                    }
                }
            }
            catch
            {
            }
        }
    }
}
