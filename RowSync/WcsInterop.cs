using System;
using System.Runtime.InteropServices;
using System.Text;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// wcs_native.dll（自研 WCDB 桥，链接 WCDB.dll）P/Invoke。
    /// 行级同步最小功能集：打开加密库、表清单、rowid 增量读取。
    /// 所有 out 字符串指针经 wcs_free_string 释放；native 访问须持
    /// <see cref="WcsConnection.NativeLock"/> 串行化。
    /// </summary>
    internal static class WcsInterop
    {
        private const string DllName = "wcs_native.dll";

        [DllImport(DllName, EntryPoint = "wcs_init", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcsInit();

        [DllImport(DllName, EntryPoint = "wcs_shutdown", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcsShutdown();

        [DllImport(DllName, EntryPoint = "wcs_open_account", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcsOpenAccount(string sessionDbPath, string hexKey, out long handle);

        [DllImport(DllName, EntryPoint = "wcs_close_account", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcsCloseAccount(long handle);

        [DllImport(DllName, EntryPoint = "wcs_list_tables", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcsListTables(long handle, string dbPath, out IntPtr outJson);

        [DllImport(DllName, EntryPoint = "wcs_read_rows", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcsReadRows(long handle, string dbPath, string table, long afterRowid, int limit, out IntPtr outJson);

        [DllImport(DllName, EntryPoint = "wcs_free_string", CallingConvention = CallingConvention.Cdecl)]
        public static extern void WcsFreeString(IntPtr ptr);

        public static string PtrToStringUtf8(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return string.Empty;
            var length = 0;
            while (Marshal.ReadByte(ptr, length) != 0) length++;
            var bytes = new byte[length];
            Marshal.Copy(ptr, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }
    }

    /// <summary>
    /// WCDB 桥连接封装：open/close 生命周期。
    /// wcdb 连接非线程安全，所有 native 会话须整段持 <see cref="NativeLock"/>。
    /// </summary>
    internal sealed class WcsConnection : IDisposable
    {
        /// <summary>native 全局串行化锁（桥内部亦有互斥，此处保证会话级原子性）。</summary>
        internal static readonly object NativeLock = new object();

        private long _handle;
        private bool _closed;

        public long Handle
        {
            get { return _handle; }
        }

        public static WcsConnection Open(string sessionDbPath, string dbKey)
        {
            var connection = new WcsConnection();
            try
            {
                long handle;
                var code = WcsInterop.WcsOpenAccount(sessionDbPath, dbKey, out handle);
                if (code != 0 || handle <= 0)
                {
                    throw new WcsException("WCDB 账号打开失败", code);
                }
                connection._handle = handle;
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
            if (_handle != 0 && !_closed)
            {
                _closed = true;
                try
                {
                    WcsInterop.WcsCloseAccount(_handle);
                }
                catch
                {
                }
                _handle = 0;
            }
        }
    }

    /// <summary>wcs native 调用失败（携带错误码）。</summary>
    internal sealed class WcsException : Exception
    {
        public int Code { get; private set; }

        public WcsException(string message, int code)
            : base(message + " code=" + code)
        {
            Code = code;
        }
    }
}
