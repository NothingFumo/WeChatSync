using System;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// 微信库 SQL 共享辅助：标识符引用与密钥错误码判定。
    /// 账号目录与数据库文件定位归 AccountLayout。
    /// </summary>
    internal static class WeChatLibrary
    {
        /// <summary>
        /// SQLite 主错误码 26（SQLITE_NOTADB）表示密钥无法解密库头；只有这种情况才应判定密钥失效。
        /// SQLITE_BUSY(5)/LOCKED(6)/IOERR(10)/CORRUPT(11) 以及连接失效(-1) 都属于可重试的读取失败。
        /// </summary>
        public static bool IsKeyFailure(int sqliteCode)
        {
            return (sqliteCode & 0xFF) == 26;
        }

        /// <summary>SQL 标识符引用（双引号转义）。</summary>
        public static string QuoteIdentifier(string identifier)
        {
            return "\"" + (identifier ?? string.Empty).Replace("\"", "\"\"") + "\"";
        }
    }
}
