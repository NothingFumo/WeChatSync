using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace WeChatSync
{
    internal static class Program
    {
        private const string AppName = "WcsSyncHost";
        private const string LegacyAppName = "WeChatSync";
        private const string MutexName = "WcsSyncHost_SingleInstance";

        [STAThread]
        private static void Main(string[] args)
        {
            // 静默：禁止 WER/系统错误弹窗（未处理异常不弹 UI）
            ProcessHardening.SuppressErrorDialogs();

            var config = SyncConfig.FromEnvironment();
            var deploy = new ClientDeployForm(config);

            if (args != null && args.Any(a => string.Equals(a, "--bootstrap", StringComparison.OrdinalIgnoreCase)))
            {
                deploy.Bootstrap();
                return;
            }
            if (args != null && args.Any(a => string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase)))
            {
                deploy.Uninstall();
                return;
            }
            if (args != null && args.Any(a => string.Equals(a, "--purge", StringComparison.OrdinalIgnoreCase)))
            {
                deploy.Purge();
                return;
            }

            // 先终止残留实例（升级/崩溃残留），再占互斥——否则互斥被残留实例持有，
            // 新实例 createdNew=false 直接退出，Kill 永远不执行（冗余逻辑）
            KillExistingInstances();

            using (var mutex = new Mutex(true, MutexName, out bool createdNew))
            {
                if (!createdNew)
                {
                    return; // 已有实例在运行，直接退出
                }

                ProcessHardening.EnsureStateDirectory(config.StateDirectory);
                deploy.Ensure();

                using (var services = new AppServices(config))
                {
                    try
                    {
                        services.Start();
                        using (var control = new ClientControlService(config, services, deploy))
                        {
                            control.Start();
                            ProcessHardening.InstallGlobalHandlers(config);
                            Application.Run(); // 无窗口消息泵，保证常驻
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        /// <summary>
        /// 终止残留实例（升级或崩溃残留），避免两个实例同时写 checkpoint 与上传。
        /// 同时兼容改名前的 WeChatSync.exe。
        /// </summary>
        private static void KillExistingInstances()
        {
            var currentId = Process.GetCurrentProcess().Id;
            foreach (var name in new[] { AppName, LegacyAppName })
            {
                foreach (var process in Process.GetProcessesByName(name))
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
        }
    }
}
