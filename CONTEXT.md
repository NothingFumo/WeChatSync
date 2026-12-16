# CONTEXT — WeChatSync

> 术语表（glossary）。只收录已落定的术语与事实；实现细节见代码，决策见 `docs/adr/`。
>
> WeChatSync：把微信 4.x 账号目录全量原样镜像到服务器，同时行级实时同步数据库；服务器只保存**加密重建库**（无明文副本），FTS 索引行级同步并支持网页搜索。

## 目标系统

- **同步源（sync source）**: 当前登录账号的 WeChat 4.x 目录（由密钥工具的 `dataPath` 定位）；`AccountDiscovery` 保留全盘搜索作为兜底账号发现，不针对特定账号硬编码路径。根目录另有 `all_users\`（共享数据）与 `Backup\`（备份副本，同账号）。
- **客户端**: Weixin 4.1.10.31（`C:\Program Files\Tencent\Weixin`）。数据采用 4.x schema：`db_storage\` 按域分子目录（message/session/contact/…），非 3.x 的 `micro_msg.db` 平铺布局。
- **账号标识（wxid）**: 4.x 风格，带 `_203d` 后缀。与 3.x 无后缀 wxid 同名目录（`Backup\` 下）是备份副本，不是第二个账号。
- **数据库**: 全部处于活跃 WAL 模式（每个 `*.db` 有 live `*.db-wal`/`*.db-shm`）。存在 4.x 新增的 `*.material` 增量物化旁车文件。

## 密钥（key）

- **dbKey**: 32 字节 hex，SQLCipher `PRAGMA key`。由账号+设备派生，跨版本稳定。
- **imageXorKey / imageAesKey**: 图片加解密密钥，与 dbKey 同批产出。
- **密钥工具（key tool）**: 纯外部内存读取（OpenProcess QUERY_INFO|VM_READ + ReadProcessMemory），要求 Weixin.exe 已登录运行。输出为 stdout 明文行（`dbKey:`/`imageXorKey:`/`imageAesKey:`/`dataPath:`），无 JSON/文件/配置接口，exit 前阻塞 `cin.get()`（stdin 重定向即返回）。
- **密钥门控（key gate）**: 无 dbKey 时客户端跳过数据库同步，服务端行级同步返回 503。

## 同步语义

- **原样存储（as-is mirror）**: 服务器目录结构与同步源一致，文件字节相同，不做转换。范围：除 `db_storage/`（走行级通道）与 `cache/`（临时缓存，排除）外的全部文件字节级镜像，无其他排除清单（见 ADR-0002）。
- **技术栈（client stack）**: .NET Framework 4.8（Windows 10 自带运行时，零部署依赖）。原生依赖 sqlcipher.dll（P/Invoke）。
- **密钥链（key chain）**: 以 C# 实现内存读取方案（进程枚举 → 模块镜像读取 → `global_config` 扫描 → 指针链 → XOR 密钥提取 → dbKey/imageXorKey/imageAesKey），本地 DPAPI 缓存 + 运行时重取循环。要求 Weixin.exe 登录运行。
- **防撤回部署**: 只在**有 `local_type` 列的消息表**安装 `anti_revoke_capture_delete_<表>` 触发器（BEFORE DELETE + `OLD` 引用，幂等）；不再装到 `Name2Id` 等非消息表。既有触发器不主动清理。归档行与撤回标记行经行级同步到达服务器；归档行由触发器记录。
- **服务器（server）**: **独立 Kotlin 项目**（`WeChatSyncServer/`），（见 ADR-0004）。**契约 v2**（`ClientCompatTest` 双向锁定）：`POST /api/sync/files`（octet-stream + 单一头名 `X-Account`/`X-Path`/`X-Sha256`/`X-Mtime`/`X-Content-Kind`，服务端校验 sha256 后落盘）+ `POST /api/sync/database-changes`（JSON：`schema`+`rows`+`watermarks`；`rows[].values` 的值带类型 `t/v`，blob 用 base64；服务器按 (表,rowid) 写入**加密重建库**）+ 可选 Bearer。密钥入口 = files 端点 `keys/<wxid>/<时间戳>.txt` 转存密钥专区。默认 `http://127.0.0.1:5032`，`WECHATSYNC_SERVER_URL`/`WECHATSYNC_SERVER_TOKEN` 可覆盖。契约以服务器实现为准。
- **密钥同步（key sync）**: 密钥文件版本化上传服务器（`keys/<wxid>/<时间戳>.txt`，追加不覆盖），含 dbKey/imageXorKey/imageAesKey/dataPath。
- **数据库通道（db channel）**: `db_storage` **不进文件镜像**，数据库内容全部由行级同步承担（单通道，见 ADR-0002 修订）；`message_fts.db` 同样走行级（内容/辅助/删除范围表），不走文件镜像。文件事件仅用于触发行级同步与 FTS 索引重建。
- **防撤回（anti-recall）**: 消息表触发器在 DELETE 前把原始行完整复制到归档表（`_wcs_anti_revoke_archive_<表>`，结构克隆 + `_wcs_source_rowid` 列 + `server_id` 索引），DELETE 照常执行；归档行随行级同步到达服务器后，服务器删除主库对应行（`server_id` 优先，回退 `_wcs_source_rowid`），归档表只增不删（见 ADR-0001、ADR-0008、ADR-0011）。触发器**不按 self_id 过滤**（不同消息库的 self_id 常量不同），展示层按 `real_sender_id` 区分对方撤回/自己删除。
- **朋友圈防删除（moment deletion）**: `sns.db` 的 `SnsTimeLine` 装 `BEFORE DELETE` 归档触发器（`sns_archive_capture_delete`），原始行复制到 `_wcs_sns_timeline_archive`（结构克隆 + `_wcs_source_rowid` + `_wcs_deleted_at`）；归档行由触发器记录。服务端按 `tid` 幂等删除主行，`moments` 查询 UNION 归档表（主表优先）；媒体 URL 保留在归档 XML，`/sns-media` 缓存兜底（见 ADR-0011）。
- **SQLCipher 直连**: 客户端用微信同源 `sqlcipher.dll`（SQLite 3.27.2，SQLCipher 4.1.0 参数：page 4096 / HMAC-SHA512 / KDF 256000 / AES-256-CBC；277 个 `sqlite3_*` 导出，自包含）。**服务器用自编 `wcs_sqlcipher`**（官方 SQLCipher 4.1.0 + FTS5 + `MMFtsTokenizer`，Windows MSVC / Linux gcc，JNA 调用）。裸 SQL 完整能力（key / prepare-step / exec / 事务）。
- **撤回标记行（revoke marker row）**: WeChat 4.x 撤回产生的系统消息行，`local_type` 10000/10002，内容含 `revokemsg`/`<replacemsg>` XML；原始行经触发器保留后可据 `server_id`/XML id 关联。
- **行级同步（row-level sync）**: 通过 sqlcipher 按表 rowid 增量读取行，POST `/api/sync/database-changes`（协议 v2）；服务器写入**同构镜像库**；`message_fts.db` 同步内容/辅助/删除范围表，服务器重建 FTS 索引。db_storage 文件事件归并到主库路径触发。
- **同构镜像库（encrypted mirror）**: 服务器按客户端 `*.db` 一一建的 SQLCipher 库（dbKey 加密，参数与微信库一致），表结构与客户端同构（执行客户端原始 DDL），不合并成新库；无明文副本。附加 `_sync_meta` 去重表与补建索引。物理 `local_id` 在合并后可能重分配。
- **库世代（library epoch）**: 客户端库生命周期标识；以文件身份变化或水位缩水判定重建，重建后该库游标归零、全量重读。
- **合并模式（merge mode）**: 库重建后的写入策略——按 `server_id` 去重（空值回退 `create_time + local_type + content hash`），不存在则插入，`local_id` 用 `MAX(local_id)+1` 追加；展示按时间排序。
- **压缩列（compressed column）**: `WCDB_CT_*` 标记的列级 Zstd 压缩；类型编码 `(compressedType << 1) | isBlob`（0=未压缩，4=ZSTDNormal+Text）。服务器原样存压缩 blob，查询时解压。
- **FTS 索引库（FTS index db）**: `db_storage/message/message_fts.db`，含 `message_fts_v4_0..3` 虚拟表、`_content`/`_aux_*`/`_range`/`_session_delete_info`；行级同步内容与辅助表，服务器重建虚拟表。`_session_delete_info` 的 `[start_local_id,end_local_id]` 表示会话内已删除区间，服务器据此删除虚拟表与 `_aux` 行；`_range.end_local_id` 表示该会话已索引的最大 local_id，搜索时用于过滤范围外命中。
- **MMFtsTokenizer**: 微信自研 FTS5 分词器（CJK 异体字归一化 + `disable_pinyin`）；微信 `sqlcipher.dll` 不内置，服务器自编库内置注册。
- **搜索（search）**: `GET /api/web/{wxid}/search?q=&session=&before=&limit=`；默认搜主库，`includeRevoked=true` 时 UNION 归档表。
- **展示三态（revoke view mode）**: `原文+标记`（默认）/ `仅标记` / `隐藏撤回`；数据始终保留，只是查询过滤。
- **前端栈（web stack）**: React 19 + Vite + TypeScript + Tailwind CSS v4 + shadcn/ui（Radix），HashRouter；源码在 `WeChatSyncServer/web`，构建产物落 `WeChatSyncServer/src/main/resources/static`，由 Ktor 同源托管（见 ADR-0010）。
- **公众号折叠（official account folding）**: `sessions` 接口为 `gh_*` 会话下发 `category`（`biz_info.type == 1` → 服务号，其余 → 订阅号）；会话列表折叠为「订阅号」「服务号」两组，展开后为账号列表；`brandsessionholder`/`brandservicesessionholder` 无消息表，仅作为组元信息，不单独打开。
- **头像（avatar）**: 优先读取 `db_storage/head_image/head_image.db` 的 `image_buffer` BLOB（随行级同步到服务器重建库），`/api/web/{wxid}/avatar?user=` 直接返回；`temp/head_image/<md5>` 文件仅作回退；前端按 username 取头像，失败回退首字母。
- **朋友圈媒体（sns media）**: CDN 直链要求 `MicroMessenger Client` UA 且不能带 Referer；图片 key 在 `<url key>`、视频 key 在 `<enc key>`，内容为 ISAAC-64 keystream XOR（视频仅加密前 128KB）。服务端 `/sns-media` 代拉并缓存原始字节，前端用微信 wasm 生成 keystream 解密后以 Blob 展示；图片 URL 需拼接 `token` 与 `idx=1`。
- **媒体缓存（media cache）**: `data/media-cache/sns/<sha256(url)>` 保存朋友圈原始媒体（加密态），避免重复回源；图片解密后仅在浏览器内存/Blob 中呈现。
- **朋友圈互动（moment interaction）**: `sns.db` 的 `<like_user_list>`/`<comment_user_list>` 提供点赞与评论；评论用 `ref_comment_id` 关联被回复评论并补全 `refNickname`，`<location poiName>` 提供位置。`moments` 接口以 `likes`/`comments`/`location` 返回，前端按微信样式渲染（点赞昵称行 + 评论/回复行）。
- **语义表（semantic table）**: 客户端库内触发器写入、随行级同步到达服务端的表——防撤回归档表、朋友圈归档表、删除墓碑表；服务端按表角色统一命名并分派（见 ADR-0011、ADR-0015）。
- **删除墓碑（tombstone）**: 会话或联系人行被物理删除时产生的一行墓碑事件，使“删除”变成可同步的新增行；服务端收到后按目标表删除对应主行。隐藏（UPDATE）与物理删除是两件事，后者才需要墓碑。
- **撤回（recall）**: 微信客户端行为；用户撤回时客户端库内触发器归档原始行，服务器按三态视图展示；服务端没有撤回下发指令。

