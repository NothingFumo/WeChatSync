# CONTEXT — WeChatSyncServer

> 术语表(glossary)。只收录已落定的术语与事实;实现细节见代码,决策见 `docs/adr/`。
>
> WeChatSyncServer:微信数据同步的服务器端(Kotlin/Ktor),接收客户端 WeChatSync 推送,
> 原样镜像文件 + 行级重建数据库,并提供手机/电脑网页查看(微信原生样式)。防撤回效果只作用于服务器端数据。

## 目标系统

- **客户端**:WeChatSync(`D:\AWeflows\WeChatSync`,C#/.NET),读取本机微信 4.x 数据并推送。
  契约以服务器实现为准,出入时客户端适配。
- **账号(wxid)**:服务器按账号隔离数据域,自动发现 `accounts/` 下全部 wxid。

## 同步契约

- **文件镜像(file mirror)**:`POST /api/sync/files`(octet-stream + 头元数据,契约 v1 单一协议)。
  头名 `X-Account`/`X-Path`/`X-Sha256`/`X-Mtime`;服务器校验 SHA-256 后落盘,字节级一致,单请求不分片。
  相对路径 `keys/<wxid>/<时间戳>.txt` 转存密钥专区(密钥单一入口,见 ADR-0004)。
- **行级同步(row-level sync)**:`POST /api/sync/database-changes`(JSON:`databaseRelativePath`+`schema`+`rows`+`watermarks`)。
  `rows[].tableName/rowId` 单一键名;服务器按 (表,rowid) 增量 upsert,`_sync_meta` 水位表保证幂等重放,
  客户端 batchId/highWatermark 忽略;重建库自动补 sort_seq 表达式索引,跨库消息 k 路归并分页。
- **密钥版本化(key versioning)**:`POST /api/sync/keys`(明文文本),按 UTC 毫秒时间戳追加存储,不覆盖。
- **数据库通道(DB channel)**:数据库**仅走行级通道**,加密库文件不进文件镜像(ADR-0002)。
- **批包(batch pack)**:大量小文件(<1MB)打 tar 包单请求上传 → `POST /api/sync/files-batch` 解包落盘
  (见 ADR-0006);与单体(1–10MB)、分片(>10MB)构成三级上传通道。
- **X-Path 编码**:客户端对路径做 URL 编码(中文文件名安全),服务端解码后落盘。

## 存储布局

- `data/accounts/<wxid>/mirror/<relpath>`:文件镜像(与源目录相对路径一致)
- `data/accounts/<wxid>/db/<dbrelpath>.sqlite`:行级重建的明文库
- `data/accounts/<wxid>/keys/<时间戳>.txt`:密钥版本
- `data/server.properties`:同步 token / 管理密码哈希(私有,不入库)

## 网页查看

- **认证**:管理密码(登录签发内存会话 token)+ 同步 API Bearer token,双通道分离。
- **数据域**:聊天记录(跨 message_*.db 聚合)、联系人(contact.db)、朋友圈(sns.db)。
- **防撤回展示(anti-recall display)**:撤回标记行按 `newmsgid` 关联触发器保留的原文行,
  网页显示原文 + 灰色"已撤回"标记;客户端微信行为不受影响。
- **媒体**:图片 `.dat` 服务端解密(V3 XOR / V4 AES-ECB 分段,纯 Kotlin);
  视频未加密直流;wxgf 格式一期不支持。

## 工程约定

- 提交:Conventional Commits,subject 中文,原子提交。
