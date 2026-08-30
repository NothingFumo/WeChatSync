using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using WeChatSync.KeyChain;

namespace WeChatSync.RowSync
{
    /// <summary>
    /// 防撤回触发器全量部署（WeFlow 方案，仅服务端有效）：
    /// 通过 sqlcipher.dll 为每个合格会话安装常驻防撤回触发器，
    /// 撤回发生时先复制原始消息行再执行覆盖；保留行与撤回标记行
    /// 由行级同步推送到服务器。触发器安装后常驻微信库内，客户端
    /// 行为不受影响（撤回照常显示）。
    /// 合格会话：群聊（@chatroom）+ 私聊（local_type==1，
    /// 排除 gh_*/文件助手类）且存在消息表。
    /// </summary>
    public sealed class AntiRevokeDeployer : IDisposable
    {
        private static readonly HashSet<string> ExcludedUsernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "medianote", "floatbottle", "qmessage", "qqmail", "fmessage", "filehelper", "weixin"
        };

        private readonly SyncConfig _config;
        private readonly KeyStore _keyStore;
        private readonly TimeSpan _retryDelay;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private Thread _deployLoop;

        public AntiRevokeDeployer(SyncConfig config, KeyStore keyStore)
        {
            _config = config;
            _keyStore = keyStore;
            _retryDelay = TimeSpan.FromMinutes(10);
        }

        public void Start()
        {
            _deployLoop = new Thread(DeployLoop) { IsBackground = true, Name = "AntiRevokeDeploy" };
            _deployLoop.Start();
            Log.Info("防撤回部署服务已启动");
        }

        private void DeployLoop()
        {
            // 启动部署 + 周期性补装（新会话出现时）
            while (!_cancellation.IsCancellationRequested)
            {
                try
                {
                    DeployOnce();
                }
                catch (Exception ex)
                {
                    Log.Warn("防撤回部署异常: " + ex.Message);
                }
                _cancellation.Token.WaitHandle.WaitOne(_retryDelay);
            }
        }

        /// <summary>单轮部署：每个已获取密钥的账号全量检查并安装触发器。</summary>
        public DeploySummary DeployOnce()
        {
            var summary = new DeploySummary();
            var keys = _keyStore.Snapshot();
            if (keys.Count == 0)
            {
                return summary; // 密钥门控：无密钥不触碰微信库
            }

            foreach (var key in keys)
            {
                if (string.IsNullOrWhiteSpace(key.DbKey))
                {
                    continue;
                }
                var result = DeployAccount(key);
                summary.Accounts.Add(result);
            }

            foreach (var account in summary.Accounts)
            {
                Log.Info(string.Format("防撤回部署[{0}]: 候选 {1}, 新安装 {2}, 已安装 {3}, 失败 {4}, 跳过 {5}",
                    account.WxId,
                    account.Candidates,
                    account.Installed,
                    account.AlreadyInstalled,
                    account.Failed,
                    account.Skipped));
            }
            return summary;
        }

