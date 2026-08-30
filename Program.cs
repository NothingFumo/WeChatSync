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

        [STAThread]
        private static void Main(string[] args)
        {
            // 先终止残留实例（升级/崩溃残留），再占互斥——否则互斥被残留实例持有，
            // 新实例 createdNew=false 直接退出，Kill 永远不执行（冗余逻辑）
            KillExistingInstances();

            using (var mutex = new Mutex(true, MutexName, out bool createdNew))
            {
                if (!createdNew)
                {
                    return; // 已有实例在运行，直接退出
                }

                var config = SyncConfig.FromEnvironment();
                Directory.CreateDirectory(config.StateDirectory);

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

                    }
                }
            }
            catch (Exception ex)
            {

            }
        }
    }
}
