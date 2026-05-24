using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace WeChatSync
{
    /// <summary>
    /// 将“当前微信账号”作为数据库/图片 key 处理的统一门禁，避免旧逻辑把同一个候选 key
    /// 拿去遍历所有账号，也避免图片密钥扫描反复扫已经完成的账号目录。
    /// </summary>
    public static class CurrentAccountKeyGate
    {
        /// <summary>
        /// 判断一个候选数据库 key 是否还需要拿去验证当前账号。
        /// 返回 true 时只代表“值得 probe”，真正能否打开 WCDB 仍由调用方验证。
        /// </summary>
        public static bool TryGetDatabaseAccountToProbe(
            string key,
            SyncConfig config,
            AccountKeyStatusStore keyStatusStore,
            WeChatCurrentAccountService currentAccountService,
            IDatabaseKeyProvider databaseKeyProvider,
            HashSet<string> probeAttempts,
            object lockObj,
            out WeChatAccount account)
        {
            account = null;
            if (string.IsNullOrWhiteSpace(key)) return false;
            if (config == null) config = SyncConfig.FromEnvironment();
            if (keyStatusStore == null) throw new ArgumentNullException("keyStatusStore");
            if (currentAccountService == null) throw new ArgumentNullException("currentAccountService");
            if (databaseKeyProvider == null) throw new ArgumentNullException("databaseKeyProvider");
            if (probeAttempts == null) throw new ArgumentNullException("probeAttempts");
            if (lockObj == null) throw new ArgumentNullException("lockObj");

            // 当前账号来自 global_config，而不是目录枚举；这样启动界面切换账号后只处理前台账号。
            WeChatCurrentAccountInfo currentAccount;
            string currentAccountError;
            if (!currentAccountService.TryGetCurrentAccount(config, out currentAccount, out currentAccountError))
            {
                return false;
            }

            // key provider 里已经有可用于 WCDB 打开的 key 时，也同步标记状态仓库，后续图片/数据库流程共享同一个去重判断。
            if (keyStatusStore.HasDatabaseKey(currentAccount.Wxid) || databaseKeyProvider.HasKey(currentAccount.Wxid))
            {
                keyStatusStore.MarkDatabaseKey(currentAccount.Wxid);
                return false;
            }

            if (keyStatusStore.HasInvalidDatabaseKey(currentAccount.Wxid))
            {
                return false;
            }

            var probeKey = currentAccount.Wxid + "|" + key.Trim();
            lock (lockObj)
            {
                // 同一账号和同一个候选 key 只试一次，避免 native open 失败时后台不断重复消耗 CPU/IO。
                if (probeAttempts.Contains(probeKey))
                {
                    return false;
                }

                probeAttempts.Add(probeKey);
            }

            account = new WeChatAccount
            {
                Wxid = currentAccount.Wxid,
                DirectoryPath = currentAccount.DirectoryPath
            };
            return true;
        }

        /// <summary>
        /// 只为当前账号发现待处理的图片 XOR 样本。完成过图片 key 的账号直接跳过，
        /// 保证“每个账号只获取一次”的约束在图片链路也生效。
        /// </summary>
        public static async Task<List<XorKeyInfo>> DiscoverPendingImageXorInfosAsync(
            ImageKeyService imageKeyService,
            SyncConfig config,
            AccountKeyStatusStore keyStatusStore,
            WeChatCurrentAccountService currentAccountService)
        {
            var result = new List<XorKeyInfo>();
            if (imageKeyService == null) return result;
            if (keyStatusStore == null) throw new ArgumentNullException("keyStatusStore");
            if (currentAccountService == null) throw new ArgumentNullException("currentAccountService");

            WeChatCurrentAccountInfo currentAccount;
            string error;
            if (!currentAccountService.TryGetCurrentAccount(config, out currentAccount, out error))
            {
                return result;
            }

            if (keyStatusStore.HasImageKey(currentAccount.Wxid))
            {
                return result;
            }

            // 这里强制覆盖 AccountId，避免历史缓存路径推断出的账号名与 global_config 当前账号不一致。
            var infos = await imageKeyService.GetAllXorInfosAsync(currentAccount.DirectoryPath);
            foreach (var info in infos)
            {
                if (info == null) continue;
                info.AccountId = currentAccount.Wxid;
                result.Add(info);
            }

            return result;
        }
    }
}
