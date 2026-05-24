using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WeChatSync
{
    static class Program
    {
        [DllImport("kernel32.dll")]
        static extern bool AttachConsole(int dwProcessId);

        [DllImport("kernel32.dll")]
        static extern bool AllocConsole();

        /// <summary>
        /// 应用程序的主入口点。
        /// </summary>
        [MTAThread]
        static void Main(string[] args)
        {
            // 控制台模式用于调试和测试发布包；常规运行仍保持无窗口后台程序形态。
            bool isConsoleMode = args.Any(arg => arg.ToLower() == "--console");

            if (isConsoleMode)
            {
                if (AttachConsole(-1) || AllocConsole())
                {
                    var sw = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                    Console.SetOut(sw);
                    Console.SetError(sw);
                }
            }
            try
            {
                // 先清理已有实例，再提权和注册自启动，避免多个后台同步进程同时监听/上传同一批文件。
                KillExistingInstances();

                checkAdminPermission("/setting");
                SetAutoStart(true);

                // 文件同步先启动；数据库/图片 key 任务以当前账号为门控，补齐后行级读取会自然恢复。
                var syncConfig = SyncConfig.FromEnvironment();
                ImageKeyService imageKeyService = new ImageKeyService();
                var databaseKeyProvider = new InMemoryDatabaseKeyProvider();
                var accountKeyStatusStore = new AccountKeyStatusStore();
                var databaseSecretStore = new DatabaseSecretStore(syncConfig.SecretDirectory);
                var imageSecretStore = new ImageSecretStore(syncConfig.ImageSecretDirectory);
                var currentAccountService = new WeChatCurrentAccountService();
                LoadPersistedDatabaseKeys(syncConfig, databaseKeyProvider, accountKeyStatusStore, databaseSecretStore);
                LoadPersistedImageKeys(syncConfig, accountKeyStatusStore, imageSecretStore);
                BackupSyncService syncService = CreateBackupSyncService(
                    syncConfig,
                    databaseKeyProvider,
                    accountKeyStatusStore,
                    databaseSecretStore);
                syncService.Start();

                Task.Run(async () => await RunCurrentAccountImageKeyLoop(
                    imageKeyService,
                    syncConfig,
                    accountKeyStatusStore,
                    currentAccountService,
                    imageSecretStore));


                if (isConsoleMode)
                {
                    Console.Out.Flush();
                    new AutoResetEvent(false).WaitOne();
                }
                else
                {
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Application.Run();
                }
            }
            catch (Exception ex)
            {
            }
        }

        /// <summary>
        /// 检查并停止已经在运行的程序实例
        /// </summary>
        private static void KillExistingInstances()
        {
            try
            {
                Process currentProcess = Process.GetCurrentProcess();
                Process[] processes = Process.GetProcessesByName(currentProcess.ProcessName);

                foreach (Process process in processes)
                {
                    // 确保不是当前进程
                    if (process.Id != currentProcess.Id)
                    {
                        try
                        {
                            // 如果是从相同的可执行文件路径启动的，则停止它
                            // 注意：在某些权限受限的情况下访问 MainModule 可能会失败
                            if (process.MainModule.FileName == currentProcess.MainModule.FileName)
                            {
                                process.Kill();
                                process.WaitForExit(3000);
                            }
                        }
                        catch
                        {
                            // 即使无法通过路径匹配，如果是同名进程也考虑停止（可选）
                            // 这里保守一点，只停止路径一致的
                        }
                    }
                }
            }
            catch (Exception ex)
            {
            }
        }

        /// <summary>
        /// 设置或取消开机自启动
        /// </summary>
        /// <param name="enable">是否启用</param>
        private static void SetAutoStart(bool enable)
        {
            const string RUN_LOCATION = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string KEY_NAME = "WeChatSync";

            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RUN_LOCATION, true))
            {
                if (key == null) return;

                if (enable)
                {
                    string currentValue = key.GetValue(KEY_NAME) as string;
                    if (currentValue != Application.ExecutablePath)
                    {
                        key.SetValue(KEY_NAME, Application.ExecutablePath);
                    }
                }
                else
                {
                    key.DeleteValue(KEY_NAME, false);
                }
            }
        }

        private static BackupSyncService CreateBackupSyncService(
            SyncConfig config,
            IDatabaseKeyProvider databaseKeyProvider,
            AccountKeyStatusStore keyStatusStore,
            DatabaseSecretStore secretStore)
        {
            // 将同步依赖集中在这里组装，便于测试分别覆盖 planner、queue、checkpoint 等小组件。
            var uploadClient = new HttpUploadClient(
                config.ServerBaseUrl,
                config.UploadTimeout,
                config.ClientMachineId,
                config.SnapshotDirectory,
                config.ServerAuthToken);
            var uploadQueue = new UploadQueue(uploadClient, config.RetryDelay);
            var databaseSyncQueue = new DatabaseSyncQueue(
                uploadClient,
                config.RetryDelay,
                new WcdbDatabaseRowReader(databaseKeyProvider),
                new DatabaseRowCursorStore(config.DatabaseRowCursorPath),
                config.DatabaseRowBatchSize,
                (item, error) => MarkDatabaseCredentialFailure(item, error, databaseKeyProvider, keyStatusStore, secretStore));
            return new BackupSyncService(
                config,
                new AccountDiscoveryService(),
                new SyncCheckpointStore(config.CheckpointPath),
                new FileSyncPlanner(),
                uploadQueue,
                databaseSyncQueue);
        }

        /// <summary>
        /// 启动时优先读取本地 DPAPI 保护的数据库 key。只要记录能被当前 Windows 用户解密，
        /// 就写入运行期 provider 并标记账号完成；真实可用性由后续数据库行级同步失败时再判定。
        /// </summary>
        private static void LoadPersistedDatabaseKeys(
            SyncConfig config,
            InMemoryDatabaseKeyProvider databaseKeyProvider,
            AccountKeyStatusStore keyStatusStore,
            DatabaseSecretStore secretStore)
        {
            if (config == null) config = SyncConfig.FromEnvironment();
            if (databaseKeyProvider == null) throw new ArgumentNullException("databaseKeyProvider");
            if (keyStatusStore == null) throw new ArgumentNullException("keyStatusStore");
            if (secretStore == null) throw new ArgumentNullException("secretStore");

            IList<WeChatAccount> accounts;
            try
            {
                accounts = new AccountDiscoveryService().DiscoverAccounts(config.RootSearchPath);
            }
            catch (Exception ex)
            {
                return;
            }

            foreach (var account in accounts)
            {
                if (account == null || string.IsNullOrWhiteSpace(account.Wxid)) continue;

                string savedPassword;
                DatabaseSecretRecord record;
                string error;
                if (!secretStore.TryLoadPassword(account.Wxid, out savedPassword, out record, out error))
                {
                    if (record != null)
                    {
                        // DPAPI 解密失败代表保存记录不可用；这里不打印 payload 或明文，并把坏记录移走，
                        // 后续当前账号拿到新候选 key 时可以重新验证保存。
                        keyStatusStore.MarkDatabaseKeyInvalid(account.Wxid);
                        secretStore.MarkInvalid(account.Wxid);
                    }
                    continue;
                }

                databaseKeyProvider.SetKey(account.Wxid, savedPassword);
                keyStatusStore.MarkDatabaseKey(account.Wxid);
                secretStore.MarkVerified(account.Wxid);
            }
        }

        /// <summary>
        /// 启动时加载已保存的图片 AES/XOR key。只要 DPAPI 记录可解密，就认为该账号图片 key 已完成，
        /// 避免每次启动都重新扫描缓存文件和微信进程内存。
        /// </summary>
        private static void LoadPersistedImageKeys(
            SyncConfig config,
            AccountKeyStatusStore keyStatusStore,
            ImageSecretStore imageSecretStore)
        {
            if (config == null) config = SyncConfig.FromEnvironment();
            if (keyStatusStore == null) throw new ArgumentNullException("keyStatusStore");
            if (imageSecretStore == null) throw new ArgumentNullException("imageSecretStore");

            IList<WeChatAccount> accounts;
            try
            {
                accounts = new AccountDiscoveryService().DiscoverAccounts(config.RootSearchPath);
            }
            catch (Exception ex)
            {
                return;
            }

            foreach (var account in accounts)
            {
                if (account == null || string.IsNullOrWhiteSpace(account.Wxid)) continue;

                ImageSecretValue value;
                ImageSecretRecord record;
                string error;
                if (imageSecretStore.TryLoad(account.Wxid, out value, out record, out error))
                {
                    keyStatusStore.MarkImageKey(account.Wxid);
                    imageSecretStore.MarkVerified(account.Wxid);
                }
                else if (record != null)
                {
                    imageSecretStore.MarkInvalid(account.Wxid);
                }
            }
        }

        private static void MarkDatabaseCredentialFailure(
            DatabaseSyncItem item,
            string error,
            IDatabaseKeyProvider databaseKeyProvider,
            AccountKeyStatusStore keyStatusStore,
            DatabaseSecretStore secretStore)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.AccountId)) return;
            if (databaseKeyProvider == null) throw new ArgumentNullException("databaseKeyProvider");
            if (keyStatusStore == null) throw new ArgumentNullException("keyStatusStore");
            if (secretStore == null) throw new ArgumentNullException("secretStore");

            databaseKeyProvider.ClearKey(item.AccountId);
            keyStatusStore.MarkDatabaseKeyInvalid(item.AccountId);
            secretStore.MarkInvalid(item.AccountId);
        }

        /// <summary>
        /// 从图片 XOR 信息中取账号维度；优先使用门控流程写入的 AccountId，兜底再从路径反推。
        /// </summary>
        private static string GetImageKeyAccountId(XorKeyInfo info)
        {
            if (info == null) return "unknown";
            if (!string.IsNullOrWhiteSpace(info.AccountId)) return info.AccountId;
            var accountId = ImageKeyService.ResolveAccountId(info.CacheDir);
            return string.IsNullOrWhiteSpace(accountId) ? "unknown:" + (info.CacheDir ?? string.Empty).ToLowerInvariant() : accountId;
        }

        /// <summary>
        /// 当前账号图片 key 后台循环：先找可验证 XOR 样本，再用样本密文确认 AES key，成功后按账号去重。
        /// </summary>
        private static async Task RunCurrentAccountImageKeyLoop(
            ImageKeyService imageKeyService,
            SyncConfig config,
            AccountKeyStatusStore keyStatusStore,
            WeChatCurrentAccountService currentAccountService,
            ImageSecretStore imageSecretStore)
        {
            await Task.Delay(TimeSpan.FromMinutes(1));

            // activeXorPaths 只保留已找到 XOR 样本但尚未验证 AES key 的当前账号路径。
            var activeXorPaths = new Dictionary<string, XorKeyInfo>(StringComparer.OrdinalIgnoreCase);
            var processedAesPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                var currentXorInfos = await CurrentAccountKeyGate.DiscoverPendingImageXorInfosAsync(
                    imageKeyService,
                    config,
                    keyStatusStore,
                    currentAccountService);

                foreach (var info in currentXorInfos)
                {
                    var accountId = GetImageKeyAccountId(info);
                    if (keyStatusStore.HasImageKey(accountId)) continue;
                    if (!activeXorPaths.ContainsKey(info.CacheDir))
                    {
                        activeXorPaths[info.CacheDir] = info;
                    }
                }

                if (activeXorPaths.Count == 0)
                {
                    await Task.Delay(TimeSpan.FromMinutes(5));
                    continue;
                }

                await Task.Delay(TimeSpan.FromMinutes(1));
                foreach (var entry in activeXorPaths.ToList())
                {
                    string cacheDir = entry.Key;
                    XorKeyInfo xorInfo = entry.Value;
                    var accountId = GetImageKeyAccountId(xorInfo);
                    if (keyStatusStore.HasImageKey(accountId))
                    {
                        activeXorPaths.Remove(cacheDir);
                        processedAesPaths.Add(cacheDir);
                        continue;
                    }

                    if (processedAesPaths.Contains(cacheDir)) continue;

                    // AES key 来自已授权的图片密钥服务；成功后只标记账号完成，不在本地持久化原始 key。
                    string aesKey = await imageKeyService.GetAesKeyAsync(xorInfo.Ciphertext);

                    if (!string.IsNullOrEmpty(aesKey))
                    {
                        string fullKey = aesKey.Length >= 16 ? aesKey.Substring(0, 16) : aesKey;
                        processedAesPaths.Add(cacheDir);
                        activeXorPaths.Remove(cacheDir);
                        imageSecretStore.Save(accountId, xorInfo.XorKey, aesKey, cacheDir);
                        keyStatusStore.MarkImageKey(accountId);
                    }
                    else
                    {
                    }
                }

                if (activeXorPaths.Count == 0 && currentXorInfos.Count == 0)
                {
                }
                else
                {
                }

                await Task.Delay(TimeSpan.FromMinutes(5));
            }
        }

        /// <summary>
        /// 判断自身是否为管理员权限
        /// </summary>
        /// <returns>是否为管理员权限</returns>
        public static bool isAdminPermission()
        {
            //获得当前登录的Windows用户标示
            System.Security.Principal.WindowsIdentity identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            System.Security.Principal.WindowsPrincipal principal =
                new System.Security.Principal.WindowsPrincipal(identity);
            //判断当前登录用户是否为管理员
            if (principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            {
                //如果是管理员
                return true;
            }

            return false;
        }

        /// <summary>
        /// 检查自身是否为管理员权限，并尝试索取
        /// </summary>
        /// <returns></returns>
        public static bool checkAdminPermission(string command = "")
        {
            if (!isAdminPermission())
            {
                //创建启动对象
                System.Diagnostics.ProcessStartInfo startInfo = new System.Diagnostics.ProcessStartInfo();
                startInfo.UseShellExecute = true;
                startInfo.WorkingDirectory = Environment.CurrentDirectory;
                startInfo.FileName = Application.ExecutablePath;
                startInfo.Arguments = command;
                //设置启动动作,确保以管理员身份运行
                startInfo.Verb = "runas";
                try
                {
                    System.Diagnostics.Process.Start(startInfo);
                    Environment.Exit(140);
                    return true;
                }
                catch (Exception ex)
                {
                }

                return false;
            }

            return true;
        }


        private static string MaskSecret(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "empty";
            var trimmed = value.Trim();
            if (trimmed.Length <= 8) return "len=" + trimmed.Length;
            return trimmed.Substring(0, 4) + "..." + trimmed.Substring(trimmed.Length - 4) + ", len=" + trimmed.Length;
        }

    }
}
