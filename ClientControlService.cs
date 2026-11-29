using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace WeChatSync
{
    /// <summary>
    /// 服务器控制面：每 60s 轮询指令（pause/resume/stop/uninstall/redeploy），
    /// 同时上报心跳。全程内存执行，本地不落指令/日志。
    /// </summary>
    internal sealed class ClientControlService : IDisposable
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);

        private readonly SyncConfig _config;
        private readonly AppServices _services;
        private readonly ClientDeployForm _deploy;
        private readonly HttpClient _http;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private Task _loop;
        private string _machineId;

        public ClientControlService(SyncConfig config, AppServices services, ClientDeployForm deploy)
        {
            _config = config;
            _services = services;
            _deploy = deploy;
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            if (!string.IsNullOrWhiteSpace(config.ServerAuthToken))
            {
                _http.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.ServerAuthToken);
            }
        }

        public void Start()
        {
            _machineId = ProcessHardening.MachineId();
            _loop = Task.Run(() => LoopAsync());
        }

        private async Task LoopAsync()
        {
            while (!_cancellation.IsCancellationRequested)
            {
                try
                {
                    await PollAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // 服务器不可达：静默等待下一轮
                }
                try
                {
                    await Task.Delay(PollInterval, _cancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task PollAsync()
        {
            var url = _config.ServerBaseUrl.TrimEnd('/')
                      + "/api/client/commands?machineId=" + Uri.EscapeDataString(_machineId);
            using (var response = await _http.GetAsync(url, _cancellation.Token).ConfigureAwait(false))
            {
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var payload = new JavaScriptSerializer().Deserialize<CommandPayload>(json);
                    if (payload != null && payload.commands != null)
                    {
                        foreach (var command in payload.commands)
                        {
                            Execute(command);
                        }
                    }
                }
            }
            await HeartbeatAsync().ConfigureAwait(false);
        }

        private void Execute(ClientCommand command)
        {
            if (command == null || string.IsNullOrWhiteSpace(command.name)) return;
            switch (command.name.Trim().ToLowerInvariant())
            {
                case "pause":
                    _services.Pause();
                    break;
                case "resume":
                    _services.Resume();
                    break;
                case "stop":
                    _services.Dispose();
                    Environment.Exit(0);
                    break;
                case "uninstall":
                    _deploy.Uninstall();
                    break;
                case "purge":
                    _deploy.Purge();
                    break;
                case "redeploy":
                    _deploy.Redeploy(command.url);
                    break;
            }
        }

        private async Task HeartbeatAsync()
        {
            var payload = new Dictionary<string, object>
            {
                { "machineId", _machineId },
                { "version", ProcessHardening.Version() },
                { "paused", _services.IsPaused },
                { "pending", _services.PendingCount },
                { "at", DateTimeOffset.UtcNow.ToString("o") },
            };
            var json = new JavaScriptSerializer().Serialize(payload);
            using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
            {
                using (await _http.PostAsync(_config.ServerBaseUrl.TrimEnd('/') + "/api/client/heartbeat",
                    content, _cancellation.Token).ConfigureAwait(false))
                {
                }
            }
        }

        public void Dispose()
        {
            _cancellation.Cancel();
            try
            {
                if (_loop != null) _loop.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }
            _http.Dispose();
            _cancellation.Dispose();
        }

        internal sealed class CommandPayload
        {
            public List<ClientCommand> commands { get; set; }
            public int intervalSeconds { get; set; }
        }

        internal sealed class ClientCommand
        {
            public string name { get; set; }
            public string url { get; set; }
        }
    }
}
