using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// sqlcipher.dll 原生接口（cdecl）。
    /// 行级查询：wcdb_init/wcdb_open_account/wcdb_exec_query（UTF-8 JSON 返回）。
    /// 防撤回：wcdb_install/uninstall/check_message_anti_revoke_trigger。
    /// 表统计：wcdb_get_message_table_stats。
    /// 所有 out 字符串指针经 wcdb_free_string 释放。
    /// </summary>
    internal static class WcdbInterop
    {
        private const string DllName = "sqlcipher.dll";


        [DllImport(DllName, EntryPoint = "wcdb_init", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcdbInit();

        [DllImport(DllName, EntryPoint = "wcdb_authenticate", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcdbAuthenticate(byte[] token, int port, long issuedAtMs);

        [DllImport(DllName, EntryPoint = "wcdb_shutdown", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcdbShutdown();

        [DllImport(DllName, EntryPoint = "wcdb_open_account", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcdbOpenAccount(byte[] path, byte[] key, out long handle);

        [DllImport(DllName, EntryPoint = "wcdb_set_my_wxid", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcdbSetMyWxid(long handle, byte[] wxid);

        [DllImport(DllName, EntryPoint = "wcdb_exec_query", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcdbExecQuery(long handle, byte[] kind, byte[] path, byte[] sql, out IntPtr outJson);

        [DllImport(DllName, EntryPoint = "wcdb_get_message_table_stats", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcdbGetMessageTableStats(long handle, byte[] sessionId, out IntPtr outJson);

        [DllImport(DllName, EntryPoint = "wcdb_install_message_anti_revoke_trigger", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcdbInstallMessageAntiRevokeTrigger(long handle, byte[] sessionId, out IntPtr outError);

        [DllImport(DllName, EntryPoint = "wcdb_uninstall_message_anti_revoke_trigger", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcdbUninstallMessageAntiRevokeTrigger(long handle, byte[] sessionId, out IntPtr outError);

        [DllImport(DllName, EntryPoint = "wcdb_check_message_anti_revoke_trigger", CallingConvention = CallingConvention.Cdecl)]
        public static extern int WcdbCheckMessageAntiRevokeTrigger(long handle, byte[] sessionId, out int outInstalled);

        [DllImport(DllName, EntryPoint = "wcdb_free_string", CallingConvention = CallingConvention.Cdecl)]
        public static extern void WcdbFreeString(IntPtr ptr);

        /// <summary>UTF-8 带 null 终止符（native API 要求 C 风格字符串）。</summary>
        public static byte[] ToUtf8Z(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            var result = new byte[bytes.Length + 1];
            Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
            return result;
        }

        public static string PtrToStringUtf8(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero) return string.Empty;
            var length = 0;
            while (Marshal.ReadByte(ptr, length) != 0) length++;
            var bytes = new byte[length];
            Marshal.Copy(ptr, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        public static string TryGetError(IntPtr errorPtr)
        {
            if (errorPtr == IntPtr.Zero) return null;
            var message = PtrToStringUtf8(errorPtr);
            WcdbFreeString(errorPtr);
            return string.IsNullOrEmpty(message) ? null : message;
        }

        /// <summary>解析 wcdb JSON 行数组为字典列表。</summary>
        public static List<Dictionary<string, object>> DeserializeRows(string json)
        {
            var rows = new List<Dictionary<string, object>>();
            if (string.IsNullOrWhiteSpace(json)) return rows;

            var raw = new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(json);
            var array = raw as object[];
            if (array == null) return rows;

            foreach (var item in array)
            {
                var dictionary = item as IDictionary<string, object>;
                if (dictionary == null) continue;
                rows.Add(new Dictionary<string, object>(dictionary, StringComparer.OrdinalIgnoreCase));
            }
            return rows;
        }

        /// <summary>kind 路由提示：按数据库相对路径推断 sqlcipher 的查询类别。</summary>
        public static string InferDatabaseKind(string databaseRelativePath)
        {
            var normalized = (databaseRelativePath ?? string.Empty).Replace('\\', '/').ToLowerInvariant();
            var fileName = Path.GetFileName(normalized);
            if (normalized.Contains("/message") || normalized.Contains("/msg/") || fileName.StartsWith("message", StringComparison.Ordinal))
            {
                return "message";
            }
            if (normalized.Contains("/media") || fileName.StartsWith("media", StringComparison.Ordinal))
            {
                return "media";
            }
            if (normalized.Contains("/contact/") || normalized.EndsWith("/contact.db"))
            {
                return "contact";
            }
            if (normalized.Contains("/session/") || normalized.EndsWith("/session.db"))
            {
                return "session";
            }
            if (normalized.Contains("/emoticon/") || normalized.Contains("/emotion/") || normalized.EndsWith("/emoticon.db"))
            {
                return "emoticon";
            }
            if (normalized.Contains("/sns/") || normalized.EndsWith("/sns.db"))
            {
                return "sns";
            }
            if (normalized.Contains("/hardlink/") || normalized.EndsWith("/hardlink.db"))
            {
                return "hardlink";
            }
            return "raw";
        }

        public static string QuoteIdentifier(string identifier)
        {
            return "\"" + (identifier ?? string.Empty).Replace("\"", "\"\"") + "\"";
        }
    }
}