- **上传分级（upload tiering）**: 按文件大小选通道——**批包**（<1MB，tar 合并上传）、**单体**（1–10MB，单请求）、**分片**（>10MB，`X-Upload-Id` 断点续传）。分级阈值为配置项（见 ADR-0005）。
- **批包（batch pack）**: 小文件累积成 tar（≤64MB 或 ≤2000 文件或空闲 5s 出包），单请求上传，服务端解包落盘；把十万级小文件的请求数降到包数量级。
- **后台静默（background silent）**: 进程为 `WinExe`，无窗口、无控制台、无托盘、无弹窗、**本地不落日志**；失败静默重试（上限后放弃）。源码与程序集仍名 `WcsSyncHost.exe`，**部署物**统一改为中性名 `CacheHelper`（exe、任务、Run 值、目录、临时前缀 `ch-`；见 ADR-0018 命名表）。本地临时文件仅落系统 temp 且用后即删；缓存状态带 `Hidden|System` 属性。
- **信任边界（trust boundary）**: 本期不做驱动分支（DKOM、终止前修复、InfinityHook、驱动回调注入）——真实机器需受信任内核签名，当前无证书且未开 test-signing；备选的手工映射/PatchGuard 绕过明确不采用。
- **进程伪装（process disguise）**: 仅 Process Ghosting 一条主路径：母本保留可见，运行副本标 delete-pending 后从映像创建进程；不承诺规避内核创建回调或签名扫描。Herpaderping、Doppelgänging 延后。
- **进程隐藏（process hiding）**: 用户态 AppInit 注入 DLL，按 `C:\ProgramData\CacheHelper\hide.pids` 的 PID 集合过滤新进程的 `NtQuerySystemInformation`（`SystemProcessInformation(5)` 与 `SystemExtendedProcessInformation(57)`）；只影响此后新启动且加载 user32 的桌面进程。
- **中性命名（neutral naming）**: 部署后全部可见名统一为 `CacheHelper`（安装目录 `%LOCALAPPDATA%\CacheHelper`、状态 `...\Caches\cachehelper\state`、引导 `...\Caches\cachehelper\boot`、主任务 `CacheHelper`、引导任务 `CacheHelperBootstrap`、机器级 `C:\ProgramData\CacheHelper`）；代码内互斥 `WcsSyncHost_SingleInstance` 不改、不对部署物暴露。不做历史部署兼容，不迁移历史状态。
- **自适应节流（adaptive throttle）**: 采样 Weixin 进程 CPU 占用调节同步节奏——活跃时让位（拉长间隔）、空闲时加速；等待附随机抖动，避免固定周期特征；自身进程与线程降为 BelowNormal 优先级。
- **控制面（control plane）**: 客户端每 60s 请求 `GET /api/client/commands`（Bearer + machineId），拉取 `pause/resume/stop/uninstall/redeploy` 指令并在内存执行；同一请求上报心跳（版本、账号、队列深度、最近错误码、游标）。服务器只保留最新心跳。
- **机器标识（machine id）**: 由机器名、用户 SID 与安装随机盐哈希派生，内存计算，不落盘。
- **缓存状态（cache state）**: checkpoint、行级游标与密钥缓存位于 `%LOCALAPPDATA%\Microsoft\Windows\Caches\` 下的中性子目录；启动校验，缺失或损坏则全量重建（缓存被清理只退化为全量同步，数据无损）。
- **部署包（deploy package）**: 服务器保存的客户端 zip（包内 `CacheHelper.exe` + `sqlcipher.dll`），服务器地址与 Bearer token 打包内置；网页生成一次性 token 的 PowerShell 安装命令。安装模型为**一次性管理员 UAC 安装**（启用 AppInit 需写 HKLM 与 `C:\ProgramData\CacheHelper`），随后以登录触发计划任务自启、HKCU Run 兜底；不新增开机常驻服务。卸载后无本地引导，再次部署重新执行安装命令。
- **远程卸载（remote uninstall）**: `uninstall` 删主任务/安装目录/状态，保留引导任务与缓存副本（服务器可再拉起）；`purge` 连引导一起删。**服务器不清理账号数据**。
- **引导任务（bootstrap task）**: `CacheHelperBootstrap` 计划任务（登录 + 每 15 分钟）运行缓存副本 `--bootstrap`，向服务器查询离线部署挂起（`pendingDeploy`）；无指令即退出，有指令则重新安装。部署名 `CacheHelper`，代码内仍由 `WcsSyncHost.exe` 编译落盘改名；Ghosting 实例不做自举，持久化与再部署由母本负责。

## 工程约定

- **提交（commit）**: Conventional Commits（`feat:`/`fix:`/`docs:`/`chore:`/`refactor:`…），subject 中文，原子提交（一个逻辑变更一个提交），按批次提交。
