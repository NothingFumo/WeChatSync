# 客户端隐身边界、中性命名与信任取舍

- **Status**: accepted（范围与取舍已定；实现尚未落盘）
- **Context**: 团队讨论过在 WeChatSync 客户端中加入 DKOM 脱链、终止前修复、InfinityHook、Process Ghosting / Herpaderping / Doppelgänging 与用户态 `NtQuerySystemInformation` Hook，并要求减少后台占用、部署后使用中性名。当前宿主机为 Windows 10 Pro 10.0.19043，`bcdedit` 显示 `testsigning No`，`Win32_DeviceGuard` 运行中的安全服务为空，且本机没有可用的受信任内核签名证书。

## Decision

### 1. 签名路线：没有受信任签名就不做驱动分支

- 本期选择**放弃全部驱动分支**：DKOM 脱链 `ActiveProcessLinks`、终止前恢复、InfinityHook、驱动进程创建回调注入、WDK/test-signing 前置实验均不进入本期。
- 原因：真实日常机器上驱动必须经受信任签名才能按正规路径加载；当前机器未开启测试签名，也没有受信任内核签名证书。不以手工映射、绕过 PatchGuard 或关闭校验代替正规加载。
- 剩余范围为纯用户态：AppInit 注入、Process Ghosting、进程内 `NtQuerySystemInformation` Hook、降占用优化与现有同步链路。

### 2. 进程伪装：Process Ghosting 为唯一本期主路径

- 主路径选 **Process Ghosting**；Herpaderping、Doppelgänging 延后，不进本期实现。
- Ghosting 先直接承载 `WcsSyncHost.exe`；若托管 CLR 无法从 delete-pending 映像启动，再以原生 stager 兜底（由 stager 启动 Host）。
- 只对**运行副本**做 delete-pending；磁盘上仍保留可见的常驻母本（引导副本），因此不承诺“磁盘不留痕”，也不承诺规避签名扫描或内核进程创建回调（内核创建通知、内存扫描、调试器仍可见）。
- 部署自举路径：Ghosted 实例不调用 `Ensure()` / 计划任务注册等依赖 `MainModule.FileName` 的部署函数；持久化安装与再部署由母本负责。Ghosting 失败记录该模式不支持并回退 stager，不强行改生产启动链。
- Ghosting 临时副本使用中性前缀 `ch-<随机>`。

### 3. 全机注入：用户态 AppInit + PID 策略

- 因驱动回调注入已取消，全机注入采用用户态 **AppInit_DLLs**，需一次性管理员 UAC 写 HKLM 并放置 `C:\ProgramData\CacheHelper\AppInit.dll`。
- 覆盖范围仅限**此后新启动且加载 `user32.dll` 的桌面进程**；已运行进程、服务/控制台进程、不加载 user32 的进程不受影响。
- 注入 DLL 只安装对 `ntdll!NtQuerySystemInformation` 的用户态 inline hook，过滤 `SystemProcessInformation(5)` 与 `SystemExtendedProcessInformation(57)`；不改内核、不碰 PatchGuard、不 Hook 其他 API。
- 隐藏对象以 PID 集合为唯一真相，策略文件 `C:\ProgramData\CacheHelper\hide.pids` 由母本/启动器写入；DLL 只隐藏集合中的 PID，不按映像名全局隐藏；文件与 AppInit 注册项对管理员可见。
- 原“独立进程内 Hook 演示”合并进同一份 Hook 实现：进程内状态为单条 PID 策略记录时的自我过滤。

### 4. 中性命名：部署物改名，代码身份不变

- 源码项目名、程序集名、编译产物保持 `WcsSyncHost.exe`；命名空间、类名、同步与密钥逻辑不变。
- 部署后使用统一中性词根 **`CacheHelper`**：

