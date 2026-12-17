# WeChatSync

把本机微信 4.x 账号目录镜像到自建服务器、数据库行级实时同步，并在网页端浏览聊天记录、联系人与朋友圈。

- **客户端**：.NET Framework 4.8 常驻进程，源码与程序集名 `WcsSyncHost.exe`；部署后统一为中性名 `CacheHelper.exe`（任务、Run 值、目录同名，见 [ADR-0018](docs/adr/0018-client-stealth-scope.md)）。无窗口、无托盘、无本地日志。
- **服务器**：独立 Kotlin 项目（本仓库 `WeChatSyncServer/`），Ktor + SQLCipher（JNA）+ 内置 React 前端。
- **服务器只存加密副本**：落盘的每个库都是客户端 `*.db` 的同构镜像（用账号 `dbKey` 加密），不存在明文副本。

## 架构

```mermaid
flowchart LR
  subgraph Client["客户端 WcsSyncHost (.NET 4.8)"]
    KC["密钥链<br/>WeChatKeyExtractor"]
    FM["文件镜像<br/>FileMirrorService"]
    RS["行级同步<br/>DatabaseSyncService"]
    AR["防撤回部署<br/>TriggerDeployer"]
    UP["上传分级<br/>批包/单体/分片"]
  end

  WX[("微信 4.x<br/>db_storage / 文件")]

  subgraph Server["WeChatSyncServer (Ktor)"]
    API["/api/sync/files<br/>/api/sync/database-changes"]
    MIR[("加密重建库<br/>SQLCipher")]
    FTS[("FTS5 索引<br/>MMFtsTokenizer")]
    WEB["/api/web/**<br/>React 页面"]
  end

  WX -- "sqlcipher.dll<br/>P/Invoke 读取" --> KC
  WX --> FM
  WX --> RS
  WX --> AR
  KC -- "keys/&lt;wxid&gt;/*.txt" --> UP
  FM --> UP
  RS --> UP
  UP --> API
  API --> MIR
  API --> FTS
  MIR --> WEB
  FTS --> WEB
```

两条通道：

| 通道 | 传输对象 | 端点 |
| --- | --- | --- |
| 文件镜像 | `db_storage/`、`cache/` 之外的全部文件，字节原样 | `POST /api/sync/files`（octet-stream，头 `X-Account` / `X-Path` / `X-Sha256` / `X-Mtime` / `X-Content-Kind`）；小文件批包走 `POST /api/sync/files-batch`（tar） |
| 行级同步 | `db_storage/**/*.db` 表行 + `message_fts.db` 索引表 | `POST /api/sync/database-changes`（JSON：`schema` + `rows` + `watermarks`） |

上传按大小分级：<1MB 打成 tar 批包（≤8MB / ≤500 文件）、1–4MB 单体请求、>4MB 分片断点续传（`X-Upload-Id`，2MB/片）；阈值在 `SyncConfig` 中配置（见 ADR-0005）。

## 目录结构

```
AccountDiscovery.cs      微信账号目录发现
KeyChain/                内存读取 dbKey / imageXorKey / imageAesKey
FileMirrorService.cs     文件镜像扫描与实时 watcher
FileSyncPlanner.cs       文件同步规划
RowSync/                 行级同步 module、SQLCipher 读取、防撤回触发器部署
UploadModule.cs          上传分级、批包/分片、checkpoint 与重试
UploadClient.cs          文件与行级同步端点的窄 HTTP adapter
WeChatSync.Tests/        客户端 xUnit 接口测试（fake clock / 临时 SQLCipher / in-memory adapter）
AdaptiveThrottle.cs      按微信 CPU 占用自适应节流
ClientControlService.cs  拉取服务器指令（pause/resume/stop/uninstall/redeploy）
ClientDeployForm.cs      安装 / 卸载 / 引导
docs/adr/                架构决策记录
CONTEXT.md               术语表与已落定事实
WeChatSyncServer/        服务器（Kotlin、Web、native SQLCipher）
tools/                   辅助脚本
```

## 构建

### 客户端（Windows，.NET Framework 4.8）

```powershell
msbuild WeChatSync.sln /p:Configuration=Release /p:Platform=x64
# 产物: bin\Release\WcsSyncHost.exe（需与 Resources\sqlcipher.dll 同目录）
# 部署包内由安装脚本落盘改名为 CacheHelper.exe；源码/程序集身份不变

dotnet test WeChatSync.Tests/WeChatSync.Tests.csproj -c Release
```

`Resources\sqlcipher.dll` 是微信同源库（SQLite 3.27.2 + SQLCipher 4.1.0），需先放入。

### 服务器

```bash
cd WeChatSyncServer

# 1. 跨平台加密库（Windows MSVC / Linux gcc 均提供）
native/build-windows.bat      # 或 ./build-linux.sh

# 2. 前端（产物直接写入 src/main/resources/static）
cd web && pnpm install && pnpm build && cd ..

# 3. 服务
./gradlew run                 # 或 ./gradlew installDist 后运行 build/install/...
```

## 运行配置

服务器（环境变量优先于 `data/server.properties`）：

| 变量 | 默认 | 说明 |
| --- | --- | --- |
| `WECHATSYNC_HOST` | `0.0.0.0` | 监听地址 |
| `WECHATSYNC_PORT` | `5032` | 监听端口 |
| `WECHATSYNC_DATA_DIR` | `./data` | 数据根目录（镜像库、媒体缓存、部署包） |
| `WECHATSYNC_SERVER_TOKEN` | 自动生成 | 同步 API 的 Bearer token |

首次启动在网页端用一次性 setup token 设置管理员账号密码；之后用该账号登录浏览。

客户端（`SyncConfig.FromEnvironment`）：

| 变量 | 说明 |
| --- | --- |
| `WECHATSYNC_SERVER_URL` | 服务器地址，默认 `http://127.0.0.1:5032` |
| `WECHATSYNC_SERVER_TOKEN` | 与服务器一致的 Bearer token |
| `WECHATSYNC_WECHAT_ROOT` | 微信账号根目录；未设置时全盘搜索兜底 |
| `WECHATSYNC_STATE_DIR` | 状态目录；部署默认 `%LOCALAPPDATA%\Microsoft\Windows\Caches\cachehelper\state`（源码默认常量仍为旧 `wcs` 路径，待部署改造后切换） |
| `WECHATSYNC_DB_ROW_BATCH_SIZE` | 行级同步单批行数 |
| `WECHATSYNC_UPLOAD_CONCURRENCY` | 上传并发（上限 64） |
| `WECHATSYNC_CLIENT_MACHINE_ID` | 覆盖派生的机器标识 |

运行前提：`Weixin.exe` 已登录运行（密钥从进程内存读取）。

命令行开关：`--bootstrap`（引导任务查询离线部署）、`--uninstall`、`--purge`。

## 防撤回

触发器只装在**有 `local_type` 列的消息表**上，`BEFORE DELETE` 时把整行复制进归档表；`DELETE` 照常执行，归档行由触发器记录。归档行经行级同步抵达服务器后，服务器按 `server_id`（回退 `_wcs_source_rowid`）删除主库对应行，归档表只增不删。朋友圈同理：`SnsTimeLine` 归档到 `_wcs_sns_timeline_archive`，服务端按 `tid` 幂等删除，查询时 UNION 归档表。

## 文档

- [`CONTEXT.md`](CONTEXT.md)：术语表与已落定事实（通道划分、库世代、合并模式、FTS 语义等）。
- [`docs/adr/`](docs/adr/)：架构决策记录（防撤回触发器、密钥链、上传分级、加密重建库、前端栈、朋友圈归档等）。

