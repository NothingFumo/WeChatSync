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
    /// 执行（归档行由触发器记录）；归档行与撤回标记行（local_type 10000/10002）
    /// 经行级同步推送到服务器永久保留。
    /// 触发器常驻微信库，部署幂等（IF NOT EXISTS + check 计数）。
    /// </summary>
    public sealed class TriggerDeployer : IDisposable
    {
        /// <summary>删除墓碑表名（与客户端 WeChatSyncServer 侧约定一致）。</summary>
        private const string TombstoneTable = "_wcs_tombstone";

        private readonly SyncConfig _config;
        private readonly KeyStore _keyStore;
        private readonly TimeSpan _retryDelay;
        private readonly CancellationTokenSource _cancellation = new CancellationTokenSource();
        private readonly ManualResetEventSlim _deployRequested = new ManualResetEventSlim(false);
        private readonly object _throttleSync = new object();
        private DateTime _lastRequestAt = DateTime.MinValue;
        private Thread _deployLoop;

        public TriggerDeployer(SyncConfig config, KeyStore keyStore)
        {
            _config = config;
            _keyStore = keyStore;
            _retryDelay = TimeSpan.FromMinutes(10);
        }

        public void Start()
        {
            _deployLoop = new Thread(DeployLoop) { IsBackground = true, Name = "AntiRevokeDeploy" };
            _deployLoop.Start();

        }

        /// <summary>
        /// 请求立即补装（新消息表出现时由文件事件触发，缩小保护窗口）。
        /// 节流：每条消息写事件都会触发，至少间隔 60s 才唤醒一次部署。
        /// </summary>
        public void RequestDeploy()
        {
            lock (_throttleSync)
            {
                if (DateTime.UtcNow - _lastRequestAt < TimeSpan.FromSeconds(60))
                {
                    return;
                }
                _lastRequestAt = DateTime.UtcNow;
            }
            _deployRequested.Set();
        }

        private void DeployLoop()
        {
            while (!_cancellation.IsCancellationRequested)
            {
                try
                {
                    DeployOnce();
                }
                catch (Exception)
                {
                    // 部署失败静默，下轮重试
                }
                _deployRequested.Wait(_retryDelay, _cancellation.Token);
                _deployRequested.Reset();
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

                result.Failed++;
                return result;
            }

            var sessionDbPath = FindSessionDb(Path.Combine(accountDirectory, "db_storage"));
            if (sessionDbPath == null)
            {

                result.Failed++;
                return result;
            }

            try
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
                        // FTS 索引库的影子表也带 local_type，但不是消息主表：跳过，避免重复归档
                        if (Path.GetFileName(dbFile).IndexOf("fts", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            continue;
                        }
                        var db = connection.GetDatabase(dbFile);
                        DeployDatabase(db, result);
                    }

                    // 朋友圈库：SnsTimeLine 删除归档（无 local_type 条件；归档行由触发器记录）
                    var snsDbPath = Path.Combine(accountDirectory, "db_storage", "sns", "sns.db");
                    if (File.Exists(snsDbPath))
                    {
                        DeploySnsArchive(connection.GetDatabase(snsDbPath), result);
                    }

                    // 删除墓碑：会话与联系人都会物理删除行，rowid 水位读不到（删除不产生新行）
                    DeployTombstone(connection, accountDirectory,
                        "db_storage/session/session.db", "SessionTable", "session", "username", result);
                    DeployTombstone(connection, accountDirectory,
                        "db_storage/contact/contact.db", "contact", "contact", "username", result);
                }
            }
            catch (SqlcipherException)
            {
                // 打开/解密失败（密钥失效）→ 标记失效触发重新提取
                _keyStore.InvalidateKey(key.WxId);
                result.Failed++;
            }
            catch (Exception)
            {
                result.Failed++;
            }
            return result;
        }

        private void DeployDatabase(IntPtr db, AccountDeployResult result)
        {
            var tables = SqlcipherInterop.Query(db,
                "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '_wcs_anti_revoke_%' AND sql NOT LIKE '%VIRTUAL TABLE%' AND sql LIKE '%local_type%' ORDER BY name");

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

                // 1) 归档表：结构克隆（含全部列）；已存在时同步源表新增列
                var error = SqlcipherInterop.Execute(db,
                    "CREATE TABLE IF NOT EXISTS " + QuoteIdentifier(archiveTable) + " AS SELECT * FROM " + QuoteIdentifier(tableName) + " WHERE 0");
                if (error != null)
                {
                    result.Failed++;
                    continue;
                }
                SyncArchiveColumns(db, tableName, archiveTable);
                EnsureArchiveSourceRowId(db, archiveTable, result);

                // 2) 触发器：BEFORE DELETE 快照原始行（显式列清单——避免源表加列后
                //    INSERT SELECT * 列数不匹配导致触发器报错中止微信 DELETE，用户可见故障）
                var columns = GetColumnNames(db, tableName);
                if (columns.Count == 0)
                {
                    result.Failed++;
                    continue;
                }
                if (columns.Contains("server_id", StringComparer.OrdinalIgnoreCase))
                {
                    SqlcipherInterop.Execute(db,
                        "CREATE INDEX IF NOT EXISTS " + QuoteIdentifier("idx_" + archiveTable + "_server") +
                        " ON " + QuoteIdentifier(archiveTable) + "(server_id)");
                }
                var columnList = string.Join(", ", columns.ConvertAll(QuoteIdentifier));
                var triggerSql =
                    "DROP TRIGGER IF EXISTS " + QuoteIdentifier(triggerName) + "; " +
                    "CREATE TRIGGER " + QuoteIdentifier(triggerName) +
                    " BEFORE DELETE ON " + QuoteIdentifier(tableName) +
                    " FOR EACH ROW WHEN OLD.local_type != 10000 BEGIN " +
                    "INSERT INTO " + QuoteIdentifier(archiveTable) + " (_wcs_source_rowid, " + columnList + ") " +
                    "SELECT OLD.rowid, " + columnList + " FROM " + QuoteIdentifier(tableName) + " WHERE rowid = OLD.rowid; " +
                    "END";
                error = SqlcipherInterop.Execute(db, triggerSql);
                if (error != null)
                {
                    result.Failed++;
                    continue;
                }

                result.Installed++;
                result.Tables++;
            }
        }

        /// <summary>
        /// 删除墓碑：源表行被物理删除时，`AFTER DELETE` 触发器往 `_wcs_tombstone` 追加
        /// 一行 (target, key_value, deleted_at)。
        ///
        /// 为什么需要：行级同步只读 `rowid > 游标` 的**新增行**，删除不会产生任何新行，
        /// 服务端因此永远留着已删除的会话/联系人。墓碑把"删除"翻译成一次插入，走同一条
        /// 同步通道到达服务端，服务端据此删掉对应行。
        ///
        /// 归档触发器：触发器是 AFTER DELETE，删除照常提交；不 RAISE、不改原行、
        /// 不触碰微信的表结构（只新增一张自己的墓碑表）。源表/关键列不存在时跳过。
        /// </summary>
        private void DeployTombstone(
            SqlcipherConnection connection,
            string accountDirectory,
            string dbRelativePath,
            string sourceTable,
            string target,
            string keyColumn,
            AccountDeployResult result)
        {
            try
            {
                var dbPath = Path.Combine(accountDirectory, dbRelativePath.Replace('/', '\\'));
                if (!File.Exists(dbPath))
                {
                    return;
                }
                var db = connection.GetDatabase(dbPath);

                var exists = SqlcipherInterop.Query(db,
                    "SELECT 1 AS x FROM sqlite_master WHERE type='table' AND name='" + sourceTable + "' LIMIT 1");
                if (exists.Count == 0)
                {
                    return;
                }
                // 关键列缺失时跳过，避免触发器写入 NULL
                var columns = GetColumnNames(db, sourceTable);
                if (!columns.Contains(keyColumn, StringComparer.OrdinalIgnoreCase))
                {
                    return;
                }

                var error = SqlcipherInterop.Execute(db,
                    "CREATE TABLE IF NOT EXISTS " + QuoteIdentifier(TombstoneTable) + " (" +
                    "seq INTEGER PRIMARY KEY AUTOINCREMENT, " +
                    "target TEXT NOT NULL, " +
                    "key_value TEXT NOT NULL, " +
                    "deleted_at INTEGER NOT NULL)");
                if (error != null)
                {
                    result.Failed++;
                    return;
                }

                var triggerName = "wcs_tombstone_delete_" + target;
                var triggerSql =
                    "DROP TRIGGER IF EXISTS " + QuoteIdentifier(triggerName) + "; " +
                    "CREATE TRIGGER " + QuoteIdentifier(triggerName) +
                    " AFTER DELETE ON " + QuoteIdentifier(sourceTable) +
                    " FOR EACH ROW WHEN OLD." + QuoteIdentifier(keyColumn) + " IS NOT NULL" +
                    " AND OLD." + QuoteIdentifier(keyColumn) + " != '' BEGIN " +
                    "INSERT INTO " + QuoteIdentifier(TombstoneTable) + " (target, key_value, deleted_at) " +
                    "VALUES ('" + target + "', OLD." + QuoteIdentifier(keyColumn) +
                    ", CAST(strftime('%s','now') AS INTEGER)); " +
                    "END";
                error = SqlcipherInterop.Execute(db, triggerSql);
                if (error != null)
                {
                    result.Failed++;
                    return;
                }

                result.Installed++;
                result.Tables++;
            }
            catch (Exception)
            {
                // 单表失败不影响其他库/表的部署
                result.Failed++;
            }
        }

        /// <summary>
        /// 朋友圈防删除：SnsTimeLine 行被微信删除前，整行复制到
        /// _wcs_sns_timeline_archive（结构克隆 + _wcs_source_rowid + _wcs_deleted_at）。
        /// 行级同步把归档行送到服务器，服务器按 tid 删除主行并保留原文。
        /// </summary>
        private void DeploySnsArchive(IntPtr db, AccountDeployResult result)
        {
            const string sourceTable = "SnsTimeLine";
            const string archiveTable = "_wcs_sns_timeline_archive";
            const string triggerName = "sns_archive_capture_delete";

            var exists = SqlcipherInterop.Query(db,
                "SELECT 1 AS x FROM sqlite_master WHERE type='table' AND name='" + sourceTable + "' LIMIT 1");
            if (exists.Count == 0)
            {
                return;
            }

            var error = SqlcipherInterop.Execute(db,
                "CREATE TABLE IF NOT EXISTS " + QuoteIdentifier(archiveTable) +
                " AS SELECT * FROM " + QuoteIdentifier(sourceTable) + " WHERE 0");
            if (error != null)
            {
                result.Failed++;
                return;
            }
            SyncArchiveColumns(db, sourceTable, archiveTable);
            EnsureArchiveSourceRowId(db, archiveTable, result);
            var archiveColumns = GetColumnNames(db, archiveTable);
            if (!archiveColumns.Contains("_wcs_deleted_at", StringComparer.OrdinalIgnoreCase))
            {
                SqlcipherInterop.Execute(db,
                    "ALTER TABLE " + QuoteIdentifier(archiveTable) + " ADD COLUMN _wcs_deleted_at INTEGER");
            }

            var columns = GetColumnNames(db, sourceTable);
            if (columns.Count == 0)
            {
                result.Failed++;
                return;
            }
            var columnList = string.Join(", ", columns.ConvertAll(QuoteIdentifier));
            var triggerSql =
                "DROP TRIGGER IF EXISTS " + QuoteIdentifier(triggerName) + "; " +
                "CREATE TRIGGER " + QuoteIdentifier(triggerName) +
                " BEFORE DELETE ON " + QuoteIdentifier(sourceTable) +
                " FOR EACH ROW BEGIN " +
                "INSERT INTO " + QuoteIdentifier(archiveTable) +
                " (_wcs_source_rowid, " + columnList + ", _wcs_deleted_at) " +
                "SELECT OLD.rowid, " + columnList + ", CAST(strftime('%s','now') AS INTEGER) " +
                "FROM " + QuoteIdentifier(sourceTable) + " WHERE rowid = OLD.rowid; " +
                "END";
            error = SqlcipherInterop.Execute(db, triggerSql);
            if (error != null)
            {
                result.Failed++;
                return;
            }

            result.Installed++;
            result.Tables++;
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

            using (var connection = SqlcipherConnection.Open(sessionDbPath, key.DbKey))
            {
                var messageDir = Path.Combine(accountDirectory, "db_storage", "message");
                if (!Directory.Exists(messageDir)) return;
                foreach (var dbFile in Directory.GetFiles(messageDir, "*.db", SearchOption.TopDirectoryOnly))
                {
                    var db = connection.GetDatabase(dbFile);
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

        /// <summary>源表列名清单（pragma_table_info）。</summary>
        private static List<string> GetColumnNames(IntPtr db, string table)
        {
            var names = new List<string>();
            var rows = SqlcipherInterop.Query(db,
                "SELECT name FROM pragma_table_info(" + QuoteIdentifier(table) + ")");
            foreach (var row in rows)
            {
                var name = ConvertToString(GetValue(row, "name"));
                if (!string.IsNullOrEmpty(name))
                {
                    names.Add(name);
                }
            }
            return names;
        }

        /// <summary>归档表缺列时补加（源表微信升级新增列 → 触发器列清单跟随，避免 INSERT 失败中止 DELETE）。</summary>
        private static void SyncArchiveColumns(IntPtr db, string table, string archiveTable)
        {
            var sourceColumns = GetColumnNames(db, table);
            var archiveColumns = GetColumnNames(db, archiveTable);
            foreach (var column in sourceColumns)
            {
                if (!archiveColumns.Contains(column, StringComparer.OrdinalIgnoreCase))
                {
                    SqlcipherInterop.Execute(db,
                        "ALTER TABLE " + QuoteIdentifier(archiveTable) + " ADD COLUMN " + QuoteIdentifier(column));
                }
            }
        }

        /// <summary>归档表补 _wcs_source_rowid（历史迁移，幂等）；服务器据此删除主表原行。</summary>
        private static void EnsureArchiveSourceRowId(IntPtr db, string archiveTable, AccountDeployResult result)
        {
            var columns = GetColumnNames(db, archiveTable);
            if (columns.Contains("_wcs_source_rowid", StringComparer.OrdinalIgnoreCase))
            {
                return;
            }
            var error = SqlcipherInterop.Execute(db,
                "ALTER TABLE " + QuoteIdentifier(archiveTable) + " ADD COLUMN _wcs_source_rowid INTEGER");
            if (error != null)
            {
                result.Failed++;
            }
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
            _deployRequested.Dispose();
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
