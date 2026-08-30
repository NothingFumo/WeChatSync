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
    /// 服务端防撤回部署（微信同源 SQLCipher 裸 SQL 实现）：
    /// 为消息库每张消息表安装"快照不中止"触发器——撤回删除发生时先把
    /// 原始行完整复制到归档表（_wcs_anti_revoke_archive_&lt;表&gt;），DELETE 照常
    /// 执行（客户端行为不变）；归档行与撤回标记行（local_type 10000/10002）
    /// 经行级同步推送到服务器永久保留。
    /// 触发器常驻微信库，部署幂等（IF NOT EXISTS + check 计数）。
    /// </summary>
    public sealed class AntiRevokeDeployer : IDisposable
    {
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
            Log.Info("防撤回部署服务已启动（服务端快照语义）");
        }

        private void DeployLoop()
        {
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

        /// <summary>单轮部署：每个已获取密钥的账号全库安装归档触发器。</summary>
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
                Log.Info(string.Format("防撤回部署[{0}]: 消息表 {1}, 新装触发器 {2}, 已装 {3}, 失败 {4}",
                    result.WxId, result.Tables, result.Installed, result.AlreadyInstalled, result.Failed));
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
                lock (SqlcipherConnection.NativeLock)
                {
                    using (var connection = SqlcipherConnection.Open(sessionDbPath, key.DbKey))
                    {
                        // 消息库：db_storage/message 下所有 .db
                        var messageDir = Path.Combine(accountDirectory, "db_storage", "message");
                        if (!Directory.Exists(messageDir))
                        {
                            result.Failed++;
                            return result;
                        }
                        foreach (var dbFile in Directory.GetFiles(messageDir, "*.db", SearchOption.TopDirectoryOnly))
                        {
                            var db = connection.GetDatabase(dbFile);
                            DeployDatabase(db, result);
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

        private void DeployDatabase(IntPtr db, AccountDeployResult result)
        {
            var tables = SqlcipherInterop.Query(db,
                "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '_wcs_anti_revoke_%' AND sql NOT LIKE '%VIRTUAL TABLE%' ORDER BY name");

            foreach (var row in tables)
            {
                if (_cancellation.IsCancellationRequested)
                {
                    return;
                }
                var tableName = ConvertToString(GetValue(row, "name"));
                if (string.IsNullOrWhiteSpace(tableName))
                {
                    continue;
                }

                var archiveTable = "_wcs_anti_revoke_archive_" + tableName;
                var triggerName = "anti_revoke_capture_delete_" + tableName;

                // 1) 归档表：结构克隆（含全部列）
                var error = SqlcipherInterop.Execute(db,
                    "CREATE TABLE IF NOT EXISTS " + QuoteIdentifier(archiveTable) + " AS SELECT * FROM " + QuoteIdentifier(tableName) + " WHERE 0");
                if (error != null)
                {
                    result.Failed++;
                    Log.Warn("防撤回: 归档表创建失败 " + tableName + ": " + error);
                    continue;
                }

                // 2) 触发器：BEFORE DELETE 快照原始行，不中止删除（客户端无感知）
                var triggerSql =
                    "CREATE TRIGGER IF NOT EXISTS " + QuoteIdentifier(triggerName) +
                    " BEFORE DELETE ON " + QuoteIdentifier(tableName) +
                    " FOR EACH ROW WHEN OLD.local_type != 10000 BEGIN " +
                    "INSERT INTO " + QuoteIdentifier(archiveTable) +
                    " SELECT * FROM " + QuoteIdentifier(tableName) + " WHERE rowid = OLD.rowid; " +
                    "END";
                error = SqlcipherInterop.Execute(db, triggerSql);
                if (error != null)
                {
                    result.Failed++;
                    Log.Warn("防撤回: 触发器创建失败 " + tableName + ": " + error);
                    continue;
                }

                result.Installed++;
                result.Tables++;
            }
        }

        /// <summary>卸载：删除全部防撤回触发器与归档表（用于回滚）。</summary>
        public void UninstallAll(string wxid)
        {
            var root = AccountDiscovery.FindRoot(_config.RootSearchPath);
            var accountDirectory = FindAccountDirectory(root, wxid);
            if (accountDirectory == null) return;

            var sessionDbPath = FindSessionDb(Path.Combine(accountDirectory, "db_storage"));
            if (sessionDbPath == null) return;
            var key = _keyStore.GetKey(wxid);
            if (key == null || string.IsNullOrWhiteSpace(key.DbKey)) return;

            lock (SqlcipherConnection.NativeLock)
            {
                using (var connection = SqlcipherConnection.Open(sessionDbPath, key.DbKey))
                {
                    var messageDir = Path.Combine(accountDirectory, "db_storage", "message");
                    if (!Directory.Exists(messageDir)) return;
                    foreach (var dbFile in Directory.GetFiles(messageDir, "*.db", SearchOption.TopDirectoryOnly))
                    {
                        var db = connection.GetDatabase(dbFile);
                        SqlcipherInterop.Execute(db,
                            "DROP TRIGGER IF EXISTS (SELECT name FROM sqlite_master WHERE type='trigger' AND name LIKE 'anti_revoke_capture_%')");
                        // 逐触发器删除（SQLite 不支持 DROP TRIGGER 子查询）
                        var triggers = SqlcipherInterop.Query(db,
                            "SELECT name FROM sqlite_master WHERE type='trigger' AND name LIKE 'anti_revoke_capture_%'");
                        foreach (var t in triggers)
                        {
                            var name = ConvertToString(GetValue(t, "name"));
                            if (!string.IsNullOrEmpty(name))
                            {
                                SqlcipherInterop.Execute(db, "DROP TRIGGER IF EXISTS " + QuoteIdentifier(name));
                            }
                        }
                        var archives = SqlcipherInterop.Query(db,
                            "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE '_wcs_anti_revoke_archive_%'");
                        foreach (var t in archives)
                        {
                            var name = ConvertToString(GetValue(t, "name"));
                            if (!string.IsNullOrEmpty(name))
                            {
                                SqlcipherInterop.Execute(db, "DROP TABLE IF EXISTS " + QuoteIdentifier(name));
                            }
                        }
                    }
                }
            }
            Log.Info("防撤回已卸载: " + wxid);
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

        private static object GetValue(IDictionary<string, object> row, string key)
        {
            object value;
            return row != null && row.TryGetValue(key, out value) ? value : null;
        }

        private static string ConvertToString(object value)
        {
            return value == null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static string QuoteIdentifier(string identifier)
        {
            return "\"" + (identifier ?? string.Empty).Replace("\"", "\"\"") + "\"";
        }

        public void Dispose()
        {
            _cancellation.Cancel();
        }

        /// <summary>单账号部署统计。</summary>
        public sealed class AccountDeployResult
        {
            public string WxId { get; set; }
            public int Tables { get; set; }
            public int Installed { get; set; }
            public int AlreadyInstalled { get; set; }
            public int Failed { get; set; }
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
