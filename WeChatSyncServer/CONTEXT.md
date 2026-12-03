# CONTEXT — WeChatSyncServer

> 术语表(glossary)。只收录已落定的术语与事实;实现细节见代码,决策见 `docs/adr/`。
>
> WeChatSyncServer:微信数据同步的服务器端(Kotlin/Ktor),接收客户端 WeChatSync 推送,
> 原样镜像文件 + 行级重建**加密**数据库(无明文副本),并提供手机/电脑网页查看(微信原生样式)。
> 防撤回效果只作用于服务器端数据;FTS 索引行级同步,支持网页消息搜索。

## 目标系统

- **客户端**:WeChatSync(`D:\AWeflows\WeChatSync`,C#/.NET),读取本机微信 4.x 数据并推送。
  契约以服务器实现为准,出入时客户端适配。
- **账号(wxid)**:服务器按账号隔离数据域,自动发现 `accounts/` 下全部 wxid。

## 同步契约

- **文件镜像(file mirror)**:`POST /api/sync/files`(octet-stream + 头元数据,契约 v1 单一协议)。
  头名 `X-Account`/`X-Path`/`X-Sha256`/`X-Mtime`;服务器校验 SHA-256 后落盘,字节级一致,单请求不分片。
  相对路径 `keys/<wxid>/<时间戳>.txt` 转存密钥专区(密钥单一入口,见 ADR-0004)。
- **行级同步(row-level sync)**:`POST /api/sync/database-changes`(JSON:`databaseRelativePath`+`schema`+`rows`+`watermarks`)。
  `rows[].values` 的值带类型 `t/v`(blob 用 base64);服务器写入 **SQLCipher 加密重建库**(dbKey 与微信库一致),
  先按 `server_id` 去重、不存在则插入(`local_id` 冲突时 `MAX+1`),`_sync_meta` 水位表保证幂等重放;
  重建库自动补 sort_seq 表达式索引,跨库消息 k 路归并分页。
  `message_fts.db` 同步 `_content`/`_aux_*`/`_range`/`_session_delete_info`,服务器用自编 SQLCipher +
  `MMFtsTokenizer` 重建 `message_fts_v4_0..3` 虚拟表;`_data/_idx/_docsize` 索引块不同步。
  `_session_delete_info` 到达后删除对应区间的虚拟表与 `_aux` 行;`_range.end_local_id` 用于搜索范围过滤。
- **压缩列**:`WCDB_CT_* != 0` 的列原样存压缩 blob,网页查询时 zstd 解压(`(type<<1)|isBlob`,4=ZSTDNormal+Text)。
- **密钥版本化(key versioning)**:`POST /api/sync/keys`(明文文本),按 UTC 毫秒时间戳追加存储,不覆盖。
- **数据库通道(DB channel)**:数据库**仅走行级通道**,加密库文件不进文件镜像(ADR-0002);`message_fts.db` 同样走行级(内容/辅助/删除范围表)。
- **批包(batch pack)**:大量小文件(<1MB)打 tar 包单请求上传 → `POST /api/sync/files-batch` 解包落盘
  (见 ADR-0006);与单体(1–10MB)、分片(>10MB)构成三级上传通道。
- **X-Path 编码**:客户端对路径做 URL 编码(中文文件名安全),服务端解码后落盘。

## 存储布局

- `data/accounts/<wxid>/mirror/<relpath>`:文件镜像(与源目录相对路径一致)
- `data/accounts/<wxid>/db/<dbrelpath>.sqlite`:**SQLCipher 加密重建库**(dbKey 同微信库,无明文副本)
- `data/accounts/<wxid>/keys/<时间戳>.txt`:密钥版本
- `data/server.properties`:同步 token / 管理密码哈希(私有,不入库)

## 网页查看

- **认证**:管理密码(登录签发内存会话 token)+ 同步 API Bearer token,双通道分离。
- **数据域**:聊天记录(跨 message_*.db 聚合)、联系人(contact.db)、朋友圈(sns.db)、消息搜索。
- **会话分类(session category)**:`GET /api/web/{wxid}/sessions` 返回 `category`(`subscription`/`service`/null),由 `contact.db.biz_info.type` 判定(1=服务号,其余=订阅号);网页端据此把 `gh_*` 折叠为「订阅号」「服务号」两组。
- **网页前端**:React 19 + Vite + TypeScript + Tailwind CSS v4 + shadcn/ui;源码 `web/`,构建产物 `src/main/resources/static` 同源托管(见客户端 ADR-0010)。
- **搜索(search)**:`GET /api/web/{wxid}/search?q=&session=&before=&limit=`;默认搜主库,
  `includeRevoked=true` 时 UNION 归档表;按 `sort_seq DESC` 分页。
- **防撤回展示(anti-recall display)**:三态——`原文+标记`(默认)/`仅标记`/`隐藏撤回`;
  原文来自归档表 `_wcs_anti_revoke_archive_*`,撤回标记行按 `server_id` 关联;客户端微信行为不受影响。
- **压缩列渲染**:消息内容等 `WCDB_CT_* != 0` 的列,查询时 zstd 解压后再输出。
- **媒体**:图片 `.dat` 服务端解密(V3 XOR / V4 AES-ECB 分段,纯 Kotlin);
  视频未加密直流;wxgf 格式一期不支持。

## 工程约定

- 提交:Conventional Commits,subject 中文,原子提交。
