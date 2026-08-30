using System;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// sqlcipher.dll 连接封装：启动授权服务器 → wcdb_authenticate →
    /// wcdb_init → wcdb_open_account → wcdb_set_my_wxid。
    /// 释放时 wcdb_shutdown 并停止授权服务器。
    /// 授权失败/初始化失败/打开失败抛出 WcdbException（带 native code）。
    /// </summary>
    internal sealed class WcdbConnection : IDisposable
    {
        /// <summary>
        /// sqlcipher.dll 全局状态锁：init/shutdown 是进程级状态，
        /// 所有 native 会话（行读取、防撤回部署）必须整段持锁串行访问。
        /// </summary>
        internal static readonly object NativeLock = new object();

        private WcdbAuthServer _authServer;
        private long _handle;
        private bool _shutdown;

        public long Handle
        {
            get { return _handle; }
        }

        public static WcdbConnection Open(string sessionDbPath, string dbKey, string wxid)
        {
            var connection = new WcdbConnection();
            try
            {
                connection._authServer = WcdbAuthServer.Start();

                var authCode = WcdbInterop.WcdbAuthenticate(
                    WcdbInterop.ToUtf8Z(connection._authServer.Token),
                    connection._authServer.Port,
                    connection._authServer.IssuedAtMs);
                if (authCode != 0)
                {
                    throw new WcdbException("wcdb_authenticate 失败", authCode);
                }

                var initCode = WcdbInterop.WcdbInit();
                if (initCode != 0)
                {
                    throw new WcdbException("WCDB 初始化失败", initCode);
                }

                long handle;
                var openCode = WcdbInterop.WcdbOpenAccount(
                    WcdbInterop.ToUtf8Z(sessionDbPath),
                    WcdbInterop.ToUtf8Z(dbKey),
                    out handle);
                if (openCode != 0 || handle <= 0)
                {
                    throw new WcdbException("WCDB 账号打开失败", openCode);
                }
                connection._handle = handle;

                if (!string.IsNullOrWhiteSpace(wxid))
                {
                    try
                    {
                        WcdbInterop.WcdbSetMyWxid(handle, WcdbInterop.ToUtf8Z(wxid));
                    }
                    catch
                    {
                        // wxid 上下文仅部分视图需要，失败不阻断
                    }
                }
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (_handle != 0 && !_shutdown)
            {
                _shutdown = true;
                try
                {
                    WcdbInterop.WcdbShutdown();
                }
                catch
                {
                }
                _handle = 0;
            }
            if (_authServer != null)
            {
                _authServer.Dispose();
                _authServer = null;
            }
        }
    }

    /// <summary>wcdb native 调用失败（携带错误码）。</summary>
    internal sealed class WcdbException : Exception
    {
        public int Code { get; private set; }

        public WcdbException(string message, int code)
            : base(message + " code=" + code)
        {
            Code = code;
        }
    }
}
