using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// sqlcipher.dll 运行时授权握手服务器（WeFlow NativeProtection 语义）：
    /// 随机 24 字节 hex token + 127.0.0.1 临时端口，接收 DLL 发来的
    /// "wcdb_native_init\twcdb\t\tv1\t&lt;token&gt;\n"，校验 mode/token/180s 过期后回 "OK\n"。
    /// 授权前 wcdb_init 返回 -1006。
    /// </summary>
    internal sealed class WcdbAuthServer : IDisposable
    {
        private const string Mode = "wcdb_native_init";
        private const int AuthTtlMs = 180000;

        private readonly TcpListener _listener;
        private readonly string _token;
        private readonly long _issuedAtMs;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private Task _acceptLoop;

        private WcdbAuthServer(TcpListener listener, string token, long issuedAtMs, int port)
        {
            _listener = listener;
            _token = token;
            _issuedAtMs = issuedAtMs;
            Port = port;
        }

        public int Port { get; private set; }
        public string Token { get { return _token; } }
        public long IssuedAtMs { get { return _issuedAtMs; } }

        public static WcdbAuthServer Start()
        {
            var tokenBytes = new byte[24];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(tokenBytes);
            }
            var token = ToHexLower(tokenBytes);
            var issuedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var server = new WcdbAuthServer(listener, token, issuedAtMs, port);
            server._acceptLoop = Task.Run(() => server.AcceptLoop());
            return server;
        }

        private async Task AcceptLoop()
        {
            while (!_cancellation.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch
                {
                    break; // 监听器已停止
                }
                // 授权请求一次性完成，独立任务处理防阻塞
                var authTask = Task.Run(() => HandleClient(client));
            }
        }

        private void HandleClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 5000;
                    var stream = client.GetStream();
                    var buffer = new byte[4096];
                    var line = new StringBuilder();
                    while (true)
                    {
                        var read = stream.Read(buffer, 0, buffer.Length);
                        if (read <= 0) break;
                        var chunk = Encoding.UTF8.GetString(buffer, 0, read);
                        var newline = chunk.IndexOf('\n');
                        if (newline >= 0)
                        {
                            line.Append(chunk, 0, newline);
                            break;
                        }
                        line.Append(chunk);
                        if (line.Length > 4096) break;
                    }

                    var response = Evaluate(line.ToString().Trim());
                    var responseBytes = Encoding.UTF8.GetBytes(response);
                    stream.Write(responseBytes, 0, responseBytes.Length);
                }
                catch
                {
                    // 连接异常直接关闭
                }
            }
        }

        private string Evaluate(string request)
        {
            var parts = request.Split('\t');
            var command = parts.Length > 0 ? parts[0] : string.Empty;
            var token = parts.Length > 4 ? parts[4] : string.Empty;

            if (command != Mode)
            {
                return "ERR:mode_mismatch\n";
            }
            if (token != _token)
            {
                return "ERR:token_mismatch\n";
            }
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _issuedAtMs > AuthTtlMs)
            {
                return "ERR:expired\n";
            }
            return "OK\n";
        }

        private static string ToHexLower(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
            {
                builder.Append(b.ToString("x2"));
            }
            return builder.ToString();
        }

        public void Dispose()
        {
            _cancellation.Cancel();
            try
            {
                _listener.Stop();
            }
            catch
            {
            }
            _cancellation.Dispose();
        }
    }
}
