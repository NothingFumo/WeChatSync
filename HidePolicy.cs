using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace WeChatSync
{
    /// <summary>
    /// 进程隐藏策略：把自己写入机器级 hide.pids，供 AppInit 注入的 DLL 过滤 NtQuerySystemInformation。
    /// 仅在安装后的目录存在时生效；文件读写失败不阻断同步。
    /// </summary>
    internal static class HidePolicy
    {
        private static readonly object Gate = new object();

        public static string PolicyDirectory
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), SyncConfig.NeutralName); }
        }

        public static string PolicyPath
        {
            get { return Path.Combine(PolicyDirectory, "hide.pids"); }
        }

        public static bool Register(int pid)
        {
            return Update(pid, add: true);
        }

        public static bool Unregister(int pid)
        {
            return Update(pid, add: false);
        }

        private static bool Update(int pid, bool add)
        {
            if (pid <= 0) return false;
            try
            {
                lock (Gate)
                {
                    if (!Directory.Exists(PolicyDirectory)) return false;
                    var pids = new HashSet<int>();
                    if (File.Exists(PolicyPath))
                    {
                        foreach (var line in File.ReadAllLines(PolicyPath))
                        {
                            int existing;
                            if (int.TryParse(line.Trim(), out existing) && existing > 0) pids.Add(existing);
                        }
                    }
                    if (add)
                    {
                        // 异常退出/强杀会留下过期 PID；PID 被系统回收后残留条目会误伤无辜进程。
                        // 只在登记新实例时清理已不存在的 PID，避免 Unregister 误删其他存活实例。
                        pids.RemoveWhere(existing => existing != pid && !IsAlive(existing));
                    }
                    var changed = add ? pids.Add(pid) : pids.Remove(pid);
                    if (!changed) return false;
                    var text = pids.Count == 0 ? string.Empty : string.Join("\n", pids.OrderBy(p => p)) + "\n";
                    var temp = PolicyPath + ".tmp";
                    File.WriteAllText(temp, text, new UTF8Encoding(false));
                    if (File.Exists(PolicyPath)) File.Delete(PolicyPath);
                    File.Move(temp, PolicyPath);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>当前进程退出前清理自己的 PID（异常退出由安装器/下次启动忽略过期 PID）。</summary>
        public static void UnregisterSelf()
        {
            try { Unregister(Process.GetCurrentProcess().Id); } catch { }
        }

        private static bool IsAlive(int pid)
        {
            try
            {
                using (var process = Process.GetProcessById(pid))
                {
                    return !process.HasExited;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
