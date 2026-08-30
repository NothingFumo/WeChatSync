using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WeChatSync
{
    internal static class Program
    {
        private const string AppName = "WeChatSync";
        private const string MutexName = "WeChatSync_SingleInstance";
        private const int AttachParentProcess = -1;

        [STAThread]
        private static void Main(string[] args)
        {
            using (var mutex = new Mutex(true, MutexName, out bool createdNew))
            {
                if (!createdNew)
                {
                    return; // 已有实例在运行，直接退出
                }

                KillExistingInstances();

                var consoleMode = args != null
                    && args.Any(a => string.Equals(a, "--console", StringComparison.OrdinalIgnoreCase));
                if (consoleMode)
                {
                    AttachConsole(AttachParentProcess);
                }

                var config = SyncConfig.FromEnvironment();
                Directory.CreateDirectory(config.StateDirectory);
                Log.Init(config.StateDirectory);
                Log.Info("WeChatSync 启动, 服务器: " + config.ServerBaseUrl + ", 微信根目录: " + config.RootSearchPath);

                EnsureAutoStart();

                using (var services = new AppServices(config))
                {
                    try
                    {
                        services.Start();
                        Application.Run(); // 无窗口消息泵，保证常驻
                    }
                    catch (Exception ex)
                    {
                        Log.Error("主循环异常", ex);
                    }
                }
            }
        }

        /// <summary>
        /// 组装各同步组件。组件随批次逐步装配。
        /// </summary>
        private static AppServices ComposeServices(SyncConfig config)
        {
            return new AppServices(config);
        }

        /// <summary>
        /// 终止残留实例（升级或崩溃残留），避免两个实例同时写 checkpoint 与上传。
        /// </summary>
        private static void KillExistingInstances()
        {
            var currentId = Process.GetCurrentProcess().Id;
            foreach (var process in Process.GetProcessesByName(AppName))
            {
                try
                {
                    if (process.Id != currentId)
                    {
                        process.Kill();
                        process.WaitForExit(5000);
                    }
                }
                catch
                {
                    // 进程可能已退出
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        /// <summary>
        /// 注册 HKCU Run 登录自启；已注册则跳过。
        /// 密钥获取与文件读取都需要微信在用户会话中运行，登录自启是正确形态。
        /// </summary>
        private static void EnsureAutoStart()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null) return;
                    var exePath = "\"" + Process.GetCurrentProcess().MainModule.FileName + "\"";
                    var current = key.GetValue(AppName) as string;
                    if (!string.Equals(current, exePath, StringComparison.OrdinalIgnoreCase))
                    {
                        key.SetValue(AppName, exePath);
                        Log.Info("已注册登录自启: " + exePath);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("注册登录自启失败: " + ex.Message);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);
    }
}