| 对象 | 部署名 |
| --- | --- |
| 运行 exe | `CacheHelper.exe` |
| 主计划任务 | `CacheHelper` |
| 引导任务 | `CacheHelperBootstrap` |
| Run 值 | `CacheHelper` |
| 安装目录 | `%LOCALAPPDATA%\CacheHelper` |
| 状态目录 | `%LOCALAPPDATA%\Microsoft\Windows\Caches\cachehelper\state` |
| 引导目录 | `%LOCALAPPDATA%\Microsoft\Windows\Caches\cachehelper\boot` |
| 临时脚本/压缩包/副本前缀 | `ch-` |
| 机器级目录 | `C:\ProgramData\CacheHelper\`（含 `AppInit.dll`、`hide.pids`） |
| 服务端部署包内 exe | `CacheHelper.exe` |

- 改名的落点属部署相关常量与逻辑：`ClientDeployForm` 的任务/Run/副本名、`SyncConfig` 的目录、`Program` 的旧名清理、服务端安装脚本与 `package-client.ps1`。安装包仍以 `WcsSyncHost.exe` 编译，落盘时命名为 `CacheHelper.exe` 并由安装脚本启动。
- **不考虑兼容**：不做旧状态迁移、不保留旧品牌兼容别名。新安装脚本做一次性 best-effort 清理（旧任务、旧 Run 值、旧安装目录、旧 `wcs` 状态与引导目录），不迁移旧 checkpoint，接受全量重传；清不掉则继续全新安装。
- 单实例门禁保留代码内互斥名 `WcsSyncHost_SingleInstance`（不对部署物可见）；删除按 `WcsSyncHost`/`WeChatSync` 名称 `Kill()` 的旧自清逻辑；升级/再部署由安装脚本先终止旧 `CacheHelper.exe` 再启动新实例。

### 5. 自启与窗口边界

- “开机自启”取**登录后自启**：沿用现有登录触发计划任务，HKCU Run 兜底；不新增开机常驻 Windows 服务，不进入 Session 0（同步依赖当前登录用户的 `Weixin.exe`、DPAPI 缓存与用户目录）。
- 宿主保持 `WinExe` + 无窗体、无托盘；Ghosting 的原生 stager 兜底也使用 GUI 子系统、无可见窗口。`redeploy` 启动的隐藏 PowerShell 是独立进程，不纳入“无窗口”验收。
- 计划任务的 `<Hidden>true</Hidden>` 仅让任务调度器默认列表不显示，`schtasks /query` 仍可见，不作为安全隐身证据。

### 6. 降占用

- 先取 **Release** 构建基线（不启用 Ghosting/AppInit），在微信在线时分别测空闲与同步中 5 分钟：WorkingSet、Private Bytes、CPU 时间差、线程数、句柄数、`ClientControlService` 轮询次数、`AdaptiveThrottle` 采样次数。
- 优化后在同一配置下照测并给出“基线 vs 优化后”对照表；不把低占用当作隐身证明，不以 Debug 数据作对比。

### 7. 验收矩阵

- 用户态枚举（`tasklist`、任务管理器、`Win32_Process` 查询、Process Hacker 用户态视图）：只隐藏 PID 集合内的目标。
- 内核调试器、ETW 进程事件、内核进程创建回调、内存扫描：仍可见；不将“规避创建回调 / 规避签名扫描”列为验收项。
- AppInit 覆盖：仅新启动并加载 user32 的进程；已运行、服务/控制台进程不作为隐藏验收对象。

## Consequences

- 本期不含任何 `.sys`、IOCTL 协议、驱动加载或 WDK 构建；`CONTEXT.md` 原有零 UAC 部署描述因 AppInit 写入 `C:\ProgramData` 而改记为“一次性管理员安装 + 登录自启”。
- 未签名 AppInit DLL 在 19043（Secure Boot 关闭）是否被加载器接受需实测；被拒绝则该分支记为“不支持”，不改变其他结论。
- 托管 `WcsSyncHost.exe` 从 Ghosted 映像启动的 CLR 加载结果需实测；失败走原生 stager 兜底。
- 文档与命名落点属于决策记录；代码实现与实测数据待后续提交。