        private AccountDeployResult DeployAccount(WeChatKeyResult key)
        {
            var result = new AccountDeployResult { WxId = key.WxId };
            var root = AccountDiscovery.FindRoot(_config.RootSearchPath);
            var accountDirectory = FindAccountDirectory(root, key.WxId);
            if (accountDirectory == null)
            {
                Log.Warn("防撤回部署: 未找到账号目录 wxid=" + key.WxId);
                result.Failed++;
                return result;
            }

            var sessionDbPath = FindSessionDb(Path.Combine(accountDirectory, "db_storage"));
            if (sessionDbPath == null)
            {
                Log.Warn("防撤回部署: 未找到 session.db, 账号=" + key.WxId);
                result.Failed++;
                return result;
            }

            try
            {
                // native 全局状态串行化：与行级读取互斥
                lock (WcdbConnection.NativeLock)
                {
                    using (var connection = WcdbConnection.Open(sessionDbPath, key.DbKey, key.WxId))
                    {
                        var handle = connection.Handle;
                        var sessionIds = QuerySessionCandidates(handle, accountDirectory);
                        result.Candidates = sessionIds.Count;

                        foreach (var sessionId in sessionIds)
                        {
                            if (_cancellation.IsCancellationRequested)
                            {
                                break;
                            }
                            if (!HasMessageTables(handle, sessionId))
                            {
                                result.Skipped++; // 无消息表的会话装不了触发器
                                continue;
                            }
                            var installState = InstallTrigger(handle, sessionId);
                            if (installState == TriggerInstallState.Installed)
                            {
                                result.Installed++;
                            }
                            else if (installState == TriggerInstallState.AlreadyInstalled)
                            {
                                result.AlreadyInstalled++;
                            }
                            else
                            {
                                result.Failed++;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("防撤回部署异常[" + key.WxId + "]: " + ex.Message);
                result.Failed++;
            }
            return result;
        }

        /// <summary>
        /// 会话候选：contact 表（username + local_type）为主，SessionTable 兜底。
        /// 合格：@chatroom 群聊；私聊 local_type==1 且非 gh_*/排除名单。
        /// </summary>
        private List<string> QuerySessionCandidates(long handle, string accountDirectory)
        {
            var candidates = new List<string>();

            // 主路径：contact 表（实测含 username/local_type，群聊 local_type=2）
            var contactDb = FindDb(Path.Combine(accountDirectory, "db_storage"), "contact.db");
            if (contactDb != null)
            {
                var rows = TryQuery(
                    handle, "contact", contactDb,
                    "SELECT username, local_type FROM contact WHERE username IS NOT NULL AND username != '' LIMIT 20000");
                if (rows != null && rows.Count > 0)
                {
                    AddEligible(candidates, rows);
                    if (candidates.Count > 0)
                    {
                        return candidates;
                    }
                }
            }

            // 兜底：SessionTable（会话表结构可能随版本变化）
            var sessionDb = FindSessionDb(Path.Combine(accountDirectory, "db_storage"));
            if (sessionDb != null)
            {
                var rows = TryQuery(
                    handle, "session", sessionDb,
                    "SELECT username, type AS local_type FROM SessionTable WHERE username IS NOT NULL AND username != '' LIMIT 20000");
                if (rows != null)
                {
                    AddEligible(candidates, rows);
                }
            }
            return candidates;
        }

        private void AddEligible(List<string> candidates, List<Dictionary<string, object>> rows)
        {
            foreach (var row in rows)
            {
                var username = ConvertToString(GetValue(row, "username"));
                if (string.IsNullOrWhiteSpace(username))
                {
                    continue;
                }
                var localType = GetLocalType(row);
                if (!IsEligibleSession(username, localType))
                {
                    continue;
                }
                if (!candidates.Contains(username))
                {
                    candidates.Add(username);
                }
            }
        }

        private List<Dictionary<string, object>> TryQuery(long handle, string kind, string dbPath, string sql)
        {
            IntPtr jsonPtr;
            var result = WcdbInterop.WcdbExecQuery(
                handle,
                WcdbInterop.ToUtf8Z(kind),
                WcdbInterop.ToUtf8Z(dbPath ?? string.Empty),
                WcdbInterop.ToUtf8Z(sql),
                out jsonPtr);
            if (result != 0 || jsonPtr == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                var json = WcdbInterop.PtrToStringUtf8(jsonPtr);
                return WcdbInterop.DeserializeRows(json);
            }
            finally
            {
                WcdbInterop.WcdbFreeString(jsonPtr);
            }
        }

        private static string FindDb(string root, string fileName)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                return null;
            }
            foreach (var file in Directory.GetFiles(root, fileName, SearchOption.AllDirectories))
            {
                return file;
            }
            return null;
        }

        private static bool IsEligibleSession(string username, int localType)
        {
            if (username.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase))
            {
                return true; // 群聊
            }
            if (username.StartsWith("gh_", StringComparison.OrdinalIgnoreCase))
            {
                return false; // 公众号
            }
            var lowered = username.ToLowerInvariant();
            if (lowered.StartsWith("weixin", StringComparison.Ordinal) && lowered != "weixin")
            {
                return true; // 微信团队类服务号
            }
            if (ExcludedUsernames.Contains(lowered))
            {
                return false;
            }
            return localType == 1; // 普通私聊
        }

        /// <summary>会话是否拥有消息表（原生表统计接口）。</summary>
        private bool HasMessageTables(long handle, string sessionId)
        {
            IntPtr jsonPtr;
            var result = WcdbInterop.WcdbGetMessageTableStats(handle, WcdbInterop.ToUtf8Z(sessionId), out jsonPtr);
            if (result != 0 || jsonPtr == IntPtr.Zero)
            {
                return false;
            }
            try
            {
                var json = WcdbInterop.PtrToStringUtf8(jsonPtr);
                var rows = WcdbInterop.DeserializeRows(json);
                return rows.Any();
            }
            finally
            {
                WcdbInterop.WcdbFreeString(jsonPtr);
            }
        }

        private enum TriggerInstallState
        {
            Installed,
            AlreadyInstalled,
            Failed
        }

        /// <summary>检查并安装；已安装与安装成功均为幂等成功态。</summary>
        private TriggerInstallState InstallTrigger(long handle, string sessionId)
        {
            int installed;
            var checkCode = WcdbInterop.WcdbCheckMessageAntiRevokeTrigger(
                handle,
                WcdbInterop.ToUtf8Z(sessionId),
                out installed);
            if (checkCode == 0 && installed != 0)
            {
                return TriggerInstallState.AlreadyInstalled;
            }

            IntPtr errorPtr;
            var installCode = WcdbInterop.WcdbInstallMessageAntiRevokeTrigger(
                handle,
                WcdbInterop.ToUtf8Z(sessionId),
                out errorPtr);
            if (installCode == 0)
            {
                return TriggerInstallState.Installed;
            }
            Log.Warn(string.Format("触发器安装失败[{0}]: code={1} err={2}",
                sessionId, installCode, WcdbInterop.TryGetError(errorPtr) ?? "(无)"));
            return TriggerInstallState.Failed;
        }

        private static string FindAccountDirectory(string root, string wxid)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                return null;
            }
            foreach (var account in AccountDiscovery.DiscoverAccounts(root))
            {
                if (string.Equals(account.Wxid, wxid, StringComparison.OrdinalIgnoreCase))
                {
                    return account.DirectoryPath;
                }
            }
            return null;
        }

        private static string FindSessionDb(string dbStoragePath)
        {
            if (string.IsNullOrWhiteSpace(dbStoragePath) || !Directory.Exists(dbStoragePath))
            {
                return null;
            }
            return FindSessionDb(dbStoragePath, 0);
        }

        private static string FindSessionDb(string directory, int depth)
        {
            if (depth > 5) return null;
            try
            {
                foreach (var file in Directory.GetFiles(directory, "session.db", SearchOption.TopDirectoryOnly))
                {
                    return file;
                }
                foreach (var childDirectory in Directory.GetDirectories(directory))
                {
                    var found = FindSessionDb(childDirectory, depth + 1);
                    if (!string.IsNullOrWhiteSpace(found)) return found;
                }
            }
            catch
            {
            }
            return null;
        }

        private static int GetLocalType(IDictionary<string, object> row)
        {
            var value = GetValue(row, "local_type");
            if (value == null)
            {
                value = GetValue(row, "localType");
            }
            if (value == null)
            {
                value = GetValue(row, "WCDB_CT_local_type");
            }
            if (value == null) return int.MinValue;
            int parsed;
            return int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out parsed)
                ? parsed
                : int.MinValue;
        }

        private static object GetValue(IDictionary<string, object> row, string key)
        {
            object value;
            return row != null && row.TryGetValue(key, out value) ? value : null;
        }

        private static string ConvertToString(object value)
        {
            return value == null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        public void Dispose()
        {
            _cancellation.Cancel();
        }

        /// <summary>单账号部署统计。</summary>
        public sealed class AccountDeployResult
        {
            public string WxId { get; set; }
            public int Candidates { get; set; }
            public int Installed { get; set; }
            public int AlreadyInstalled { get; set; }
            public int Failed { get; set; }
            public int Skipped { get; set; }
        }

        /// <summary>一轮部署汇总。</summary>
        public sealed class DeploySummary
        {
            public List<AccountDeployResult> Accounts { get; private set; }

            public DeploySummary()
            {
                Accounts = new List<AccountDeployResult>();
            }
        }
    }
}
