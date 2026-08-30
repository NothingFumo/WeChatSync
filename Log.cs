using System;
using System.IO;

namespace WeChatSync
{
    /// <summary>
    /// 文件日志：写入状态目录 logs\WeChatSync.log，超过 10MB 轮转。
    /// 日志失败不阻断主流程。
    /// </summary>
    public static class Log
    {
        private static readonly object SyncRoot = new object();
        private static string _directory;
        private static string _logPath;

        public static void Init(string stateDirectory)
        {
            _directory = Path.Combine(stateDirectory, "logs");
            _logPath = Path.Combine(_directory, "WeChatSync.log");
            try
            {
                Directory.CreateDirectory(_directory);
            }
            catch
            {
                _directory = null;
                _logPath = null;
            }
        }

        public static void Info(string message)
        {
            Write("INFO", message);
        }

        public static void Warn(string message)
        {
            Write("WARN", message);
        }

        public static void Error(string message, Exception exception = null)
        {
            Write("ERROR", exception == null ? message : message + Environment.NewLine + exception);
        }

        private static void Write(string level, string message)
        {
            if (string.IsNullOrEmpty(_logPath)) return;
            lock (SyncRoot)
            {
                try
                {
                    var line = string.Format(
                        "{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] {2}{3}",
                        DateTime.Now,
                        level,
                        message,
                        Environment.NewLine);
                    File.AppendAllText(_logPath, line);

                    var info = new FileInfo(_logPath);
                    if (info.Length > 10 * 1024 * 1024)
                    {
                        var rotated = _logPath + "." + DateTime.Now.ToString("yyyyMMddHHmmss");
                        File.Move(_logPath, rotated);
                    }
                }
                catch
                {
                    // 日志写入失败不影响同步主流程
                }
            }
        }
    }
}
